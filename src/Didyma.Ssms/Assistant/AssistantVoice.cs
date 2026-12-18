using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Didyma.Core.Assistant.Gemini;
using Didyma.Ssms.Options;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;

namespace Didyma.Ssms.Assistant;

/// <summary>
/// The voice half of an Assistant conversation: voice mode streams the default microphone into a Gemini Live
/// session, which decides when the user has finished and answers through the default speaker; speaking over an
/// answer interrupts it. Also the session's life: opened when voice mode first turns on, closed after 10 minutes
/// without input (voice mode turns off then too), resumed within 2 hours from its last handle. Public members are
/// called on the UI thread and raise their events there; the devices and the network are used off it.
/// </summary>
internal sealed class AssistantVoice : IDisposable
{
    private static readonly TimeSpan IdleClose = TimeSpan.FromMinutes(10), HandleLife = TimeSpan.FromHours(2);

    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly Func<(LiveConfig Config, Func<ToolCall, CancellationToken, Task<JObject>> InvokeTool)> _prepare;
    private readonly Func<IReadOnlyList<ContextTurn>> _unseenTurns;
    private readonly DispatcherTimer _idle = new() { Interval = IdleClose };
    private readonly DispatcherTimer _playback = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly object _gate = new(); // the send chain, and each talk's microphone and session
    private readonly object _speakerGate = new();
    private Task _chain = Task.CompletedTask; // sends, strictly in the order they were made
    private CancellationTokenSource _stop = new(); // cancelled by Reset and Dispose, never disposed
    private int _generation; // bumped by Reset: work posted for the old conversation is dropped
    private LiveSession? _live;
    private Task<LiveSession?>? _opening;
    private string? _handle;
    private DateTime _handleTime;
    private Talk? _talk;
    private WaveOut? _speaker;
    private bool _speakerBroken;
    private int _epoch; // bumped by CloseLive under _speakerGate: a late chunk of a closed session never reopens the speaker
    private volatile bool _dropAudio; // the rest of an answer the user cut off
    private volatile bool _turnDone = true; // no spoken answer is streaming in; both set on the receive thread
    private bool _speaking;

    /// <param name="prepare">The setup and the tool runner for a session about to open, read at every open.</param>
    /// <param name="unseenTurns">The conversation's turns the voice session has not heard yet; marks them heard.</param>
    public AssistantVoice(Func<(LiveConfig Config, Func<ToolCall, CancellationToken, Task<JObject>> InvokeTool)> prepare, Func<IReadOnlyList<ContextTurn>> unseenTurns)
    {
        _prepare = prepare;
        _unseenTurns = unseenTurns;
        _idle.Tick += (_, _) => OnIdle();
        _playback.Tick += (_, _) => OnPlayback();
    }

    /// <summary>A new session is opening that has heard none of the conversation.</summary>
    public event Action? FreshSession;

    /// <summary>More of the user's words, as transcribed.</summary>
    public event Action<string>? Heard;

    /// <summary>More of the assistant's spoken words.</summary>
    public event Action<string>? Said;

    /// <summary>The model is answering: its voice arrives (its words follow, transcribed behind it).</summary>
    public event Action? Answering;

    /// <summary>The spoken answer ended or was interrupted.</summary>
    public event Action? AnswerEnded;

    /// <summary>Something went wrong: the message for the user, and whether Settings may fix it.</summary>
    public event Action<string, bool>? Failed;

    public event Action? StateChanged;

    /// <summary>The microphone's level (0–1) every 100 ms while listening, and 0 when it stops.</summary>
    public event Action<double>? LevelChanged;

    /// <summary>Voice mode is on: the microphone streams to the session until the user turns it off.</summary>
    public bool Listening => _talk is not null;

    public bool Connecting => _opening is not null;

    public bool Speaking => _speaking;

    public bool IsOpen => _live?.IsOpen == true;

    /// <summary>Turns voice mode on (opening the session if needed) or off.</summary>
    public void Toggle()
    {
        if (Listening) StopTalk();
        else StartTalk();
    }

    /// <summary>Adds <paramref name="turns"/> to the open session's context without asking it to answer; false when no session is open.</summary>
    public bool SendContext(IReadOnlyList<ContextTurn> turns)
    {
        if (_live is not { IsOpen: true } live) return false;
        if (turns.Count > 0)
        {
            lock (_gate) ChainLocked(() => live.SendTurnsAsync(turns, turnComplete: false));
        }

        return true;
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
        StateChanged?.Invoke();
    }

    /// <summary>The user did something: the session stays open for another 10 minutes.</summary>
    public void Touch()
    {
        _idle.Stop();
        _idle.Start();
    }

    /// <summary>A new conversation: closes the session and forgets its handle, so nothing of the old one is resumed.</summary>
    public void Reset()
    {
        StopTalk();
        _generation++;
        _stop.Cancel();
        _stop = new CancellationTokenSource();
        _opening = null;
        _handle = null;
        CloseLive();
    }

    public void Dispose()
    {
        StopTalk();
        _generation++;
        _stop.Cancel();
        CloseLive();
    }

    private void StartTalk()
    {
        var talk = new Talk();
        _talk = talk;
        if (_speaking || !_turnDone) StopSpeaking(); // barge-in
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
                var turns = _unseenTurns();
                await TaskScheduler.Default;
                if (turns.Count > 0) await live.SendTurnsAsync(turns, turnComplete: false).ConfigureAwait(false);
            });
        }

        // The microphone opens while the session connects; what is said meanwhile waits in the chain.
        _ = Task.Run(() => OpenMic(talk));
        Touch();
        StateChanged?.Invoke();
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
            ChainLocked(() => talk.Live?.EndAudioAsync() ?? Task.CompletedTask);
        }

        if (mic is not null) _ = Task.Run(mic.Dispose);
        LevelChanged?.Invoke(0);
        Touch();
        StateChanged?.Invoke();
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
            mic.Level += level => _ui.Post(() =>
            {
                if (_talk == talk) LevelChanged?.Invoke(level);
            });
            mic.Failed += message => _ui.Post(() =>
            {
                if (_talk != talk) return;
                Failed?.Invoke(message, false);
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
            _ui.Post(() =>
            {
                if (_talk != talk) return;
                Failed?.Invoke(ex.Message, false);
                StopTalk();
            });
        }
        finally
        {
            mic?.Dispose();
        }
    }

    /// <summary>The open session, or one being opened: resumed from the last handle within 2 hours, else new.</summary>
    private Task<LiveSession?> OpenLiveAsync()
    {
        if (_live is { IsOpen: true } open) return Task.FromResult<LiveSession?>(open);
        if (_opening is not null) return _opening;
        _live?.Dispose();
        _live = null;

        var resume = _handle is not null && DateTime.UtcNow - _handleTime < HandleLife ? _handle : null;
        if (resume is null) FreshSession?.Invoke();
        var (config, invokeTool) = _prepare();
        var (generation, ct) = (_generation, _stop.Token);
        int epoch;
        lock (_speakerGate) epoch = _epoch;
        return _opening = Task.Run(async () =>
        {
            LiveSession? live = null;
            string? error = null;
            var noKey = false;
            try
            {
                if (AssistantKey.Load() is { } key)
                {
                    var session = live = new LiveSession(ConnectAsync, key, config, invokeTool);
                    session.Received += e => OnLiveEvent(generation, epoch, e);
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
            _ui.Post(() => Opened(opened, generation, error, noKey, resume is not null));
            return opened;
        });
    }

    private void Opened(LiveSession? live, int generation, string? error, bool noKey, bool resumed)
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
            if (noKey) Failed?.Invoke(AssistantSession.NoKeyMessage, true);
            if (error is not null)
            {
                Log.Error("The voice session could not start: " + error);
                Failed?.Invoke(error, true);

                // Refused, not unreachable: the handle may be what Gemini refused, so the next talk starts afresh (and replays the log).
                if (resumed && !error.StartsWith("Could not reach Gemini", StringComparison.Ordinal)) _handle = null;
            }

            StopTalk();
        }

        StateChanged?.Invoke();
    }

    /// <summary>Production socket for <see cref="LiveSession"/>: through the system proxy, the key in the handshake's header (never in the URI, never logged).</summary>
    private static async Task<WebSocket> ConnectAsync(Uri uri, string key, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.Proxy = GeminiHttp.SystemProxy();
            socket.Options.SetRequestHeader("x-goog-api-key", key);
            await socket.ConnectAsync(uri, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static string ConnectError(Exception ex) =>
        ex.Message.StartsWith("Could not reach Gemini", StringComparison.Ordinal) || ex.Message.StartsWith("Gemini Live closed", StringComparison.Ordinal) ? ex.Message
        : ex is WebSocketException or HttpRequestException or TimeoutException ? "Could not reach Gemini (proxy or network): " + ex.Message
        : "The voice session could not start: " + ex.Message;

    /// <summary>On the session's receive thread: audio goes straight to the speaker, the rest to the UI thread.</summary>
    private void OnLiveEvent(int generation, int epoch, LiveEvent e)
    {
        switch (e)
        {
            case AudioOut audio:
                _turnDone = false;
                if (!_dropAudio) Play(audio.Pcm24k, epoch);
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

        _ui.Post(() =>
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
                if (!string.IsNullOrWhiteSpace(input.Text)) Touch(); // speech is input: voice mode stays on
                Heard?.Invoke(input.Text);
                break;
            case OutputText output:
                Said?.Invoke(output.Text);
                break;
            case AudioOut:
                if (!_dropAudio) Answering?.Invoke();
                if (_speaking || _dropAudio || !UserSettings.Current.AssistantSpeak) break;
                _speaking = true;
                _playback.Start();
                StateChanged?.Invoke();
                break;
            case Interrupted or TurnComplete:
                AnswerEnded?.Invoke();
                break;
            case ServerError { Message: "Disconnected" }:
                // The session already tried to reconnect with its handle.
                StopTalk();
                CloseLive();
                Failed?.Invoke("Disconnected — press talk to reconnect.", false);
                break;
            case ServerError error:
                Failed?.Invoke("Gemini: " + error.Message, true);
                break;
        }
    }

    /// <summary>
    /// Off the UI thread: queues a chunk of the spoken answer of the session opened in <paramref name="epoch"/>,
    /// opening the speaker on the first one. The device opens outside the lock the UI thread also takes.
    /// </summary>
    private void Play(byte[] pcm, int epoch)
    {
        if (!UserSettings.Current.AssistantSpeak) return;
        WaveOut? speaker;
        lock (_speakerGate)
        {
            if (_speakerBroken || epoch != _epoch) return;
            speaker = _speaker;
        }

        string? failure = null;
        if (speaker is null)
        {
            WaveOut? opened = null;
            try
            {
                opened = new WaveOut();
                opened.Failed += message =>
                {
                    lock (_speakerGate) _speakerBroken = true;
                    _ui.Post(() => Failed?.Invoke("The speaker stopped: " + message, false));
                };
            }
            catch (Exception ex)
            {
                failure = ex.Message; // "No speaker found": answers still show as text
            }

            lock (_speakerGate)
            {
                if (failure is not null) _speakerBroken = true;
                else if (_speaker is null && epoch == _epoch) (_speaker, opened) = (opened, null);
                speaker = epoch == _epoch ? _speaker : null;
            }

            opened?.Dispose(); // another thread opened one first, or the session closed meanwhile
        }

        try
        {
            speaker?.Enqueue(pcm);
        }
        catch (ObjectDisposedException)
        {
            // Closed meanwhile with the session.
        }

        if (failure is not null) _ui.Post(() => Failed?.Invoke(failure, false));
    }

    private void OnPlayback()
    {
        bool playing;
        lock (_speakerGate) playing = _speaker?.IsPlaying == true;
        if (_speaking && (playing || !_turnDone)) return;
        _speaking = false;
        _playback.Stop();
        StateChanged?.Invoke();
    }

    private void OnIdle()
    {
        if (_speaking || _opening is not null) return; // asks again in 10 minutes
        if (Listening)
        {
            StopTalk();
            Failed?.Invoke("Voice mode turned off after 10 minutes without speech.", false);
        }

        CloseLive();
    }

    /// <summary>Closes the session (its handle stays for a resume) and the speaker.</summary>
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
            _epoch++;
        }

        if (speaker is not null) _ = Task.Run(speaker.Dispose);
        AnswerEnded?.Invoke(); // an answer under way never ends now; the next words start a new turn
        StateChanged?.Invoke();
    }

    /// <summary>Appends a send to the chain; the caller holds <see cref="_gate"/>.</summary>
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

    /// <summary>One stretch of voice mode: its microphone and the session its audio goes to. Guarded by <see cref="_gate"/>.</summary>
    private sealed class Talk
    {
        public LiveSession? Live;
        public WaveIn? Mic;
        public bool Ended;
    }
}
