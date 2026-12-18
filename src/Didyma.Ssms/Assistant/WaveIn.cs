using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Didyma.Ssms.Assistant;

/// <summary>
/// The default microphone at 16 kHz, mono, 16-bit, in 100 ms buffers (3,200 bytes). A background
/// thread hands out each filled buffer in recording order through <see cref="Data"/> and
/// <see cref="Level"/>. Handlers run on that thread while it holds the device, so they must not
/// wait for a thread that is calling <see cref="Stop"/> or <see cref="Dispose"/>; they may call
/// either themselves.
/// </summary>
internal sealed class WaveIn : IDisposable
{
    private const int SampleRate = 16000;
    private const int BufferBytes = SampleRate * 2 / 10;
    private const int BufferCount = 4;

    private readonly object _gate = new();
    private readonly AutoResetEvent _ready = new(false);
    private readonly IntPtr[] _headers = new IntPtr[BufferCount];
    private readonly IntPtr _handle;
    private readonly Thread? _thread;
    private int _next; // the header the device fills next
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

    /// <summary>Stops recording and drops the part-filled buffer; no <see cref="Data"/> is raised once it returns.</summary>
    public void Stop()
    {
        // The lock waits out a delivery in progress; after it the thread sees _recording false.
        lock (_gate)
        {
            if (!_recording) return;
            _recording = false;
            WinMm.waveInReset(_handle);
        }
    }

    /// <summary>Stops, closes the device and frees its buffers; safe to call twice and from a handler.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _recording = false;
            if (_handle != IntPtr.Zero)
            {
                WinMm.waveInReset(_handle);
                foreach (var header in _headers)
                {
                    if (header != IntPtr.Zero) WinMm.waveInUnprepareHeader(_handle, header, WinMm.HeaderSize);
                }

                WinMm.waveInClose(_handle);
            }
        }

        _ready.Set();
        if (_thread is not null && _thread != Thread.CurrentThread) _thread.Join();
        for (var i = 0; i < BufferCount; i++)
        {
            if (_headers[i] != IntPtr.Zero) WinMm.FreeHeader(_headers[i]);
            _headers[i] = IntPtr.Zero;
        }

        _ready.Dispose();
    }

    private void Pump()
    {
        while (true)
        {
            _ready.WaitOne();
            lock (_gate)
            {
                if (_disposed) return;
                try
                {
                    Deliver();
                }
                catch (Exception ex)
                {
                    Log.Error("Microphone audio could not be read.", ex);
                }

                if (_disposed) return; // a handler disposed it: the buffers and the event are gone
            }
        }
    }

    // Buffers fill in the order they were queued, so walk them from _next to keep the audio in order.
    private void Deliver()
    {
        while (_recording)
        {
            var header = _headers[_next];
            var hdr = WinMm.Read(header);
            if ((hdr.dwFlags & WinMm.WhdrDone) == 0) return;
            var data = new byte[hdr.dwBytesRecorded];
            Marshal.Copy(hdr.lpData, data, 0, data.Length);
            Queue(header);
            _next = (_next + 1) % BufferCount;
            if (data.Length == 0) continue;
            Data?.Invoke(data);
            if (_recording) Level?.Invoke(Rms(data)); // a Data handler may have stopped it
        }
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
