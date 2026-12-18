using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Didyma.Ssms.Assistant;

/// <summary>
/// The default speaker at 24 kHz, mono, 16-bit. <see cref="Enqueue"/> and <see cref="Flush"/> may be
/// called from any thread; a background thread takes back the buffers the device has played.
/// </summary>
internal sealed class WaveOut : IDisposable
{
    private const int SampleRate = 24000;

    private readonly object _gate = new();
    private readonly AutoResetEvent _done = new(false);
    private readonly List<IntPtr> _free = new();   // unprepared headers
    private readonly List<IntPtr> _queued = new(); // prepared and written
    private readonly IntPtr _handle;
    private readonly Thread? _thread;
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

    /// <summary>Whether any queued audio has not finished playing.</summary>
    public bool IsPlaying
    {
        get
        {
            lock (_gate) return _queued.Count > 0;
        }
    }

    /// <summary>Copies the PCM and queues it after what is already playing.</summary>
    public void Enqueue(byte[] pcm)
    {
        if (pcm.Length == 0) return;
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WaveOut));
            var header = Take(pcm.Length);
            var hdr = WinMm.Read(header);
            Marshal.Copy(pcm, 0, hdr.lpData, pcm.Length);
            hdr.dwBufferLength = (uint)pcm.Length;
            hdr.dwFlags = 0;
            hdr.dwLoops = 0;
            WinMm.Write(header, hdr);
            try
            {
                WinMm.Check(WinMm.waveOutPrepareHeader(_handle, header, WinMm.HeaderSize));
                WinMm.Check(WinMm.waveOutWrite(_handle, header, WinMm.HeaderSize));
            }
            catch
            {
                WinMm.waveOutUnprepareHeader(_handle, header, WinMm.HeaderSize);
                _free.Add(header);
                throw;
            }

            _queued.Add(header);
        }
    }

    /// <summary>Stops playback at once and drops everything queued.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_disposed) return;
            WinMm.Check(WinMm.waveOutReset(_handle)); // marks every queued buffer done before it returns
            Reclaim();
        }
    }

    /// <summary>Stops, closes the device and frees its buffers; safe to call twice.</summary>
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

            _free.AddRange(_queued);
            _queued.Clear();
        }

        _done.Set();
        _thread?.Join(); // the thread never runs caller code, so this is never that thread
        foreach (var header in _free) WinMm.FreeHeader(header);
        _free.Clear();
        _done.Dispose();
    }

    private void Pump()
    {
        while (true)
        {
            _done.WaitOne();
            lock (_gate)
            {
                if (_disposed) return;
                try
                {
                    Reclaim();
                }
                catch (Exception ex)
                {
                    Log.Error("Speaker buffers could not be released.", ex);
                }
            }
        }
    }

    // Moves the headers the device has finished with back to the pool.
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
