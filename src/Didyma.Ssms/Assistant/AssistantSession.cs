using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Didyma.Core.Assistant;
using Didyma.Core.Assistant.Gemini;
using Didyma.Ssms.Options;
using Didyma.Ssms.Pocket;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;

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

    /// <summary>An error entry that offers the Settings button.</summary>
    public bool OffersSettings { get; set; }

    /// <summary>The card's write as the editor's undo history holds it; null when it cannot be undone from here.</summary>
    internal (ITextUndoHistory History, ITextUndoTransaction Edit)? UndoEdit { get; set; }

    internal bool SeenByLive { get; set; }

    internal bool SeenByText { get; set; }
}

/// <summary>
/// One Assistant window's conversation. Typed messages and pictures go to the Gemini text model, talk goes to a
/// Gemini Live session, and both act on the active query window through one toolbox. Each model is given the
/// turns of the other before its next turn. Public members are called on the UI thread and raise their events
/// there; the network, the audio devices and the key file are used off it.
/// </summary>
internal sealed class AssistantSession : IDisposable
{
    private const int RecentTurns = 20;
    private static readonly TimeSpan IdleClose = TimeSpan.FromMinutes(10), HandleLife = TimeSpan.FromHours(2);

    // One client for every window, as HttpClient is meant to be used, through the system proxy (R3).
    private static readonly Lazy<HttpClient> s_http = new(() =>
    {
        var proxy = SystemProxy();
        return new HttpClient(new HttpClientHandler { Proxy = proxy, UseProxy = proxy is not null });
    });

    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly IAssistantHost _host = new SsmsAssistantHost();
    private readonly List<ConversationEntry> _entries = new();
    private readonly DispatcherTimer _idle = new() { Interval = IdleClose };
    private readonly DispatcherTimer _playback = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly object _gate = new(); // the send chain, and each talk's microphone and session
    private readonly object _speakerGate = new();
    private Task _chain = Task.CompletedTask; // voice sends, strictly in the order they were made
    private CancellationTokenSource _conversation = new(); // cancelled, never disposed, so its tokens stay usable
    private AssistantToolbox _toolbox;
    private int _generation; // bumped by a new conversation: work posted for an older one is dropped
    private LiveSession? _live;
    private Task<LiveSession?>? _opening;
    private string? _handle;
    private DateTime _handleTime;
    private Talk? _talk;
    private WaveOut? _speaker;
    private bool _speakerBroken;
    private volatile bool _dropAudio; // the rest of an answer the user cut off
    private volatile bool _turnDone = true; // no spoken answer is streaming in; both set on the receive thread
    private bool _speaking;
    private ConversationEntry? _voiceUser, _voiceAnswer, _typedAnswer;
    private TextChat? _text;
    private string? _textKey;

    public AssistantSession()
    {
        _toolbox = NewToolbox();
        _idle.Tick += (_, _) => OnIdle();
        _playback.Tick += (_, _) => OnPlayback();
    }

    public event Action<ConversationEntry>? EntryAdded;

    public event Action<ConversationEntry>? EntryUpdated;

    /// <summary><see cref="State"/>, <see cref="Listening"/> or <see cref="Busy"/> may have changed.</summary>
    public event Action? StateChanged;

    /// <summary>The microphone's level (0–1) every 100 ms while listening, and 0 when it stops.</summary>
    public event Action<double>? LevelChanged;

    public SessionState State { get; private set; }

    /// <summary>The microphone is on: the user pressed talk and has not pressed it again.</summary>
    public bool Listening => _talk is not null;

    /// <summary>A typed message is being answered; the next waits for it.</summary>
    public bool Busy { get; private set; }

    public IReadOnlyList<ConversationEntry> Entries => _entries;

    /// <summary>Starts listening (opening the voice session if needed), or stops and sends what was said.</summary>
    public void ToggleTalk()
    {
        if (Listening) StopTalk();
        else StartTalk();
    }

    /// <summary>Stops the spoken answer at once; its words still show.</summary>
    public void StopSpeaking()
    {
        if (!_turnDone) _dropAudio = true;
        _ = Task.Run(() =>
        {
            lock (_speakerGate) _speaker?.Flush();
        });
        _speaking = false;
        _playback.Stop();
        Refresh();
    }

    /// <summary>Sends a typed message and its pictures to the text model and streams the answer in.</summary>
    public async Task SendTextAsync(string text, IReadOnlyList<(byte[] Data, string Mime)> images)
    {
        text = text.Trim();
        if (Busy || (text.Length == 0 && images.Count == 0)) return;
        var (toolbox, generation, ct) = (_toolbox, _generation, _conversation.Token);
        var user = Add(new ConversationEntry(EntryKind.User, text, images) { SeenByText = true });
        _toolbox.UserTurn();
        _typedAnswer = null;
        Busy = true;
        Touch();
        Refresh();

        var key = await Task.Run(AssistantKey.Load);
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (generation != _generation) return;
        if (key is null)
        {
            Busy = false;
            AddNoKey();
            Refresh();
            return;
        }

        if (_text is null || _textKey != key)
        {
            _text = new TextChat(s_http.Value, key, () => UserSettings.Current.AssistantTextModel,
                () => AssistantPrompt.Build(UserSettings.Current.AssistantOptions, DateTime.Today, voice: false),
                toolbox.Declarations, (name, args, token) => InvokeToolAsync(toolbox, generation, name, args, token));
            _textKey = key;
            foreach (var entry in _entries) entry.SeenByText = entry == user; // a new chat has read none of the conversation
        }

        var chat = _text;
        chat.AddContext(UnseenTurns(live: false));
        string? error = null;
        try
        {
            await Task.Run(() => chat.SendAsync(text, images, delta => Post(() =>
            {
                if (generation == _generation) _typedAnswer = Append(_typedAnswer, delta, live: false);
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
        catch (Exception ex)
        {
            Log.Error("The assistant could not answer a typed message.", ex);
            error = "The assistant could not answer: " + ex.Message;
        }

        // Posted, so it lands after the answer's last streamed words.
        Post(() =>
        {
            if (generation != _generation) return;
            _typedAnswer = null;
            Busy = false;
            if (error is not null) Fail(error, settings: true);
            Refresh();
        });
    }

    /// <summary>Sends pictures to the open voice session as a user turn; false when none is open (they wait for the next typed message).</summary>
    public bool SendImagesToVoice(IReadOnlyList<(byte[] Data, string Mime)> images)
    {
        if (_live is not { IsOpen: true } live) return false;
        Add(new ConversationEntry(EntryKind.User, "", images) { SeenByLive = true });
        var turns = images.Select(i => new ContextTurn("user", "", i.Data, i.Mime)).ToList();
        lock (_gate) ChainLocked(() => live.SendTurnsAsync(turns, turnComplete: false));
        Touch();
        return true;
    }

    /// <summary>A pending card's Run: the user's confirmation, then the run itself.</summary>
    public void Run(ConversationEntry card)
    {
        if (card.Action?.Kind != "pending" || card.Running) return;
        _toolbox.UserTurn();
        card.Running = true;
        card.Detail = null;
        Updated(card);
        var (toolbox, generation, ct) = (_toolbox, _generation, _conversation.Token);
        _ = Task.Run(async () =>
        {
            var result = await InvokeToolAsync(toolbox, generation, "run_pending", new JObject(), ct).ConfigureAwait(false);
            if ((string?)result["error"] is not { } error) return;
            Post(() =>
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

    /// <summary>A card's Undo: takes the write back out of the editor, if nothing was typed there since.</summary>
    public void Undo(ConversationEntry card)
    {
        if (card.UndoEdit is not { } undo) return;
        var (history, edit) = undo;
        card.UndoEdit = null;
        try
        {
            if (history.State == TextUndoHistoryState.Idle && ReferenceEquals(history.UndoStack.FirstOrDefault(), edit))
            {
                history.Undo(1);
                card.Undone = true;
            }
            else
            {
                card.Detail = "The editor changed since; undo there with Ctrl+Z.";
            }
        }
        catch (InvalidOperationException ex)
        {
            card.Detail = "Could not undo: " + ex.Message;
        }

        Updated(card);
    }

    /// <summary>Forgets the conversation: both models start afresh and the voice session closes.</summary>
    public void NewConversation()
    {
        StopTalk();
        _generation++;
        _conversation.Cancel();
        _conversation = new CancellationTokenSource();
        _opening = null;
        CloseLive();
        _handle = null; // a new conversation must not resume the old one's context
        _text = null;
        _textKey = null;
        _toolbox = NewToolbox();
        _entries.Clear();
        _voiceUser = _voiceAnswer = _typedAnswer = null;
        Busy = false;
        Refresh();
    }

    public void Dispose()
    {
        StopTalk();
        _generation++;
        _conversation.Cancel();
        CloseLive();
    }

    private AssistantToolbox NewToolbox()
    {
        var toolbox = new AssistantToolbox(_host, () => UserSettings.Current.AssistantOptions);
        var generation = _generation;
        toolbox.ActionTaken += action => Post(() =>
        {
            if (generation == _generation) OnAction(action);
        });
        return toolbox;
    }

    private void StartTalk()
    {
        var talk = new Talk();
        _talk = talk;
        _voiceUser = _voiceAnswer = null;
        if (_speaking || !_turnDone) StopSpeaking(); // barge-in
        _toolbox.UserTurn();
        var opening = OpenLiveAsync();
        lock (_gate)
        {
            ChainLocked(async () =>
            {
#pragma warning disable VSTHRD003 // a Task.Run task, awaited on the thread pool: nothing waits for the UI thread
                var live = await opening.ConfigureAwait(false);
#pragma warning restore VSTHRD003
                if (live is null) return;
                talk.Live = live;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var turns = UnseenTurns(live: true);
                await TaskScheduler.Default;
                if (turns.Count > 0) await live.SendTurnsAsync(turns, turnComplete: false).ConfigureAwait(false);
                await live.BeginTalkAsync().ConfigureAwait(false);
            });
        }

        // The microphone opens while the session connects; what is said meanwhile waits in the chain.
        _ = Task.Run(() => OpenMic(talk));
        Touch();
        Refresh();
    }

    private void StopTalk()
    {
        if (_talk is not { } talk) return;
        _talk = null;
        WaveIn? mic;
        lock (_gate)
        {
            talk.Ended = true;
            mic = talk.Mic;
            talk.Mic = null;
            ChainLocked(() => talk.Live?.EndTalkAsync() ?? Task.CompletedTask);
        }

        if (mic is not null) _ = Task.Run(mic.Dispose);
        LevelChanged?.Invoke(0);
        Touch();
        Refresh();
    }

    /// <summary>Off the UI thread: opens the default microphone for <paramref name="talk"/> unless it already ended.</summary>
    private void OpenMic(Talk talk)
    {
        WaveIn? mic = null;
        try
        {
            mic = new WaveIn();
            mic.Data += chunk =>
            {
                lock (_gate)
                {
                    if (!talk.Ended) ChainLocked(() => talk.Live?.SendAudioAsync(chunk) ?? Task.CompletedTask);
                }
            };
            mic.Level += level => Post(() =>
            {
                if (_talk == talk) LevelChanged?.Invoke(level);
            });
            mic.Failed += message => Post(() =>
            {
                if (_talk != talk) return;
                Fail(message, settings: false);
                StopTalk();
            });
            lock (_gate)
            {
                if (talk.Ended) return; // released already: the finally block closes it
                mic.Start();
                talk.Mic = mic;
                mic = null;
            }
        }
        catch (Exception ex)
        {
            Log.Info("The microphone could not open: " + ex.Message);
            Post(() =>
            {
                if (_talk != talk) return;
                Fail(ex.Message, settings: false);
                StopTalk();
            });
        }
        finally
        {
            mic?.Dispose();
        }
    }

    /// <summary>The open voice session, or one being opened: resumed from the last handle within 2 hours, else new.</summary>
    private Task<LiveSession?> OpenLiveAsync()
    {
        if (_live is { IsOpen: true } open) return Task.FromResult<LiveSession?>(open);
        if (_opening is not null) return _opening;
        _live?.Dispose();
        _live = null;

        var resume = _handle is not null && DateTime.UtcNow - _handleTime < HandleLife ? _handle : null;
        if (resume is null)
        {
            foreach (var entry in _entries) entry.SeenByLive = false; // a new session has heard none of the conversation
        }

        var settings = UserSettings.Current;
        var config = new LiveConfig(settings.AssistantVoiceModel, AssistantPrompt.Build(settings.AssistantOptions, DateTime.Today, voice: true),
            new JArray(new JObject { ["functionDeclarations"] = _toolbox.Declarations() }), settings.AssistantVoice);
        var (toolbox, generation, ct) = (_toolbox, _generation, _conversation.Token);
        return _opening = Task.Run(async () =>
        {
            LiveSession? live = null;
            string? error = null;
            var noKey = false;
            try
            {
                if (AssistantKey.Load() is { } key)
                {
                    var session = live = new LiveSession(ConnectAsync, key, config, (call, token) => InvokeToolAsync(toolbox, generation, call.Name, call.Args, token));
                    session.Received += e => OnLiveEvent(generation, e);
                    await session.StartAsync(resume, ct).ConfigureAwait(false);
                }
                else
                {
                    noKey = true;
                }
            }
            catch (Exception ex)
            {
                live?.Dispose();
                live = null;
                if (!ct.IsCancellationRequested) error = ConnectError(ex);
            }

            var opened = live;
            Post(() => Opened(opened, generation, error, noKey));
            return opened;
        });
    }

    private void Opened(LiveSession? live, int generation, string? error, bool noKey)
    {
        if (generation != _generation)
        {
            live?.Dispose();
            return;
        }

        _opening = null;
        _live = live;
        if (live is null)
        {
            if (noKey) AddNoKey();
            if (error is not null)
            {
                Log.Error("The voice session could not start: " + error);
                Fail(error, settings: true);
            }

            StopTalk();
        }

        Refresh();
    }

    /// <summary>Production socket for <see cref="LiveSession"/>: through the system proxy. The URI holds the key: never logged.</summary>
    private static async Task<WebSocket> ConnectAsync(Uri uri, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.Proxy = SystemProxy();
            await socket.ConnectAsync(uri, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The system proxy, answering its challenges with the Windows login unless SSMS already gave it credentials.</summary>
    private static IWebProxy? SystemProxy()
    {
        var proxy = WebRequest.DefaultWebProxy;
        if (proxy is not null && proxy.Credentials is null) proxy.Credentials = CredentialCache.DefaultCredentials;
        return proxy;
    }

    private static string ConnectError(Exception ex) =>
        ex.Message.StartsWith("Could not reach Gemini", StringComparison.Ordinal) || ex.Message.StartsWith("Gemini Live closed", StringComparison.Ordinal) ? ex.Message
        : ex is WebSocketException or HttpRequestException or TimeoutException ? "Could not reach Gemini (proxy or network): " + ex.Message
        : "The voice session could not start: " + ex.Message;

    /// <summary>On the session's receive thread: audio goes straight to the speaker, the rest to the UI thread.</summary>
    private void OnLiveEvent(int generation, LiveEvent e)
    {
        switch (e)
        {
            case AudioOut audio:
                _turnDone = false;
                if (!_dropAudio) Play(audio.Pcm24k);
                break;
            case Interrupted or TurnComplete:
                _turnDone = true;
                _dropAudio = false;
                if (e is Interrupted)
                {
                    lock (_speakerGate) _speaker?.Flush();
                }

                break;
            case SetupComplete or GoAway or ToolCalls or ToolCallsCancelled:
                return;
        }

        Post(() =>
        {
            if (generation == _generation) Handle(e);
        });
    }

    private void Handle(LiveEvent e)
    {
        switch (e)
        {
            case Resumption { Resumable: true, Handle: { Length: > 0 } handle }:
                _handle = handle;
                _handleTime = DateTime.UtcNow;
                break;
            case InputText input:
                _voiceUser = Append(_voiceUser, input.Text, live: true, EntryKind.User);
                break;
            case OutputText output:
                _voiceAnswer = Append(_voiceAnswer, output.Text, live: true);
                break;
            case AudioOut:
                if (_speaking || _dropAudio || Listening || !UserSettings.Current.AssistantSpeak) break;
                _speaking = true;
                _playback.Start();
                Refresh();
                break;
            case Interrupted or TurnComplete:
                _voiceAnswer = null;
                break;
            case ServerError { Message: "Disconnected" }:
                // The session already tried to reconnect with its handle.
                StopTalk();
                CloseLive();
                Fail("Disconnected — press talk to reconnect.", settings: false);
                break;
            case ServerError error:
                Fail("Gemini: " + error.Message, settings: true);
                break;
        }
    }

    /// <summary>Off the UI thread: queues a chunk of the spoken answer, opening the speaker on the first one.</summary>
    private void Play(byte[] pcm)
    {
        if (!UserSettings.Current.AssistantSpeak) return;
        string? failure = null;
        lock (_speakerGate)
        {
            if (_speakerBroken) return;
            try
            {
                if (_speaker is null)
                {
                    _speaker = new WaveOut();
                    _speaker.Failed += message =>
                    {
                        lock (_speakerGate) _speakerBroken = true;
                        Post(() => Fail("The speaker stopped: " + message, settings: false));
                    };
                }

                _speaker.Enqueue(pcm);
            }
            catch (ObjectDisposedException)
            {
                // Closed meanwhile with the session.
            }
            catch (Exception ex)
            {
                _speakerBroken = true; // "No speaker found": answers still show as text
                failure = ex.Message;
            }
        }

        if (failure is not null) Post(() => Fail(failure, settings: false));
    }

    private void OnPlayback()
    {
        bool playing;
        lock (_speakerGate) playing = _speaker?.IsPlaying == true;
        if (_speaking && (playing || !_turnDone)) return;
        _speaking = false;
        _playback.Stop();
        Refresh();
    }

    private void OnIdle()
    {
        if (Listening || _speaking || _opening is not null) return; // asks again in 10 minutes
        CloseLive();
    }

    /// <summary>Closes the voice session (its handle stays for a resume) and the speaker.</summary>
    private void CloseLive()
    {
        _live?.Dispose();
        _live = null;
        _speaking = false;
        _turnDone = true;
        _playback.Stop();
        _idle.Stop();
        WaveOut? speaker;
        lock (_speakerGate)
        {
            speaker = _speaker;
            _speaker = null;
            _speakerBroken = false;
        }

        if (speaker is not null) _ = Task.Run(speaker.Dispose);
        Refresh();
    }

    /// <summary>The user did something: the voice session stays open for another 10 minutes.</summary>
    private void Touch()
    {
        _idle.Stop();
        _idle.Start();
    }

    private void OnAction(AssistantAction action)
    {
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

        var card = action.Kind == "written" ? null : _entries.LastOrDefault(e => e.Kind == EntryKind.Action && e.Action!.Sql == action.Sql);
        if (card?.Action is { } previous)
        {
            // One card per statement: its pending run and its run update the card of its write. A refused
            // run_pending leaves the run pending in the toolbox, so the card keeps its Run; the reason (meant for
            // the model) shows only when it answers the user's own Run.
            var stillPending = action.Kind == "refused" && previous.Kind == "pending";
            card.Action = stillPending ? previous : action;
            if (!stillPending || card.Running) card.Detail = action.Text;
            card.Running = false;
            Updated(card);
            return;
        }

        if (action.Sql is null) return; // nothing to show: the model tells the user why
        card = Add(new ConversationEntry(EntryKind.Action) { Action = action, Detail = action.Text });
        if (action.Kind == "written") card.UndoEdit = WrittenEdit();
        _typedAnswer = _voiceAnswer = null; // words after the card go below it
    }

    /// <summary>The edit just written, as the top of the last query window's undo history (the tools act on that window).</summary>
    private static (ITextUndoHistory, ITextUndoTransaction)? WrittenEdit()
    {
        var registry = (Package.GetGlobalService(typeof(SComponentModel)) as IComponentModel)?.GetService<ITextUndoHistoryRegistry>();
        if (EditorTracker.LastFocused is not { } view || registry is null || !registry.TryGetHistory(view.TextBuffer, out var history)) return null;
        return history.UndoStack.FirstOrDefault() is { } edit ? (history, edit) : null;
    }

    private async Task<JObject> InvokeToolAsync(AssistantToolbox toolbox, int generation, string name, JObject args, CancellationToken ct)
    {
        var result = await toolbox.InvokeAsync(name, args, ct).ConfigureAwait(false);
        if ((string?)result["run"] == "ran")
        {
            Post(() =>
            {
                if (generation != _generation || _entries.LastOrDefault(e => e.Action?.Kind == "ran") is not { } card) return;
                card.Detail = Outcome(result);
                Updated(card);
            });
        }

        return result;
    }

    /// <summary>A run's rows per result set or its error, as the tool told the model (masked below data level 3).</summary>
    private static string Outcome(JObject result)
    {
        if (result["outcome"] is not JObject outcome) return "Still running after 60 seconds.";
        if ((bool?)outcome["succeeded"] == false)
        {
            var error = outcome["error"];
            return (string?)error?["message"] is { } message ? "Failed: " + message : $"Failed with error {(int?)error?["number"]}; its text is withheld at this data level.";
        }

        if (outcome["resultSets"] is not JArray sets) return "Done.";
        if (sets.Count == 0) return "Done; no rows returned.";
        return string.Join(", ", sets.Select(s => (long?)s["rows"] is 1 ? "1 row" : ((long?)s["rows"] ?? 0).ToString("N0", CultureInfo.CurrentCulture) + " rows"));
    }

    /// <summary>The user and assistant turns the live (or text) model has not seen, the last 20 of them; marks them all seen.</summary>
    private List<ContextTurn> UnseenTurns(bool live)
    {
        var turns = new List<ContextTurn>();
        foreach (var entry in _entries.Where(e => e.Kind is EntryKind.User or EntryKind.Assistant && !(live ? e.SeenByLive : e.SeenByText)))
        {
            if (live) entry.SeenByLive = true;
            else entry.SeenByText = true;
            var role = entry.Kind == EntryKind.User ? "user" : "model";
            if (entry.Text.Length > 0) turns.Add(new ContextTurn(role, entry.Text));
            turns.AddRange(entry.Images.Select(i => new ContextTurn(role, "", i.Data, i.Mime)));
        }

        return turns.Skip(Math.Max(0, turns.Count - RecentTurns)).ToList();
    }

    /// <summary>Adds <paramref name="text"/> to a streaming entry, starting one when there is none.</summary>
    private ConversationEntry Append(ConversationEntry? entry, string text, bool live, EntryKind kind = EntryKind.Assistant)
    {
        if (entry is null) return Add(new ConversationEntry(kind, text) { SeenByLive = live, SeenByText = !live });
        entry.Text += text;
        Updated(entry);
        return entry;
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

    private void AddNoKey() => Fail("Add your Gemini API key in Settings to use the assistant.", settings: true);

    private void Refresh()
    {
        State = _opening is not null ? SessionState.Connecting
            : Listening ? SessionState.Listening
            : _speaking ? SessionState.Speaking
            : _live?.IsOpen == true ? SessionState.Live
            : SessionState.Off;
        StateChanged?.Invoke();
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread after what is already queued there; never blocks, never throws.</summary>
#pragma warning disable VSTHRD001 // BeginInvoke keeps streamed words in order and never blocks the caller
    private void Post(Action action) => _ = _ui.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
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

    /// <summary>Appends a voice send to the chain; the caller holds <see cref="_gate"/>.</summary>
    private void ChainLocked(Func<Task> send) =>
        _chain = _chain.ContinueWith(_ => SendAsync(send), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();

    private static async Task SendAsync(Func<Task> send)
    {
        try
        {
            await send().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The session closed or dropped ("Disconnected"); its own event says so.
        }
        catch (Exception ex)
        {
            Log.Error("The voice session could not send.", ex);
        }
    }

    /// <summary>One press-to-talk turn: its microphone and the session its audio goes to. Guarded by <see cref="_gate"/>.</summary>
    private sealed class Talk
    {
        public LiveSession? Live;
        public WaveIn? Mic;
        public bool Ended;
    }
}
