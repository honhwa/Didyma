using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Didyma.Ssms.Assistant;

/// <summary>
/// The default speaker at 24 kHz, mono, 16-bit. <see cref="Enqueue"/> and <see cref="Flush"/> may be
/// called from any thread; a background thread takes back the buffers the device has played. After
/// a device error <see cref="Failed"/> is raised once and later audio is dropped.
/// </summary>
internal sealed class WaveOut : IDisposable
{
    private const int SampleRate = 24000;
    private const int HandlerWaitMs = 1000;

    private readonly object _gate = new();
    private readonly AutoResetEvent _done = new(false);
    private readonly List<IntPtr> _free = new();   // unprepared headers
    private readonly List<IntPtr> _queued = new(); // handed to the device
    private readonly IntPtr _handle;
    private readonly Thread? _thread;
    private bool _failed;
    private bool _disposed;

    /// <summary>Opens the default speaker; throws "No speaker found" when there is none.</summary>
    public WaveOut()
    {
        try
        {
            if (WinMm.waveOutGetNumDevs() == 0) throw new InvalidOperationException("No speaker found");
            var format = WinMm.Pcm16Mono(SampleRate);
            WinMm.Check(WinMm.waveOutOpen(out _handle, WinMm.WaveMapper, ref format, _done.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, WinMm.CallbackEvent));
            var thread = new Thread(Pump) { IsBackground = true, Name = "Didyma speaker" };
            thread.Start();
            _thread = thread; // only a started thread, so Dispose can always join it
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// The device failed mid-stream (the message says how); playback has stopped for good. Raised
    /// once, outside any lock, on the thread that hit the error.
    /// </summary>
    public event Action<string>? Failed;

    /// <summary>Whether any queued audio has not finished playing.</summary>
    public bool IsPlaying
    {
        get
        {
            lock (_gate) return _queued.Count > 0;
        }
    }

    /// <summary>Copies the PCM and queues it after what is already playing; dropped after a failure.</summary>
    public void Enqueue(byte[] pcm)
    {
        if (pcm.Length == 0) return;
        string? failure = null;
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WaveOut));
            if (_failed) return;
            var header = Take(pcm.Length);
            var hdr = WinMm.Read(header);
            Marshal.Copy(pcm, 0, hdr.lpData, pcm.Length);
            hdr.dwBufferLength = (uint)pcm.Length;
            hdr.dwFlags = 0;
            hdr.dwLoops = 0;
            WinMm.Write(header, hdr);
            _queued.Add(header); // before prepare, so a failure takes it back
            try
            {
                WinMm.Check(WinMm.waveOutPrepareHeader(_handle, header, WinMm.HeaderSize));
                WinMm.Check(WinMm.waveOutWrite(_handle, header, WinMm.HeaderSize));
            }
            catch (Exception ex)
            {
                failure = Fail(ex);
            }
        }

        if (failure is not null) RaiseFailed(failure);
    }

    /// <summary>Stops playback at once and drops everything queued.</summary>
    public void Flush()
    {
        string? failure = null;
        lock (_gate)
        {
            if (_disposed) return;
            if (_failed)
            {
                WinMm.waveOutReset(_handle); // still silences the device; nothing is queued to take back
                return;
            }

            try
            {
                WinMm.Check(WinMm.waveOutReset(_handle)); // marks every queued buffer done before it returns
                Reclaim();
            }
            catch (Exception ex)
            {
                failure = Fail(ex);
            }
        }

        if (failure is not null) RaiseFailed(failure);
    }

    /// <summary>Stops, closes the device and frees its buffers; safe to call twice and from a <see cref="Failed"/> handler.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_handle != IntPtr.Zero)
            {
                WinMm.waveOutReset(_handle);
                foreach (var header in _queued) WinMm.waveOutUnprepareHeader(_handle, header, WinMm.HeaderSize);
                WinMm.waveOutClose(_handle);
            }

            // The thread reads headers only under the lock and after checking _disposed.
            _free.AddRange(_queued);
            _queued.Clear();
            foreach (var header in _free) WinMm.FreeHeader(header);
            _free.Clear();
            _done.Set();
        }

        // A thread still in a Failed handler ends when it returns; its event is then left to the finalizer.
        if (_thread is null || (_thread != Thread.CurrentThread && _thread.Join(HandlerWaitMs))) _done.Dispose();
    }

    private void Pump()
    {
        try
        {
            while (true)
            {
                _done.WaitOne();
                string? failure = null;
                lock (_gate)
                {
                    if (_disposed) return;
                    if (_failed) continue;
                    try
                    {
                        Reclaim();
                    }
                    catch (Exception ex)
                    {
                        failure = Fail(ex);
                    }
                }

                if (failure is not null) RaiseFailed(failure);
            }
        }
        catch (Exception ex)
        {
            // Last resort: an exception leaving this thread would end SSMS. The thread stops, and later audio is dropped.
            Log.Error("The speaker thread failed.", ex);
            string? failure = null;
            lock (_gate)
            {
                if (!_disposed && !_failed) failure = Fail(ex); // stops what is queued, too
            }

            if (failure is not null) RaiseFailed(failure);
        }
    }

    // Under the lock: moves the headers the device has finished with back to the pool.
    private void Reclaim()
    {
        for (var i = _queued.Count - 1; i >= 0; i--)
        {
            var header = _queued[i];
            if ((WinMm.Read(header).dwFlags & WinMm.WhdrDone) == 0) continue;
            WinMm.Check(WinMm.waveOutUnprepareHeader(_handle, header, WinMm.HeaderSize));
            _queued.RemoveAt(i);
            _free.Add(header);
        }
    }

    // Under the lock: stops playback for good; the caller raises Failed once it has released the lock.
    private string Fail(Exception ex)
    {
        Log.Error("The speaker stopped.", ex);
        _failed = true;
        WinMm.waveOutReset(_handle);
        foreach (var header in _queued) WinMm.waveOutUnprepareHeader(_handle, header, WinMm.HeaderSize);
        _free.AddRange(_queued);
        _queued.Clear();
        return ex.Message;
    }

    private void RaiseFailed(string message)
    {
        try
        {
            Failed?.Invoke(message);
        }
        catch (Exception ex)
        {
            Log.Error("A speaker handler failed.", ex);
        }
    }

    // A free header whose buffer holds at least `length` bytes; the pool grows only while all are queued.
    private IntPtr Take(int length)
    {
        if (_free.Count == 0) return WinMm.AllocHeader(length);
        var header = _free[_free.Count - 1];
        _free.RemoveAt(_free.Count - 1);
        var hdr = WinMm.Read(header);
        if ((int)hdr.dwUser < length)
        {
            hdr.lpData = Marshal.ReAllocHGlobal(hdr.lpData, (IntPtr)length);
            hdr.dwUser = (IntPtr)length;
            WinMm.Write(header, hdr);
        }

        return header;
    }
}
