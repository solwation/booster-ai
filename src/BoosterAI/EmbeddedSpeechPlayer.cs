using System.Runtime.InteropServices;

namespace BoosterAI;

/// <summary>
/// Plays the embedded voice's 16-bit mono PCM from memory on the host (#706): winmm waveOut on Windows, an AudioQueue on macOS,
/// paplay or aplay through stdin on Linux. Nothing is written to disk and a cancellation stops playback at once.
/// </summary>
internal static class EmbeddedSpeechPlayer
{
    internal static Task<bool> PlayAsync(byte[] pcm, int rate, CancellationToken cancellation)
    {
        if (pcm.Length == 0 || pcm.Length % 2 != 0 || rate is < 8000 or > 96000) return Task.FromResult(false);
        if (OperatingSystem.IsWindows()) return Task.Run(() => PlayWindows(pcm, rate, cancellation), cancellation);
        if (OperatingSystem.IsMacOS()) return Task.Run(() => PlayMac(pcm, rate, cancellation), cancellation);
        return PlayLinuxAsync(pcm, rate, cancellation);
    }

    /// <summary>The player and its arguments for raw PCM on stdin, or null without paplay and aplay.</summary>
    internal static (string Tool, string[] Args)? LinuxPlayer(int rate, Func<string, string?> which)
    {
        if (which("paplay") is { } pulse) return (pulse, ["--raw", "--format=s16le", "--channels=1", $"--rate={rate}"]);
        if (which("aplay") is { } alsa) return (alsa, ["-q", "-t", "raw", "-f", "S16_LE", "-c", "1", "-r", rate.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        return null;
    }

    private static async Task<bool> PlayLinuxAsync(byte[] pcm, int rate, CancellationToken cancellation)
    {
        if (LinuxPlayer(rate, Launcher.WhichOnPath) is not { } player) return false;
        var result = await AssistantSpeech.Run(Prerequisites.Hidden(player.Tool, player.Args), pcm, cancellation).ConfigureAwait(false);
        return result.Code == 0;
    }

    /// <summary>How long the audio lasts, plus a margin for the device to start.</summary>
    internal static TimeSpan Duration(int bytes, int rate) => TimeSpan.FromSeconds(bytes / 2.0 / rate) + TimeSpan.FromSeconds(3);

    // ---- Windows: winmm waveOut ----

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort Tag, Channels;
        public uint Rate, BytesPerSecond;
        public ushort BlockAlign, Bits, Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint Length, Recorded;
        public UIntPtr User;
        public uint Flags, Loops;
        public IntPtr Next;
        public UIntPtr Reserved;
    }

    private const uint WaveMapper = 0xFFFFFFFF, WhdrDone = 1;

    [DllImport("winmm.dll")] private static extern uint waveOutOpen(out IntPtr handle, uint device, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutWrite(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutReset(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutClose(IntPtr handle);

    private static unsafe bool PlayWindows(byte[] pcm, int rate, CancellationToken cancellation)
    {
        var format = new WaveFormat { Tag = 1, Channels = 1, Rate = (uint)rate, BytesPerSecond = (uint)rate * 2, BlockAlign = 2, Bits = 16 };
        if (waveOutOpen(out var device, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0) != 0) return false;
        var size = (uint)Marshal.SizeOf<WaveHeader>();
        var data = Marshal.AllocHGlobal(pcm.Length);
        var header = Marshal.AllocHGlobal((int)size);
        var prepared = false;
        try
        {
            Marshal.Copy(pcm, 0, data, pcm.Length);
            Marshal.StructureToPtr(new WaveHeader { Data = data, Length = (uint)pcm.Length }, header, false);
            if (waveOutPrepareHeader(device, header, size) != 0) return false;
            prepared = true;
            if (waveOutWrite(device, header, size) != 0) return false;
            var deadline = Environment.TickCount64 + (long)Duration(pcm.Length, rate).TotalMilliseconds;
            while ((((WaveHeader*)header)->Flags & WhdrDone) == 0)
            {
                if (cancellation.IsCancellationRequested || Environment.TickCount64 > deadline) return false;
                cancellation.WaitHandle.WaitOne(20);
            }
            return true;
        }
        finally
        {
            // Reset returns the buffer at once, so it can be unprepared and freed safely.
            waveOutReset(device);
            if (prepared) waveOutUnprepareHeader(device, header, size);
            waveOutClose(device);
            Marshal.FreeHGlobal(header);
            Marshal.FreeHGlobal(data);
        }
    }

    // ---- macOS: AudioToolbox output queue ----

    private const string AudioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";

    [StructLayout(LayoutKind.Sequential)]
    private struct QueueBuffer
    {
        public uint Capacity;
        public IntPtr Data;
        public uint ByteSize;
    }

    [DllImport(AudioToolbox)] private static extern unsafe int AudioQueueNewOutput(ref VoiceAudioMac.StreamFormat format, delegate* unmanaged<IntPtr, IntPtr, IntPtr, void> callback, IntPtr user, IntPtr runLoop, IntPtr runLoopMode, uint flags, out IntPtr queue);
    [DllImport(AudioToolbox)] private static extern int AudioQueueAllocateBuffer(IntPtr queue, uint bytes, out IntPtr buffer);
    [DllImport(AudioToolbox)] private static extern int AudioQueueEnqueueBuffer(IntPtr queue, IntPtr buffer, uint packets, IntPtr descriptions);
    [DllImport(AudioToolbox)] private static extern int AudioQueueStart(IntPtr queue, IntPtr startTime);
    [DllImport(AudioToolbox)] private static extern int AudioQueueStop(IntPtr queue, byte immediate);
    [DllImport(AudioToolbox)] private static extern int AudioQueueDispose(IntPtr queue, byte immediate);
    [DllImport(AudioToolbox)] private static extern unsafe int AudioQueueGetProperty(IntPtr queue, uint property, void* data, ref uint size);

    [UnmanagedCallersOnly]
    private static void OnOutput(IntPtr user, IntPtr queue, IntPtr buffer) { }

    private static unsafe bool PlayMac(byte[] pcm, int rate, CancellationToken cancellation)
    {
        var format = new VoiceAudioMac.StreamFormat
        {
            SampleRate = rate,
            FormatId = VoiceAudioMac.FourCC("lpcm"),
            FormatFlags = 4 | 8, // signed integer, packed; native (little) endian
            BytesPerPacket = 2, FramesPerPacket = 1, BytesPerFrame = 2, ChannelsPerFrame = 1, BitsPerChannel = 16,
        };
        if (AudioQueueNewOutput(ref format, &OnOutput, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var queue) != 0) return false;
        try
        {
            if (AudioQueueAllocateBuffer(queue, (uint)pcm.Length, out var buffer) != 0) return false;
            var head = (QueueBuffer*)buffer;
            Marshal.Copy(pcm, 0, head->Data, pcm.Length);
            head->ByteSize = (uint)pcm.Length;
            if (AudioQueueEnqueueBuffer(queue, buffer, 0, IntPtr.Zero) != 0 || AudioQueueStart(queue, IntPtr.Zero) != 0) return false;
            // Not immediate: the queue stops by itself once the enqueued audio has played.
            AudioQueueStop(queue, 0);
            var deadline = Environment.TickCount64 + (long)Duration(pcm.Length, rate).TotalMilliseconds;
            while (true)
            {
                if (cancellation.IsCancellationRequested) return false;
                uint running = 1, size = sizeof(uint);
                if (AudioQueueGetProperty(queue, VoiceAudioMac.FourCC("aqrn"), &running, ref size) != 0 || running == 0) return true;
                if (Environment.TickCount64 > deadline) return true;
                cancellation.WaitHandle.WaitOne(20);
            }
        }
        finally
        {
            AudioQueueStop(queue, 1);
            AudioQueueDispose(queue, 1);
        }
    }
}
