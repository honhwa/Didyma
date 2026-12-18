using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Didyma.Core.Assistant;
using Didyma.Core.Assistant.Gemini;
using Didyma.Ssms.Options;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Operations;
using Newtonsoft.Json.Linq;

namespace Didyma.Ssms.Assistant;

/// <summary>Where the assistant's voice session stands, for the header and the mic button.</summary>
internal enum SessionState
{
    Off,
    Connecting,
    Live,
    Listening,
    Speaking,
}

internal enum EntryKind
{
    User,
    Assistant,
    Action,
    Error,
}

/// <summary>One item of the conversation; created and changed on the UI thread only.</summary>
internal sealed class ConversationEntry
{
    public ConversationEntry(EntryKind kind, string text = "", IReadOnlyList<(byte[] Data, string Mime)>? images = null)
    {
        Kind = kind;
        Text = text;
        Images = images ?? Array.Empty<(byte[], string)>();
    }

    public EntryKind Kind { get; }

    /// <summary>The words (the assistant's grow as they stream in), or the error.</summary>
    public string Text { get; set; }

    public IReadOnlyList<(byte[] Data, string Mime)> Images { get; }

    /// <summary>An action card's latest step for its statement: written, pending, ran, not-run or refused.</summary>
    public AssistantAction? Action { get; set; }

    /// <summary>What an action card says under its SQL: the run's rows or error, or why it did not run.</summary>
    public string? Detail { get; set; }

    /// <summary>The card's Run was pressed and the run has not reported back yet.</summary>
    public bool Running { get; set; }

    /// <summary>The card's write was undone.</summary>
    public bool Undone { get; set; }

    /// <summary>The window changed after the card's write, so Undo is shown disabled.</summary>
    public bool UndoStale { get; set; }

    /// <summary>An error entry that offers the Settings button.</summary>
    public bool OffersSettings { get; set; }

    /// <summary>
    /// The written window's buffer, its undo history and the buffer version right after the write; null when the
    /// write cannot be undone from here (or no longer can).
    /// </summary>
    internal (ITextBuffer Buffer, ITextUndoHistory History, int Version)? UndoEdit { get; set; }

    /// <summary>Its words are still streaming in, so neither model is given it yet.</summary>
    internal bool Streaming { get; set; }

    internal bool SeenByLive { get; set; }

    internal bool SeenByText { get; set; }
}

/// <summary>
/// One Assistant window's conversation. Typed messages and pictures go to the Gemini text model, talk goes to
/// <see cref="AssistantVoice"/>, and both act on the active query window through one toolbox. Each model is given
/// the turns of the other before its next turn. Public members are called on the UI thread and raise their events
/// there; the network and the key file are used off it.
/// </summary>
internal sealed class AssistantSession : IDisposable
{
    public const string NoKeyMessage = "Add your Gemini API key in Settings to use the assistant.";
    private const int RecentTurns = 20;

    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly IAssistantHost _host = new SsmsAssistantHost();
    private readonly List<ConversationEntry> _entries = new();
    private readonly AssistantVoice _voice;
    private readonly object _levelGate = new();
    private CancellationTokenSource _conversation = new(); // cancelled, never disposed, so its tokens stay usable
    private AssistantToolbox _toolbox;
    private int _generation; // bumped by a new conversation: work posted for an older one is dropped
    private ConversationEntry? _voiceUser, _voiceAnswer, _typedAnswer;
    private bool _heard; // the talk under way was transcribed into words
    private bool _replyOnWords; // a talk stopped before its words were transcribed: they count as the reply when they come
    private TextChat? _text;
    private string? _textKey;
    private AssistantDataLevel _highest; // the highest data level the tools were read at since both models last started afresh; under _levelGate
    private int _freshFrom; // the entries before it are replayed as the user's words only: the data level went down after them

    public AssistantSession()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        AssistantKey.Removed += OnKeyRemoved;
        _toolbox = NewToolbox();
        _voice = new AssistantVoice(PrepareVoice, () => UnseenTurns(live: true));
        _voice.FreshSession += () =>
        {
            foreach (var entry in _entries) entry.SeenByLive = false; // a new session has heard none of the conversation
        };
        _voice.Heard += text =>
        {
            _voiceUser = Append(_voiceUser, text, live: true, EntryKind.User);
            if (string.IsNullOrWhiteSpace(text)) return;
            _heard = true;
            if (!_replyOnWords) return;
            _replyOnWords = false; // the words of a talk already stopped came in: now it is a reply
            _toolbox.UserTurn();
        };
        _voice.Said += text =>
        {
            if (_voiceUser is not null) _voiceUser.Streaming = false; // the answer began: the user's words are all in
            _voiceAnswer = Append(_voiceAnswer, text, live: true);
        };
        _voice.AnswerEnded += () =>
        {
            if (_voiceUser is not null) _voiceUser.Streaming = false;
            _voiceAnswer = Done(_voiceAnswer);
        };
        _voice.Failed += Fail;
        _voice.StateChanged += Refresh;
        _voice.LevelChanged += level => LevelChanged?.Invoke(level);
    }

    public event Action<ConversationEntry>? EntryAdded;

    public event Action<ConversationEntry>? EntryUpdated;

    /// <summary><see cref="State"/>, <see cref="Listening"/> or <see cref="Busy"/> may have changed.</summary>
    public event Action? StateChanged;

    /// <summary>The microphone's level (0–1) every 100 ms while listening, and 0 when it stops.</summary>
    public event Action<double>? LevelChanged;

    public SessionState State { get; private set; }

    /// <summary>The microphone is on: the user pressed talk and has not pressed it again.</summary>
    public bool Listening => _voice.Listening;

    /// <summary>A typed message is being answered; the next waits for it.</summary>
    public bool Busy { get; private set; }

    public IReadOnlyList<ConversationEntry> Entries => _entries;

    /// <summary>
    /// Starts listening (opening the voice session if needed), or stops and sends what was said. Pictures given at the
    /// start become a user turn the voice session gets before the user's words.
    /// </summary>
    public void ToggleTalk(IReadOnlyList<(byte[] Data, string Mime)>? pictures = null)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!_voice.Listening)
        {
            StartFreshIfLevelWentDown();
            if (pictures is { Count: > 0 }) Add(new ConversationEntry(EntryKind.User, "", pictures));
            _voiceUser = Done(_voiceUser);
            _voiceAnswer = Done(_voiceAnswer);
            _heard = _replyOnWords = false;
        }
        else if (_heard)
        {
            _toolbox.UserTurn(); // the user's words go now: a run proposed before them may run
        }
        else
        {
            _replyOnWords = true; // silence is no reply; words transcribed after the stop still are
        }

        _voice.Toggle();
    }

    /// <summary>Stops the spoken answer at once; its words still show.</summary>
    public void StopSpeaking() => _voice.StopSpeaking();

    /// <summary>Shows a short note in the conversation, such as a picture that could not be read.</summary>
    public void Notice(string message) => Fail(message, settings: false);

    /// <summary>Sends a typed message and its pictures to the text model and streams the answer in.</summary>
    public async Task SendTextAsync(string text, IReadOnlyList<(byte[] Data, string Mime)> images)
    {
        text = text.Trim();
        if (Busy || (text.Length == 0 && images.Count == 0)) return;
        StartFreshIfLevelWentDown();
        var (toolbox, generation, ct) = (_toolbox, _generation, _conversation.Token);
        var user = Add(new ConversationEntry(EntryKind.User, text, images) { SeenByText = true });
        _toolbox.UserTurn();
        _typedAnswer = Done(_typedAnswer);
        Busy = true;
        _voice.Touch();
        Refresh();

        var key = await Task.Run(AssistantKey.Load);
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (generation != _generation) return;
        if (key is null)
        {
            Busy = false;
            Fail(NoKeyMessage, settings: true);
            Refresh();
            return;
        }

        if (_text is null || _textKey != key)
        {
            _text = new TextChat(GeminiHttp.Client, key, () => UserSettings.Current.AssistantTextModel,
                () => AssistantPrompt.Build(UserSettings.Current.AssistantOptions, DateTime.Today, voice: false),
                toolbox.Declarations, toolbox.InvokeAsync);
            _textKey = key;
            foreach (var entry in _entries) entry.SeenByText = entry == user; // a new chat has read none of the conversation
        }

        var chat = _text;
        chat.AddContext(UnseenTurns(live: false));
        string? error = null;
        try
        {
            await Task.Run(() => chat.SendAsync(text, images, delta => _ui.Post(() =>
            {
                // A cancelled answer (a new conversation, or the models started afresh) adds nothing more.
                if (generation == _generation && !ct.IsCancellationRequested) _typedAnswer = Append(_typedAnswer, delta, live: false);
            }), ct));
        }
        catch (OperationCanceledException)
        {
            // A new conversation.
        }
        catch (GeminiException ex)
        {
            error = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            error = "Could not reach Gemini (proxy or network): " + ex.Message; // the connection dropped mid-answer
        }
        catch (Exception ex)
        {
            Log.Error("The assistant could not answer a typed message.", ex);
            error = "The assistant could not answer: " + ex.Message;
        }

        // Posted, so it lands after the answer's last streamed words.
        _ui.Post(() =>
        {
            if (generation != _generation) return;
            _typedAnswer = Done(_typedAnswer);
            Busy = false;
            if (error is not null) Fail(error, settings: true);
            Refresh();
        });
    }

    /// <summary>A pending card's Run: the user's confirmation of the statement the card shows, then the run itself.</summary>
    public void Run(ConversationEntry card)
    {
        if (card.Action?.Kind != "pending" || card.Running) return;
        _toolbox.UserConfirmed(card.Action.Sql); // a reply only while the card's statement is the one waiting; run_pending says why not
        card.Running = true;
        card.Detail = null;
        Updated(card);
        var (toolbox, generation, ct, sql) = (_toolbox, _generation, _conversation.Token, card.Action.Sql);
        _ = Task.Run(async () =>
        {
            // The toolbox refuses if the statement waiting is no longer the one the user confirmed.
            var result = await toolbox.InvokeAsync("run_pending", new JObject { ["sql"] = sql }, ct).ConfigureAwait(false);
            if ((string?)result["error"] is not { } error) return;
            _ui.Post(() =>
            {
                if (generation != _generation || !card.Running) return;
                card.Running = false;
                card.Detail = error;
                Updated(card);
            });
        });
    }

    /// <summary>A pending card's Not now: the run is dropped.</summary>
    public void NotNow(ConversationEntry card)
    {
        if (card.Action is not { Kind: "pending" } action) return;
        card.Action = action with { Kind = "refused" }; // before the toolbox says so, so the card does not stay pending
        Updated(card);
        _toolbox.CancelPending();
    }

    /// <summary>A card's Undo: takes the write back out of its own window, only while that window is exactly as the write left it.</summary>
    public void Undo(ConversationEntry card)
    {
        if (card.UndoEdit is not { } undo || card.Undone) return;
        var (buffer, history, version) = undo;
        if (buffer.CurrentSnapshot.Version.VersionNumber != version || !history.CanUndo)
        {
            card.UndoEdit = null;
            card.UndoStale = true;
            Updated(card);
            return;
        }

        card.Undone = true; // before the undo, whose buffer change would otherwise mark the card stale
        try
        {
            history.Undo(1);
        }
        catch (InvalidOperationException ex)
        {
            card.Undone = false;
            card.Detail = "Could not undo: " + ex.Message;
        }

        Updated(card);
    }

    /// <summary>Forgets the conversation: both models start afresh and the voice session closes.</summary>
    public void NewConversation()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _voice.Reset();
        _generation++;
        _conversation.Cancel();
        _conversation = new CancellationTokenSource();
        _text = null;
        _textKey = null;
        lock (_levelGate) _highest = 0;
        _toolbox = NewToolbox();
        _entries.Clear();
        _freshFrom = 0;
        _voiceUser = _voiceAnswer = _typedAnswer = null;
        Busy = false;
        Refresh();
    }

    public void Dispose()
    {
        AssistantKey.Removed -= OnKeyRemoved;
        _generation++;
        _conversation.Cancel();
        _voice.Dispose();
    }

    private AssistantToolbox NewToolbox()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // Every tool call and declaration reads the options here (on any thread), so the highest level the models worked at is known.
        var toolbox = new AssistantToolbox(_host, () =>
        {
            var options = UserSettings.Current.AssistantOptions;
            lock (_levelGate)
            {
                if (options.Data > _highest) _highest = options.Data;
            }

            return options;
        });
        var generation = _generation;
        toolbox.ActionTaken += action => _ui.Post(() =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (generation == _generation) OnAction(action);
        });
        return toolbox;
    }

    /// <summary>
    /// When the data level went down since the models last read it, both start afresh at the new level: the text chat
    /// and the voice session (with its resumption handle) are dropped, an answer in progress stops, and the earlier
    /// turns are replayed as the user's own words only, so nothing read or said at the higher level is sent again.
    /// </summary>
    private void StartFreshIfLevelWentDown()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var level = UserSettings.Current.AssistantOptions.Data;
        lock (_levelGate)
        {
            if (level >= _highest) return;
            _highest = level;
        }

        CloseModels();
        _freshFrom = _entries.Count;
        Notice("The data level went down: the assistant starts fresh.");
    }

    /// <summary>Removing the API key closes the voice session and the text chat; the conversation stays on screen.</summary>
    private void OnKeyRemoved()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        CloseModels();
    }

    /// <summary>Drops the text chat, closes the voice session and forgets its handle, and stops a typed answer or tool call in progress.</summary>
    private void CloseModels()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _conversation.Cancel();
        _conversation = new CancellationTokenSource();
        _text = null;
        _textKey = null;
        _voice.Reset();
        _voiceUser = Done(_voiceUser);
        _voiceAnswer = Done(_voiceAnswer);
        _typedAnswer = Done(_typedAnswer);
    }

    /// <summary>What a voice session about to open needs: its setup, and tools bound to this conversation's toolbox.</summary>
    private (LiveConfig, Func<ToolCall, CancellationToken, Task<JObject>>) PrepareVoice()
    {
        var settings = UserSettings.Current;
        var toolbox = _toolbox;
        var config = new LiveConfig(settings.AssistantVoiceModel, AssistantPrompt.Build(settings.AssistantOptions, DateTime.Today, voice: true),
            new JArray(new JObject { ["functionDeclarations"] = toolbox.Declarations() }), settings.AssistantVoice);
        return (config, (call, ct) => toolbox.InvokeAsync(call.Name, call.Args, ct));
    }

    private void OnAction(AssistantAction action)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (action.Kind == "pending")
        {
            // A new pending run replaces the older one in the toolbox.
            foreach (var older in _entries.Where(e => e.Action?.Kind == "pending"))
            {
                older.Action = older.Action! with { Kind = "refused" };
                older.Detail = "Replaced by a newer statement.";
                Updated(older);
            }
        }

        var card = action.Kind == "written" ? null
            : _entries.LastOrDefault(e => e.Kind == EntryKind.Action && e.Action!.Sql == action.Sql && e.Action.WindowId == action.WindowId);
        if (card?.Action is { } previous)
        {
            // One card per statement: its pending run and its run update the card of its write. A refused
            // run_pending leaves the run pending in the toolbox, so the card keeps its Run; the reason (meant for
            // the model) shows only when it answers the user's own Run.
            var stillPending = action.Kind == "refused" && previous.Kind == "pending";
            card.Action = stillPending ? previous : action;
            if (!stillPending || card.Running) card.Detail = Detail(action);
            card.Running = false;
            Updated(card);
            return;
        }

        if (action.Sql is null) return; // nothing to show: the model tells the user why
        card = Add(new ConversationEntry(EntryKind.Action) { Action = action, Detail = Detail(action) });
        if (action.Kind == "written") TrackUndo(card, action);
        _typedAnswer = Done(_typedAnswer); // words after the card go below it
        _voiceAnswer = Done(_voiceAnswer);
    }

    /// <summary>
    /// Offers Undo for the card's write in the window it went to, while that window's text stays exactly as the
    /// write left it (its version right after the write, recorded by the host): any later change, the user's or
    /// another write, disables it, and closing the window removes it.
    /// </summary>
    private void TrackUndo(ConversationEntry card, AssistantAction action)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var registry = (Package.GetGlobalService(typeof(SComponentModel)) as IComponentModel)?.GetService<ITextUndoHistoryRegistry>();
        if (SsmsAssistantHost.LastWrite(action.WindowId, action.Sql!) is not { } write || registry is null ||
            !registry.TryGetHistory(write.View.TextBuffer, out var history))
        {
            return;
        }

        var (view, buffer) = (write.View, write.View.TextBuffer);
        if (buffer.CurrentSnapshot.Version.VersionNumber != write.Version)
        {
            card.UndoStale = true;
            return;
        }

        card.UndoEdit = (buffer, history, write.Version);
        void Changed(object sender, TextContentChangedEventArgs e) => Release(stale: !card.Undone);
        void Closed(object sender, EventArgs e) => Release(stale: false);
        void Release(bool stale)
        {
            buffer.Changed -= Changed;
            view.Closed -= Closed;
            card.UndoEdit = null;
            card.UndoStale = stale;
            Updated(card);
        }

        buffer.Changed += Changed;
        view.Closed += Closed;
    }

    /// <summary>What a card says under its SQL: for a run, its rows per result set or its error as the model was told them (masked below data level 3).</summary>
    private static string? Detail(AssistantAction action)
    {
        if (action.Kind != "ran") return action.Text;
        if (action.Outcome is not { } outcome) return "Still running after 60 seconds.";
        if ((bool?)outcome["succeeded"] == false)
        {
            var error = outcome["error"];
            return (string?)error?["message"] is { } message ? "Failed: " + message : $"Failed with error {(int?)error?["number"]}; its text is withheld at this data level.";
        }

        if (outcome["resultSets"] is not JArray sets) return "Done.";
        if (sets.Count == 0) return "Done; no rows returned.";
        return string.Join(", ", sets.Select(s => (long?)s["rows"] is 1 ? "1 row" : ((long?)s["rows"] ?? 0).ToString("N0", CultureInfo.CurrentCulture) + " rows"));
    }

    /// <summary>
    /// The user and assistant turns the live (or text) model has not seen, the last 20 of them; marks them all seen.
    /// Turns from before the data level went down give only the user's words.
    /// </summary>
    private List<ContextTurn> UnseenTurns(bool live)
    {
        var turns = new List<ContextTurn>();
        for (var index = 0; index < _entries.Count; index++)
        {
            var entry = _entries[index];
            if (entry.Kind is not (EntryKind.User or EntryKind.Assistant) || entry.Streaming || (live ? entry.SeenByLive : entry.SeenByText)) continue;
            if (live) entry.SeenByLive = true;
            else entry.SeenByText = true;
            var wordsOnly = index < _freshFrom;
            if (wordsOnly && entry.Kind != EntryKind.User) continue;
            var role = entry.Kind == EntryKind.User ? "user" : "model";
            if (entry.Text.Length > 0) turns.Add(new ContextTurn(role, entry.Text));
            if (!wordsOnly) turns.AddRange(entry.Images.Select(i => new ContextTurn(role, "", i.Data, i.Mime)));
        }

        return turns.Skip(Math.Max(0, turns.Count - RecentTurns)).ToList();
    }

    /// <summary>Adds <paramref name="text"/> to a streaming entry, starting one when there is none.</summary>
    private ConversationEntry Append(ConversationEntry? entry, string text, bool live, EntryKind kind = EntryKind.Assistant)
    {
        if (entry is null) return Add(new ConversationEntry(kind, text) { SeenByLive = live, SeenByText = !live, Streaming = true });
        entry.Text += text;
        Updated(entry);
        return entry;
    }

    /// <summary>Marks a streaming entry complete; returns null for the field that held it.</summary>
    private static ConversationEntry? Done(ConversationEntry? entry)
    {
        if (entry is not null) entry.Streaming = false;
        return null;
    }

    private ConversationEntry Add(ConversationEntry entry)
    {
        _entries.Add(entry);
        EntryAdded?.Invoke(entry);
        return entry;
    }

    private void Updated(ConversationEntry entry) => EntryUpdated?.Invoke(entry);

    private void Fail(string message, bool settings)
    {
        Log.Info("Assistant: " + message);
        Add(new ConversationEntry(EntryKind.Error, message) { OffersSettings = settings });
    }

    private void Refresh()
    {
        State = _voice.Connecting ? SessionState.Connecting
            : _voice.Listening ? SessionState.Listening
            : _voice.Speaking ? SessionState.Speaking
            : _voice.IsOpen ? SessionState.Live
            : SessionState.Off;
        StateChanged?.Invoke();
    }
}

/// <summary>The Assistant's hop back to the UI thread.</summary>
internal static class AssistantUi
{
    /// <summary>Runs <paramref name="action"/> on <paramref name="ui"/> after what is already queued there; never blocks, never throws.</summary>
#pragma warning disable VSTHRD001 // BeginInvoke keeps streamed words in order and never blocks the caller
    public static void Post(this Dispatcher ui, Action action) => _ = ui.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
#pragma warning restore VSTHRD001
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Error("The Assistant failed.", ex);
        }
    }));
}
