using System.Runtime.InteropServices;

namespace BoosterAI;

/// <summary>Host Windows capture, independent of WSL. Endpoint IDs survive device index changes.</summary>
internal sealed class VoiceAudioWindows : VoiceAudioCapture
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Caps
    {
        public ushort Manufacturer, Product;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public uint Formats;
        public ushort Channels, Reserved;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct Format
    {
        public ushort Tag, Channels;
        public uint Rate, BytesPerSecond;
        public ushort BlockAlign, Bits, Extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public IntPtr Data;
        public uint Length, Recorded;
        public UIntPtr User;
        public uint Flags, Loops;
        public IntPtr Next;
        public UIntPtr Reserved;
    }
    private static IReadOnlyList<(uint Index, VoiceInputDevice Device)> Enumerate()
    {
        var devices = new List<(uint, VoiceInputDevice)>();
        for (uint index = 0; index < waveInGetNumDevs(); index++)
        {
            if (waveInGetDevCapsW((UIntPtr)index, out var caps, (uint)Marshal.SizeOf<Caps>()) != 0) continue;
            // Mmddk.h DRV_QUERYFUNCTIONINSTANCEID / SIZE return the endpoint's persistent ID.
            var sizePtr = Marshal.AllocHGlobal(4);
            try
            {
                Marshal.WriteInt32(sizePtr, 0);
                if (waveInMessage((IntPtr)index, 0x0812, sizePtr, IntPtr.Zero) != 0) continue;
                var size = Marshal.ReadInt32(sizePtr);
                if (size is < 2 or > 65536) continue;
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (waveInMessage((IntPtr)index, 0x0811, buffer, (IntPtr)size) != 0) continue;
                    var endpoint = Marshal.PtrToStringUni(buffer);
                    if (!string.IsNullOrEmpty(endpoint)) devices.Add((index, new("winmm:" + endpoint, caps.Name)));
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { Marshal.FreeHGlobal(sizePtr); }
        }
        return devices;
    }
    internal static IReadOnlyList<VoiceInputDevice> Devices() => Enumerate().Select(d => d.Device).ToArray();
    protected override void Capture(string deviceId, CancellationToken cancellation)
    {
        var devices = Enumerate();
        VoiceAudioBuffer.Select(devices.Select(d => d.Device).ToArray(), deviceId);
        var device = devices.First(d => d.Device.Id == deviceId);
        var format = new Format { Tag = 1, Channels = 1, Rate = VoiceAudioBuffer.SampleRate,
            BytesPerSecond = VoiceAudioBuffer.SampleRate * 2, BlockAlign = 2, Bits = 16 };
        Check(waveInOpen(out var handle, device.Index, ref format, IntPtr.Zero, IntPtr.Zero, 0));
        var buffers = new List<(IntPtr Header, IntPtr Data, bool Prepared)>();
        var headerSize = (uint)Marshal.SizeOf<Header>();
        var pcm = new short[1600];
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var data = Marshal.AllocHGlobal(pcm.Length * 2);
                var header = Marshal.AllocHGlobal((int)headerSize);
                buffers.Add((header, data, false));
                Marshal.StructureToPtr(new Header { Data = data, Length = (uint)pcm.Length * 2 }, header, false);
                Check(waveInPrepareHeader(handle, header, headerSize));
                buffers[i] = (header, data, true);
                Check(waveInAddBuffer(handle, header, headerSize));
            }
            cancellation.ThrowIfCancellationRequested();
            Check(waveInGetID(handle, out var openedIndex));
            if (!Enumerate().Any(d => d.Index == openedIndex && d.Device.Id == deviceId))
                throw LocalVoiceRuntime.Error("voice.error.deviceMissing");
            Check(waveInStart(handle));
            Started();
            while (!cancellation.IsCancellationRequested && !Audio.Full)
            {
                foreach (var buffer in buffers)
                {
                    var header = Marshal.PtrToStructure<Header>(buffer.Header);
                    if ((header.Flags & 1) == 0) continue; // WHDR_DONE
                    Append(header, pcm);
                    header.Recorded = 0;
                    Marshal.StructureToPtr(header, buffer.Header, false);
                    Check(waveInAddBuffer(handle, buffer.Header, headerSize));
                }
                cancellation.WaitHandle.WaitOne(10);
            }
        }
        finally
        {
            waveInReset(handle); // Returns every queued buffer before unprepare/free.
            foreach (var buffer in buffers)
            {
                if (buffer.Prepared)
                {
                    var header = Marshal.PtrToStructure<Header>(buffer.Header);
                    if ((header.Flags & 1) != 0) Append(header, pcm);
                    waveInUnprepareHeader(handle, buffer.Header, headerSize);
                }
                Marshal.FreeHGlobal(buffer.Header);
                Marshal.FreeHGlobal(buffer.Data);
            }
            waveInClose(handle);
        }
    }
    private void Append(Header header, short[] pcm)
    {
        var count = (int)Math.Min(header.Recorded / 2, (uint)pcm.Length);
        Marshal.Copy(header.Data, pcm, 0, count);
        Audio.Append(pcm.AsSpan(0, count));
    }
    private static void Check(uint result)
    {
        if (result != 0) throw LocalVoiceRuntime.Error("voice.error.capture");
    }
    [DllImport("winmm.dll")] private static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint waveInGetDevCapsW(UIntPtr id, out Caps caps, uint size);
    [DllImport("winmm.dll")] private static extern uint waveInMessage(IntPtr id, uint message, IntPtr p1, IntPtr p2);
    [DllImport("winmm.dll")] private static extern uint waveInOpen(out IntPtr handle, uint id, ref Format format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint waveInPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveInUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveInAddBuffer(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveInGetID(IntPtr handle, out uint id);
    [DllImport("winmm.dll")] private static extern uint waveInStart(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint waveInReset(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint waveInClose(IntPtr handle);
}
