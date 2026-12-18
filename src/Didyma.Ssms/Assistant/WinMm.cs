using System;
using System.Runtime.InteropServices;

namespace Didyma.Ssms.Assistant;

/// <summary>
/// The winmm.dll wave calls behind the assistant's microphone and speaker. Devices signal finished
/// buffers through an event handle (CALLBACK_EVENT), never a callback function, and every WAVEHDR
/// and its buffer live in unmanaged memory, so the driver never holds memory the GC can move.
/// </summary>
internal static class WinMm
{
    /// <summary>WAVE_MAPPER: the default device.</summary>
    public const uint WaveMapper = 0xFFFFFFFF;

    /// <summary>CALLBACK_EVENT: dwCallback is an event handle the device sets.</summary>
    public const uint CallbackEvent = 0x00050000;

    /// <summary>WHDR_DONE: the device has finished with the buffer.</summary>
    public const uint WhdrDone = 0x00000001;

    /// <summary>The cbwh every header call takes.</summary>
    public static readonly int HeaderSize = Marshal.SizeOf<WaveHdr>();

    /// <summary>WAVEFORMATEX (mmeapi.h).</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    /// <summary>WAVEHDR (mmeapi.h); pointer-sized fields are IntPtr so the layout fits x64 and Arm64.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    /// <summary>16-bit mono PCM at <paramref name="sampleRate"/>.</summary>
    public static WaveFormatEx Pcm16Mono(int sampleRate) => new()
    {
        wFormatTag = 1, // WAVE_FORMAT_PCM
        nChannels = 1,
        nSamplesPerSec = (uint)sampleRate,
        nAvgBytesPerSec = (uint)sampleRate * 2,
        nBlockAlign = 2,
        wBitsPerSample = 16,
    };

    /// <summary>Throws for any MMRESULT but MMSYSERR_NOERROR.</summary>
    public static void Check(uint result)
    {
        if (result != 0) throw new InvalidOperationException($"Audio device error {result}");
    }

    /// <summary>
    /// A zeroed, unprepared WAVEHDR in unmanaged memory with its own unmanaged buffer of
    /// <paramref name="capacity"/> bytes; dwUser holds the capacity. Free it with <see cref="FreeHeader"/>.
    /// </summary>
    public static IntPtr AllocHeader(int capacity)
    {
        var header = Marshal.AllocHGlobal(HeaderSize);
        Write(header, new WaveHdr { lpData = Marshal.AllocHGlobal(capacity), dwBufferLength = (uint)capacity, dwUser = (IntPtr)capacity });
        return header;
    }

    /// <summary>Frees a header from <see cref="AllocHeader"/> and its buffer; it must be unprepared and the device closed or reset.</summary>
    public static void FreeHeader(IntPtr header)
    {
        Marshal.FreeHGlobal(Read(header).lpData);
        Marshal.FreeHGlobal(header);
    }

    /// <summary>Copies the header out of unmanaged memory.</summary>
    public static WaveHdr Read(IntPtr header) => Marshal.PtrToStructure<WaveHdr>(header);

    /// <summary>Copies the header into unmanaged memory; only while the device does not own it.</summary>
    public static void Write(IntPtr header, WaveHdr value) => Marshal.StructureToPtr(value, header, fDeleteOld: false);

    [DllImport("winmm.dll")]
    public static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll")]
    public static extern uint waveInOpen(out IntPtr hwi, uint uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    public static extern uint waveInPrepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    public static extern uint waveInAddBuffer(IntPtr hwi, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    public static extern uint waveInStart(IntPtr hwi);

    [DllImport("winmm.dll")]
    public static extern uint waveInReset(IntPtr hwi);

    [DllImport("winmm.dll")]
    public static extern uint waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    public static extern uint waveInClose(IntPtr hwi);

    [DllImport("winmm.dll")]
    public static extern uint waveOutGetNumDevs();

    [DllImport("winmm.dll")]
    public static extern uint waveOutOpen(out IntPtr hwo, uint uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    public static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    public static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    public static extern uint waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    public static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    public static extern uint waveOutClose(IntPtr hwo);
}
