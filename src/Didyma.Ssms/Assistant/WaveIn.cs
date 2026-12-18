using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Didyma.Ssms.Assistant;

/// <summary>
/// The default microphone at 16 kHz, mono, 16-bit, in 100 ms buffers (3,200 bytes). A background
/// thread hands out each filled buffer in recording order through <see cref="Data"/> and
/// <see cref="Level"/>, outside any lock. Handlers may call <see cref="Stop"/> or
/// <see cref="Dispose"/>, and may block on the UI thread: those calls wait at most a second for a
/// handler in progress, and buffers filled before a stop but not yet handed out are dropped.
/// </summary>
internal sealed class WaveIn : IDisposable
{
    private const int SampleRate = 16000;
    private const int BufferBytes = SampleRate * 2 / 10;
    private const int BufferCount = 4;
    private const int HandlerWaitMs = 1000;

    private readonly object _gate = new();
    private readonly AutoResetEvent _ready = new(false);
    private readonly ManualResetEventSlim _idle = new(true); // reset while the thread runs a handler
    private readonly IntPtr[] _headers = new IntPtr[BufferCount];
    private readonly IntPtr _handle;
    private readonly Thread? _thread;
    private int _next; // the header the device fills next
    private int _epoch; // bumped by every stop; buffers collected in an earlier epoch are dropped
    private bool _recording;
    private bool _disposed;

    /// <summary>Opens the default microphone; throws "No microphone found" when there is none.</summary>
    public WaveIn()
    {
        try
        {
            if (WinMm.waveInGetNumDevs() == 0) throw new InvalidOperationException("No microphone found");
            var format = WinMm.Pcm16Mono(SampleRate);
            WinMm.Check(WinMm.waveInOpen(out _handle, WinMm.WaveMapper, ref format, _ready.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, WinMm.CallbackEvent));
            for (var i = 0; i < BufferCount; i++)
            {
                _headers[i] = WinMm.AllocHeader(BufferBytes);
                WinMm.Check(WinMm.waveInPrepareHeader(_handle, _headers[i], WinMm.HeaderSize));
            }

            var thread = new Thread(Pump) { IsBackground = true, Name = "Didyma microphone" };
            thread.Start();
            _thread = thread; // only a started thread, so Dispose can always join it
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>A copy of each filled buffer, raised on the recording thread.</summary>
    public event Action<byte[]>? Data;

    /// <summary>The RMS of each buffer's samples, 0–1, raised on the recording thread after <see cref="Data"/>.</summary>
    public event Action<double>? Level;

    /// <summary>The device failed mid-recording (the message says how); recording has stopped. Raised on the recording thread.</summary>
    public event Action<string>? Failed;

    /// <summary>Starts recording; does nothing while recording.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WaveIn));
            if (_recording) return;
            try
            {
                foreach (var header in _headers) Queue(header);
                WinMm.Check(WinMm.waveInStart(_handle));
            }
            catch
            {
                WinMm.waveInReset(_handle); // hands back the buffers already queued
                throw;
            }

            _next = 0;
            _recording = true;
        }
    }

    /// <summary>
    /// Stops recording and drops the part-filled buffer. Once it returns no further <see cref="Data"/>
    /// is raised, except one already in a handler that is still running after a second.
    /// </summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (!_recording) return;
            _recording = false;
            Interlocked.Increment(ref _epoch);
            WinMm.waveInReset(_handle);
        }

        WaitForHandler();
    }

    /// <summary>Stops, closes the device and frees its buffers; safe to call twice and from a handler.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _recording = false;
            Interlocked.Increment(ref _epoch);
            if (_handle != IntPtr.Zero)
            {
                WinMm.waveInReset(_handle);
                foreach (var header in _headers)
                {
                    if (header != IntPtr.Zero) WinMm.waveInUnprepareHeader(_handle, header, WinMm.HeaderSize);
                }

                WinMm.waveInClose(_handle);
            }

            // The thread reads headers only under the lock and after checking _disposed.
            for (var i = 0; i < BufferCount; i++)
            {
                if (_headers[i] != IntPtr.Zero) WinMm.FreeHeader(_headers[i]);
                _headers[i] = IntPtr.Zero;
            }

            _ready.Set();
        }

        // A thread still in a handler ends when the handler returns; its event is then left to the finalizer.
        if (_thread is null || (_thread != Thread.CurrentThread && _thread.Join(HandlerWaitMs))) _ready.Dispose();
    }

    private void Pump()
    {
        try
        {
            while (true)
            {
                _ready.WaitOne();
                List<byte[]> filled;
                string? failure;
                int epoch;
                lock (_gate)
                {
                    if (_disposed) return;
                    filled = Collect(out failure);
                    epoch = Volatile.Read(ref _epoch);
                }

                Raise(filled, epoch);
                if (failure is not null) Run(() => Failed?.Invoke(failure));
            }
        }
        catch (Exception ex)
        {
            // Last resort: an exception leaving this thread would end SSMS. The thread stops, and recording with it.
            Log.Error("The microphone thread failed.", ex);
            lock (_gate)
            {
                if (_disposed) return;
                _recording = false;
                WinMm.waveInReset(_handle);
            }

            Run(() => Failed?.Invoke(ex.Message));
        }
    }

    // Under the lock: copies the filled buffers in recording order (the order they were queued, from
    // _next) and queues them again. A device error stops the recording and is returned as `failure`.
    private List<byte[]> Collect(out string? failure)
    {
        var filled = new List<byte[]>();
        failure = null;
        try
        {
            while (_recording)
            {
                var header = _headers[_next];
                var hdr = WinMm.Read(header);
                if ((hdr.dwFlags & WinMm.WhdrDone) == 0) break;
                var data = new byte[hdr.dwBytesRecorded];
                Marshal.Copy(hdr.lpData, data, 0, data.Length);
                Queue(header);
                _next = (_next + 1) % BufferCount;
                if (data.Length > 0) filled.Add(data);
            }
        }
        catch (Exception ex)
        {
            Log.Error("The microphone stopped.", ex);
            _recording = false;
            WinMm.waveInReset(_handle);
            failure = ex.Message;
        }

        return filled;
    }

    private void Raise(List<byte[]> filled, int epoch)
    {
        foreach (var data in filled)
        {
            // Reset before the epoch check, so a Stop that bumps the epoch after it waits for this handler.
            _idle.Reset();
            try
            {
                if (Volatile.Read(ref _epoch) != epoch) return;
                Run(() => Data?.Invoke(data));
                if (Volatile.Read(ref _epoch) != epoch) return; // a Data handler stopped it
                Run(() => Level?.Invoke(Rms(data)));
            }
            finally
            {
                _idle.Set();
            }
        }
    }

    private static void Run(Action handler)
    {
        try
        {
            handler();
        }
        catch (Exception ex)
        {
            Log.Error("A microphone handler failed.", ex);
        }
    }

    // Bounded: the handler may be blocked on the thread that is stopping (Dispatcher.Invoke on the UI thread).
    private void WaitForHandler()
    {
        if (Thread.CurrentThread != _thread) _idle.Wait(HandlerWaitMs);
    }

    private void Queue(IntPtr header)
    {
        var hdr = WinMm.Read(header);
        hdr.dwFlags &= ~WinMm.WhdrDone;
        hdr.dwBytesRecorded = 0;
        WinMm.Write(header, hdr);
        WinMm.Check(WinMm.waveInAddBuffer(_handle, header, WinMm.HeaderSize));
    }

    private static double Rms(byte[] pcm)
    {
        var samples = pcm.Length / 2;
        if (samples == 0) return 0;
        double sum = 0;
        for (var i = 0; i < samples; i++)
        {
            double sample = (short)(pcm[2 * i] | pcm[2 * i + 1] << 8);
            sum += sample * sample;
        }

        return Math.Sqrt(sum / samples) / 32768;
    }
}
