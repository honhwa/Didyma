using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Didyma.Core.Assistant;
using Didyma.Core.Assistant.Gemini;
using Didyma.Ssms.Options;
using Didyma.Ssms.Pocket;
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

    /// <summary>The user's words (they grow as speech is transcribed), or the error; an assistant turn keeps its words in <see cref="Parts"/>.</summary>
    public string Text { get; set; }

    /// <summary>An assistant turn's words and tool steps, in the order they came; the cards of its steps hang under them.</summary>
    public List<TurnPart> Parts { get; } = new();

    /// <summary>A card's assistant turn, which shows it; null for an entry shown on its own.</summary>
    public ConversationEntry? Owner { get; set; }

    /// <summary>An assistant turn's words, its text parts one paragraph each.</summary>
    public string Words => string.Join("\n\n", Parts.Where(p => p.Tool is null && p.Text.Trim().Length > 0).Select(p => p.Text.Trim()));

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

    /// <summary>Its words are still streaming in, so neither model is given it yet; an assistant turn shows that it is thinking.</summary>
    internal bool Streaming { get; set; }

    internal bool SeenByLive { get; set; }

    internal bool SeenByText { get; set; }
}

/// <summary>A piece of an assistant turn: its words (simple Markdown), or a tool step with the cards of what the step wrote or ran.</summary>
internal sealed class TurnPart
{
    /// <summary>Words.</summary>
    public TurnPart(string text) => Text = text;

    /// <summary>A tool step, running.</summary>
    public TurnPart(string tool, string label, string? sql)
    {
        Tool = tool;
        Label = label;
        Sql = sql;
    }

    public string Text { get; set; } = "";

    /// <summary>The tool's name; null for words.</summary>
    public string? Tool { get; }

    /// <summary>What the step does, or did, in the user's terms.</summary>
    public string Label { get; set; } = "";

    /// <summary>write_sql's statement, so the card of that write goes under this step.</summary>
    public string? Sql { get; }

    /// <summary>Null while the tool runs; then whether it worked.</summary>
    public bool? Succeeded { get; set; }

    /// <summary>Why the tool failed.</summary>
    public string? Error { get; set; }

    public List<ConversationEntry> Cards { get; } = new();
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
    private readonly List<ConversationEntry> _cards = new(); // every card, wherever it shows
    private readonly AssistantVoice _voice;
    private readonly object _levelGate = new();
    private readonly UtteranceTracker _utterances = new(); // where the user's spoken turns begin
    private CancellationTokenSource _conversation = new(); // cancelled, never disposed, so its tokens stay usable
    private AssistantToolbox _toolbox;
    private int _generation; // bumped by a new conversation: work posted for an older one is dropped

    // The voice turn being transcribed, and the answers under way. A voice answer stays open until the user speaks
    // again: its words are transcribed behind the voice and may still come after the turn ended.
    private ConversationEntry? _voiceUser, _voiceAnswer, _typedAnswer;
    private TextChat? _text;
    private string? _textKey;
    private AssistantDataLevel _highest; // the highest data level the tools were read at since both models last started afresh; under _levelGate
    private int _freshFrom; // the entries before it are replayed as the user's words only: the data level went down after them

    // The server's databases and the current database's tables (SchemaSearch.Overview) for the models' context; read
    // by the text model's instruction off the UI thread. The place it describes, and what the voice session was told.
    private volatile string? _overview;
    private string? _overviewPlace, _liveOverview;

    public AssistantSession()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        AssistantKey.Removed += OnKeyRemoved;
        EditorTracker.FocusChanged += RefreshOverview;
        _toolbox = NewToolbox();
        _voice = new AssistantVoice(PrepareVoice, () => UnseenTurns(live: true));
        _voice.FreshSession += () =>
        {
            foreach (var entry in _entries) entry.SeenByLive = false; // a new session has heard none of the conversation
        };
        _voice.Heard += text =>
        {
            if (_utterances.Heard(text))
            {
                _toolbox.UserTurn(); // one utterance, one reply: a run proposed before it may run now
                _voiceUser = Done(_voiceUser);
                _voiceAnswer = Done(_voiceAnswer);
                RefreshOverview();
            }

            if (_voiceUser is not null || !string.IsNullOrWhiteSpace(text)) _voiceUser = Append(_voiceUser, text, live: true, EntryKind.User);
        };
        _voice.Answering += () => VoiceAnswer();
        _voice.Said += text => AppendWords(VoiceAnswer(), text, spoken: true);
        _voice.AnswerEnded += () =>
        {
            _utterances.AnswerEnded();
            if (_voiceUser is not null) _voiceUser.Streaming = false;
            if (_voiceAnswer is { Streaming: true } answer)
            {
                answer.Streaming = false; // late words still join it
                Updated(answer);
            }
        };
        _voice.Failed += Fail;
        _voice.StateChanged += () =>
        {
            SyncVoiceOverview(); // a session that just opened may have been set up before the newest overview
            Refresh();
        };
        _voice.LevelChanged += level => LevelChanged?.Invoke(level);
        RefreshOverview();
    }

    public event Action<ConversationEntry>? EntryAdded;

    public event Action<ConversationEntry>? EntryUpdated;

    /// <summary><see cref="State"/>, <see cref="Listening"/> or <see cref="Busy"/> may have changed.</summary>
    public event Action? StateChanged;

    /// <summary>The microphone's level (0–1) every 100 ms while listening, and 0 when it stops.</summary>
    public event Action<double>? LevelChanged;

    public SessionState State { get; private set; }

    /// <summary>Voice mode is on: the microphone stays open and Gemini answers whenever the user pauses.</summary>
    public bool Listening => _voice.Listening;

    /// <summary>A typed message is being answered; the next waits for it.</summary>
    public bool Busy { get; private set; }

    public IReadOnlyList<ConversationEntry> Entries => _entries;

    /// <summary>
    /// Turns voice mode on (opening the voice session if needed) or off. While it is on, Gemini decides when the user
    /// has finished, answers without another key press, and stops when the user speaks over it. Pictures given when it
    /// turns on become a user turn the voice session gets before the user's words.
    /// </summary>
    public void ToggleTalk(IReadOnlyList<(byte[] Data, string Mime)>? pictures = null)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!_voice.Listening)
        {
            StartFreshIfLevelWentDown();
            RefreshOverview();
            if (pictures is { Count: > 0 }) Add(new ConversationEntry(EntryKind.User, "", pictures));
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
        RefreshOverview();
        var (toolbox, generation, ct) = (_toolbox, _generation, _conversation.Token);
        var user = Add(new ConversationEntry(EntryKind.User, text, images) { SeenByText = true });
        _toolbox.UserTurn();
        _typedAnswer = Done(_typedAnswer);
        var answer = _typedAnswer = NewAnswer(live: false); // thinking until its first words or step
        Busy = true;
        _voice.Touch();
        Refresh();

        var key = await Task.Run(AssistantKey.Load);
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (generation != _generation) return;
        if (key is null)
        {
            Busy = false;
            _typedAnswer = Done(_typedAnswer);
            Fail(NoKeyMessage, settings: true);
            Refresh();
            return;
        }

        if (_text is null || _textKey != key)
        {
            _text = new TextChat(GeminiHttp.Client, key, () => UserSettings.Current.AssistantTextModel, () => Instruction(voice: false),
                toolbox.Declarations, Tracked(toolbox, live: false));
            _textKey = key;
            foreach (var entry in _entries) entry.SeenByText = entry == user || entry == answer; // a new chat has read none of the conversation
        }

        var chat = _text;
        chat.AddContext(UnseenTurns(live: false));
        string? error = null;
        try
        {
            await Task.Run(() => chat.SendAsync(text, images, delta => _ui.Post(() =>
            {
                // A cancelled answer (a new conversation, or the models started afresh) adds nothing more.
                if (generation == _generation && !ct.IsCancellationRequested) AppendWords(answer, delta, spoken: false);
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
            // In voice mode the session stays open: it hears the typed exchange now, before the user speaks again.
            if (_voice.IsOpen) _voice.SendContext(UnseenTurns(live: true));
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
        _cards.Clear();
        _freshFrom = 0;
        _voiceUser = _voiceAnswer = _typedAnswer = null;
        Busy = false;
        Refresh();
    }

    public void Dispose()
    {
        AssistantKey.Removed -= OnKeyRemoved;
        EditorTracker.FocusChanged -= RefreshOverview;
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
        var invoke = Tracked(toolbox, live: true);
        _liveOverview = _overview; // in its instruction
        var config = new LiveConfig(settings.AssistantVoiceModel, Instruction(voice: true),
            new JArray(new JObject { ["functionDeclarations"] = toolbox.Declarations() }), settings.AssistantVoice);
        return (config, (call, ct) => invoke(call.Name, call.Args, ct));
    }

    /// <summary>The system instruction, with what the server holds when that is known. Read on any thread.</summary>
    private string Instruction(bool voice)
    {
        var instruction = AssistantPrompt.Build(UserSettings.Current.AssistantOptions, DateTime.Today, voice);
        return _overview is { } overview ? instruction + "\n\nContext (names only): " + overview : instruction;
    }

    /// <summary>
    /// When the active query window's server or database changed, reads the server's databases and that database's
    /// tables again (off the UI thread), for both models' context: the text model's instruction reads it on every
    /// call, and an open voice session is told as a context turn.
    /// </summary>
    private void RefreshOverview()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (EditorTracker.LastFocused is not { } view || QueryWindows.FrameOf(view) is not { } frame || QueryWindows.Window(frame) is not { } window ||
            QueryWindows.Connection(window) is not { } info)
        {
            return;
        }

        var place = info.ServerName + "\n" + QueryWindows.Database(info);
        if (place == _overviewPlace) return;
        _overviewPlace = place;
        _ = Task.Run(async () =>
        {
            string? overview = null;
            var complete = false;
            try
            {
                if (await _host.ReadEditorAsync().ConfigureAwait(false) is { Server: not null } editor)
                {
                    var catalogs = await _host.CatalogsAsync(editor.WindowId, CancellationToken.None).ConfigureAwait(false);
                    overview = catalogs.Count == 0 ? null : SchemaSearch.Overview(catalogs, editor.Database);
                    complete = catalogs.Count > 1; // with one, the other databases' names may not be read yet
                }
            }
            catch (Exception ex)
            {
                Log.Info("The assistant could not read the server's databases: " + ex.Message);
            }

            _ui.Post(() =>
            {
                if (_overviewPlace != place) return; // the user moved on meanwhile
                if (!complete) _overviewPlace = null; // read again on the next turn
                if (overview is null) return;
                _overview = overview;
                SyncVoiceOverview();
            });
        });
    }

    /// <summary>Tells an open voice session what the server holds, when that changed since its setup or last update.</summary>
    private void SyncVoiceOverview()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_overview is not { } overview || overview == _liveOverview) return;
        // A session opened later is set up with the newest overview.
        if (_voice.SendContext(new[] { new ContextTurn("user", "Context update, not a request (names only): " + overview) })) _liveOverview = overview;
    }

    /// <summary>
    /// Tools that show as steps in the answer they belong to (the voice or the typed one): a step with what it does
    /// appears as the call starts, and says what came of it when it ends.
    /// </summary>
    private Func<string, JObject, CancellationToken, Task<JObject>> Tracked(AssistantToolbox toolbox, bool live) => async (name, args, ct) =>
    {
        var generation = _generation;
        var step = new TurnPart(name, ToolSteps.Running(name, args), name == "write_sql" ? (string?)args["sql"] ?? "" : null);
        _ui.Post(() =>
        {
            if (generation != _generation) return;
            var answer = live ? VoiceAnswer() : _typedAnswer ??= NewAnswer(live: false);
            answer.Parts.Add(step);
            Updated(answer);
        });

        var result = await toolbox.InvokeAsync(name, args, ct).ConfigureAwait(false); // never throws
        _ui.Post(() =>
        {
            if (generation != _generation) return;
            step.Succeeded = result["error"] is null;
            step.Error = (string?)result["error"];
            step.Label = ToolSteps.Done(name, args, result);
            if (_entries.FirstOrDefault(e => e.Parts.Contains(step)) is { } answer) Updated(answer);
        });
        return result;
    };

    /// <summary>The voice answer under way, started (thinking) when there is none.</summary>
    private ConversationEntry VoiceAnswer()
    {
        if (_voiceUser is not null) _voiceUser.Streaming = false; // the answer began: the user's words are all in
        return _voiceAnswer ??= NewAnswer(live: true);
    }

    private ConversationEntry NewAnswer(bool live) => Add(new ConversationEntry(EntryKind.Assistant) { SeenByLive = live, SeenByText = !live, Streaming = true });

    /// <summary>
    /// Adds streamed words to an answer: to its last words, or after a step in a new paragraph. Spoken words are
    /// transcribed behind the voice, so a sentence the model began before a step may still be arriving after it: it
    /// stays in its own paragraph.
    /// </summary>
    private void AppendWords(ConversationEntry answer, string text, bool spoken)
    {
        if (text.Length == 0) return;
        var last = answer.Parts.LastOrDefault();
        var words = last?.Tool is null ? last : null;
        if (spoken && words is null && answer.Parts.LastOrDefault(p => p.Tool is null) is { } before && !EndsSentence(before.Text))
        {
            words = before;
            if (text.Length > 0 && !char.IsWhiteSpace(text[0]) && !char.IsWhiteSpace(before.Text[before.Text.Length - 1])) text = " " + text;
        }

        if (words is null) answer.Parts.Add(new TurnPart(text));
        else words.Text += text;
        Updated(answer);
    }

    private static bool EndsSentence(string text) => text.TrimEnd() is { Length: > 0 } trimmed && ".!?…:;".IndexOf(trimmed[trimmed.Length - 1]) >= 0;

    private void OnAction(AssistantAction action)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (action.Kind == "pending")
        {
            // A new pending run replaces the older one in the toolbox.
            foreach (var older in _cards.Where(e => e.Action?.Kind == "pending"))
            {
                older.Action = older.Action! with { Kind = "refused" };
                older.Detail = "Replaced by a newer statement.";
                Updated(older);
            }
        }

        var card = action.Kind == "written" ? null : _cards.LastOrDefault(e => e.Action!.Sql == action.Sql && e.Action.WindowId == action.WindowId);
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
        card = new ConversationEntry(EntryKind.Action) { Action = action, Detail = Detail(action) };
        _cards.Add(card);
        // Under the write_sql step that wrote it (still running: its end is posted after this), in the same answer.
        var steps = _entries.SelectMany(e => e.Parts.Where(p => p.Tool == "write_sql" && p.Succeeded is null).Select(p => (Answer: e, Step: p))).ToList();
        var (answer, step) = steps.LastOrDefault(s => s.Step.Sql == action.Sql);
        if (step is null) (answer, step) = steps.LastOrDefault();
        if (step is null)
        {
            Add(card);
        }
        else
        {
            step.Cards.Add(card);
            card.Owner = answer;
            Updated(card);
        }

        if (action.Kind == "written") TrackUndo(card, action);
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

        return ToolSteps.RunSummary(outcome);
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
            var text = entry.Kind == EntryKind.User ? entry.Text : entry.Words;
            if (text.Length > 0) turns.Add(new ContextTurn(role, text));
            if (!wordsOnly) turns.AddRange(entry.Images.Select(i => new ContextTurn(role, "", i.Data, i.Mime)));
        }

        return turns.Skip(Math.Max(0, turns.Count - RecentTurns)).ToList();
    }

    /// <summary>Adds <paramref name="text"/> to the user's streaming entry, starting one when there is none.</summary>
    private ConversationEntry Append(ConversationEntry? entry, string text, bool live, EntryKind kind)
    {
        if (entry is null) return Add(new ConversationEntry(kind, text) { SeenByLive = live, SeenByText = !live, Streaming = true });
        entry.Text += text;
        Updated(entry);
        return entry;
    }

    /// <summary>Marks a streaming entry complete (an answer stops thinking); returns null for the field that held it.</summary>
    private ConversationEntry? Done(ConversationEntry? entry)
    {
        if (entry is not { Streaming: true }) return null;
        entry.Streaming = false;
        Updated(entry);
        return null;
    }

    private ConversationEntry Add(ConversationEntry entry)
    {
        _entries.Add(entry);
        EntryAdded?.Invoke(entry);
        return entry;
    }

    /// <summary>The entry changed; a card is shown, and so redrawn, by its answer.</summary>
    private void Updated(ConversationEntry entry) => EntryUpdated?.Invoke(entry.Owner ?? entry);

    private void Fail(string message, bool settings)
    {
        Log.Info("Assistant: " + message);
        Add(new ConversationEntry(EntryKind.Error, message) { OffersSettings = settings });
    }

    private void Refresh()
    {
        // In voice mode the microphone stays open while the assistant speaks: then it says Speaking.
        State = _voice.Connecting ? SessionState.Connecting
            : _voice.Speaking ? SessionState.Speaking
            : _voice.Listening ? SessionState.Listening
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
