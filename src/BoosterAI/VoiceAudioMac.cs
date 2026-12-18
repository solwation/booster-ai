using System.Runtime.InteropServices;

namespace BoosterAI;

/// <summary>Microphone permission as macOS reports it (AVAuthorizationStatus).</summary>
internal enum MicrophoneAccess { NotDetermined, Restricted, Denied, Granted }

/// <summary>
/// CoreAudio input devices (by their stable UID, never "default") recorded through an AudioQueue that converts to the same
/// mono 16 kHz signed 16-bit PCM as <see cref="VoiceAudioLinux"/> (#636). The microphone permission is checked, and asked for
/// once, before the queue opens; a refusal names the System Settings page that grants it.
/// </summary>
internal sealed unsafe class VoiceAudioMac : VoiceAudioCapture
{
    internal const string Prefix = "coreaudio:";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
    private const string AudioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const uint SystemObject = 1;
    private const uint Utf8 = 0x08000100; // kCFStringEncodingUTF8
    private const int BufferBytes = VoiceAudioBuffer.SampleRate / 10 * sizeof(short); // 100 ms per buffer

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyAddress(uint selector, uint scope)
    {
        public uint Selector = selector, Scope = scope, Element = 0; // kAudioObjectPropertyElementMain
    }

    /// <summary>AudioStreamBasicDescription.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct StreamFormat
    {
        public double SampleRate;
        public uint FormatId, FormatFlags, BytesPerPacket, FramesPerPacket, BytesPerFrame, ChannelsPerFrame, BitsPerChannel, Reserved;
    }

    /// <summary>The head of AudioQueueBuffer.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct QueueBuffer
    {
        public uint Capacity;
        public IntPtr Data;
        public uint ByteSize;
    }

    private sealed class InputState(VoiceAudioBuffer audio)
    {
        internal readonly VoiceAudioBuffer Audio = audio;
        internal volatile bool Stopping, Failed;
    }

    internal static uint FourCC(string code) => (uint)(code[0] << 24 | code[1] << 16 | code[2] << 8 | code[3]);

    /// <summary>Mono 16 kHz native-endian signed 16-bit linear PCM; the AudioQueue converts the device's own format to it.</summary>
    internal static StreamFormat Format() => new()
    {
        SampleRate = VoiceAudioBuffer.SampleRate,
        FormatId = FourCC("lpcm"),
        FormatFlags = 4 | 8, // kLinearPCMFormatFlagIsSignedInteger | kLinearPCMFormatFlagIsPacked
        BytesPerPacket = sizeof(short), FramesPerPacket = 1, BytesPerFrame = sizeof(short),
        ChannelsPerFrame = 1, BitsPerChannel = 16,
    };

    /// <summary>Only devices with input streams and a UID qualify; the UID survives reboots and replugging.</summary>
    internal static VoiceInputDevice? ParseDevice(string? uid, string? name, uint inputStreamBytes) =>
        inputStreamBytes == 0 || string.IsNullOrWhiteSpace(uid)
            ? null : new(Prefix + uid, string.IsNullOrWhiteSpace(name) ? uid : name.Trim());

    internal static MicrophoneAccess ParseAuthorization(long status) => status switch
    {
        0 => MicrophoneAccess.NotDetermined,
        1 => MicrophoneAccess.Restricted,
        3 => MicrophoneAccess.Granted,
        _ => MicrophoneAccess.Denied,
    };

    /// <summary>Throws the System Settings hint for a refused permission; true when macOS still has to ask the user.</summary>
    internal static bool MustAsk(MicrophoneAccess access) => access switch
    {
        MicrophoneAccess.Granted => false,
        MicrophoneAccess.NotDetermined => true,
        _ => throw LocalVoiceRuntime.Error("voice.error.microphoneDenied"),
    };

    internal static IReadOnlyList<VoiceInputDevice> Devices() => Enumerate().Select(d => d.Device).ToList();

    private static List<(uint Id, VoiceInputDevice Device)> Enumerate()
    {
        var result = new List<(uint, VoiceInputDevice)>();
        try
        {
            var address = new PropertyAddress(FourCC("dev#"), FourCC("glob"));
            if (AudioObjectGetPropertyDataSize(SystemObject, ref address, 0, IntPtr.Zero, out var size) != 0 || size == 0) return result;
            var ids = new uint[size / sizeof(uint)];
            fixed (uint* data = ids)
                if (AudioObjectGetPropertyData(SystemObject, ref address, 0, IntPtr.Zero, ref size, data) != 0) return result;
            foreach (var id in ids.AsSpan(0, (int)(size / sizeof(uint))))
            {
                var streams = new PropertyAddress(FourCC("stm#"), FourCC("inpt"));
                if (AudioObjectGetPropertyDataSize(id, ref streams, 0, IntPtr.Zero, out var streamBytes) != 0) continue;
                var device = ParseDevice(StringProperty(id, "uid "), StringProperty(id, "lnam"), streamBytes);
                if (device is not null && result.All(d => d.Item2.Id != device.Id)) result.Add((id, device));
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return result;
    }

    private static string? StringProperty(uint device, string selector)
    {
        var address = new PropertyAddress(FourCC(selector), FourCC("glob"));
        var size = (uint)IntPtr.Size;
        IntPtr value;
        if (AudioObjectGetPropertyData(device, ref address, 0, IntPtr.Zero, ref size, &value) != 0 || value == IntPtr.Zero) return null;
        try { return ToManaged(value); }
        finally { CFRelease(value); }
    }

    private static bool IsAlive(uint device)
    {
        var address = new PropertyAddress(FourCC("livn"), FourCC("glob"));
        var size = (uint)sizeof(uint);
        uint alive;
        return AudioObjectGetPropertyData(device, ref address, 0, IntPtr.Zero, ref size, &alive) == 0 && alive != 0;
    }

    protected override void Capture(string deviceId, CancellationToken cancellation)
    {
        var selected = Enumerate().FirstOrDefault(d => d.Device.Id == deviceId);
        if (selected.Device is null) throw LocalVoiceRuntime.Error("voice.error.deviceMissing");
        if (MustAsk(Authorization()) && !RequestAccess(cancellation)) throw LocalVoiceRuntime.Error("voice.error.microphoneDenied");
        cancellation.ThrowIfCancellationRequested();
        var format = Format();
        var state = new InputState(Audio);
        var handle = GCHandle.Alloc(state);
        var queue = IntPtr.Zero;
        try
        {
            Check(AudioQueueNewInput(ref format, &OnInput, GCHandle.ToIntPtr(handle), IntPtr.Zero, IntPtr.Zero, 0, out queue));
            var uid = FromManaged(deviceId[Prefix.Length..]);
            try { Check(AudioQueueSetProperty(queue, FourCC("aqcd"), &uid, (uint)IntPtr.Size)); } // kAudioQueueProperty_CurrentDevice
            finally { CFRelease(uid); }
            for (var i = 0; i < 4; i++)
            {
                Check(AudioQueueAllocateBuffer(queue, BufferBytes, out var buffer));
                Check(AudioQueueEnqueueBuffer(queue, buffer, 0, IntPtr.Zero));
            }
            cancellation.ThrowIfCancellationRequested();
            Check(AudioQueueStart(queue, IntPtr.Zero));
            Started();
            var checkedAt = Environment.TickCount64;
            while (!cancellation.IsCancellationRequested && !Audio.Full)
            {
                if (state.Failed) throw LocalVoiceRuntime.Error("voice.error.capture");
                if (Environment.TickCount64 - checkedAt >= 250)
                {
                    // A replugged or removed microphone must end the recording rather than fall back to another device.
                    if (!IsAlive(selected.Id)) throw LocalVoiceRuntime.Error("voice.error.capture");
                    checkedAt = Environment.TickCount64;
                }
                cancellation.WaitHandle.WaitOne(20);
            }
        }
        finally
        {
            state.Stopping = true;
            if (queue != IntPtr.Zero)
            {
                // Synchronous: once Dispose returns no callback can still reference the state handle.
                AudioQueueStop(queue, 1);
                AudioQueueDispose(queue, 1);
            }
            handle.Free();
        }
    }

    [UnmanagedCallersOnly]
    private static void OnInput(IntPtr user, IntPtr queue, IntPtr buffer, IntPtr start, uint packets, IntPtr descriptions)
    {
        try
        {
            if (GCHandle.FromIntPtr(user).Target is not InputState state || state.Stopping) return;
            var data = (QueueBuffer*)buffer;
            if (data->ByteSize % sizeof(short) != 0 || data->ByteSize > data->Capacity) { state.Failed = true; return; }
            state.Audio.Append(new ReadOnlySpan<short>((void*)data->Data, (int)(data->ByteSize / sizeof(short))));
            if (!state.Stopping && AudioQueueEnqueueBuffer(queue, buffer, 0, IntPtr.Zero) != 0) state.Failed = true;
        }
        catch { /* An exception must never unwind into the audio thread. */ }
    }

    private static void Check(int status) { if (status != 0) throw LocalVoiceRuntime.Error("voice.error.capture"); }

    // ---- Microphone permission (AVCaptureDevice through the Objective-C runtime) ----

    private static readonly object accessGate = new();
    private static TaskCompletionSource<bool>? accessAnswer;
    private static IntPtr accessBlock;

    private static (IntPtr Class, IntPtr MediaType) CaptureDevice()
    {
        var foundation = NativeLibrary.Load("/System/Library/Frameworks/AVFoundation.framework/AVFoundation");
        var mediaType = Marshal.ReadIntPtr(NativeLibrary.GetExport(foundation, "AVMediaTypeAudio"));
        var type = objc_getClass("AVCaptureDevice");
        if (type == IntPtr.Zero || mediaType == IntPtr.Zero) throw LocalVoiceRuntime.Error("voice.error.capture");
        return (type, mediaType);
    }

    /// <summary>Reads the permission without asking; safe in tests and on machines without a microphone.</summary>
    internal static MicrophoneAccess Authorization()
    {
        var (type, mediaType) = CaptureDevice();
        return ParseAuthorization(SendInteger(type, sel_registerName("authorizationStatusForMediaType:"), mediaType));
    }

    /// <summary>Shows the system prompt once and waits for the answer (which macOS delivers on another thread).</summary>
    private static bool RequestAccess(CancellationToken cancellation)
    {
        Task<bool> answer;
        lock (accessGate)
        {
            if (accessAnswer is null || accessAnswer.Task.IsCompleted)
            {
                accessAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var (type, mediaType) = CaptureDevice();
                SendVoid(type, sel_registerName("requestAccessForMediaType:completionHandler:"), mediaType, AccessBlock());
            }
            answer = accessAnswer.Task;
        }
        return answer.Wait(Timeout.Infinite, cancellation) && answer.Result;
    }

    /// <summary>
    /// A global block literal (BLOCK_IS_GLOBAL, so Block_copy/Block_release leave it alone) whose invoke function is
    /// <see cref="OnAccess"/>. Allocated once and kept for the process lifetime.
    /// </summary>
    private static IntPtr AccessBlock()
    {
        if (accessBlock != IntPtr.Zero) return accessBlock;
        var system = NativeLibrary.Load("/usr/lib/libSystem.B.dylib");
        var descriptor = (nuint*)NativeMemory.AllocZeroed(2, (nuint)sizeof(nuint));
        descriptor[1] = (nuint)(3 * IntPtr.Size + 2 * sizeof(int)); // isa, flags, reserved, invoke, descriptor
        var block = (byte*)NativeMemory.AllocZeroed(descriptor[1]);
        *(IntPtr*)block = NativeLibrary.GetExport(system, "_NSConcreteGlobalBlock");
        *(int*)(block + IntPtr.Size) = 1 << 28; // BLOCK_IS_GLOBAL
        *(IntPtr*)(block + IntPtr.Size + 8) = (IntPtr)(delegate* unmanaged<IntPtr, byte, void>)&OnAccess;
        *(IntPtr*)(block + IntPtr.Size + 8 + IntPtr.Size) = (IntPtr)descriptor;
        return accessBlock = (IntPtr)block;
    }

    [UnmanagedCallersOnly]
    private static void OnAccess(IntPtr block, byte granted)
    {
        try { lock (accessGate) accessAnswer?.TrySetResult(granted != 0); }
        catch { /* Never unwind into the system's dispatch queue. */ }
    }

    // ---- CoreFoundation strings ----

    private static string? ToManaged(IntPtr value)
    {
        var length = CFStringGetLength(value);
        var max = CFStringGetMaximumSizeForEncoding(length, Utf8) + 1;
        if (max <= 0 || max > 4096) return null;
        var bytes = stackalloc byte[(int)max];
        return CFStringGetCString(value, bytes, max, Utf8) != 0 ? Marshal.PtrToStringUTF8((IntPtr)bytes) : null;
    }

    private static IntPtr FromManaged(string value)
    {
        var result = CFStringCreateWithCString(IntPtr.Zero, value, Utf8);
        return result != IntPtr.Zero ? result : throw LocalVoiceRuntime.Error("voice.error.capture");
    }

    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr value);
    [DllImport(CoreFoundation)] private static extern nint CFStringGetLength(IntPtr value);
    [DllImport(CoreFoundation)] private static extern nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);
    [DllImport(CoreFoundation)] private static extern byte CFStringGetCString(IntPtr value, byte* buffer, nint size, uint encoding);
    [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);
    [DllImport(CoreAudio)] private static extern int AudioObjectGetPropertyDataSize(uint id, ref PropertyAddress address, uint qualifierSize, IntPtr qualifier, out uint size);
    [DllImport(CoreAudio)] private static extern int AudioObjectGetPropertyData(uint id, ref PropertyAddress address, uint qualifierSize, IntPtr qualifier, ref uint size, void* data);
    [DllImport(AudioToolbox)] private static extern int AudioQueueNewInput(ref StreamFormat format, delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, uint, IntPtr, void> callback, IntPtr user, IntPtr runLoop, IntPtr runLoopMode, uint flags, out IntPtr queue);
    [DllImport(AudioToolbox)] private static extern int AudioQueueSetProperty(IntPtr queue, uint property, void* data, uint size);
    [DllImport(AudioToolbox)] private static extern int AudioQueueAllocateBuffer(IntPtr queue, uint bytes, out IntPtr buffer);
    [DllImport(AudioToolbox)] private static extern int AudioQueueEnqueueBuffer(IntPtr queue, IntPtr buffer, uint packets, IntPtr descriptions);
    [DllImport(AudioToolbox)] private static extern int AudioQueueStart(IntPtr queue, IntPtr startTime);
    [DllImport(AudioToolbox)] private static extern int AudioQueueStop(IntPtr queue, byte immediate);
    [DllImport(AudioToolbox)] private static extern int AudioQueueDispose(IntPtr queue, byte immediate);
    [DllImport(ObjC)] private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendInteger(IntPtr receiver, IntPtr selector, IntPtr argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendVoid(IntPtr receiver, IntPtr selector, IntPtr argument, IntPtr block);
}
