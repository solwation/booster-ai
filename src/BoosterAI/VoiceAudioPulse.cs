using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BoosterAI;

/// <summary>Local PulseAudio / PipeWire sources. Each connection and stream belongs to one polling thread.</summary>
internal static class VoiceAudioPulse
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SourcePrefix { public IntPtr Name; public uint Index; public IntPtr Description; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SampleSpec { public int Format; public uint Rate; public byte Channels; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BufferAttr { public uint MaxLength, TargetLength, Prebuffer, MinRequest, Fragment; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SourceCallback(IntPtr context, IntPtr info, int end, IntPtr user);

    internal static VoiceInputDevice? ParseSource(string? name, string? description) =>
        string.IsNullOrWhiteSpace(name) || name.EndsWith(".monitor", StringComparison.Ordinal)
            ? null : new("pulse:" + name, string.IsNullOrWhiteSpace(description) ? name : description);

    internal static IReadOnlyList<VoiceInputDevice> Devices()
    {
        var devices = new List<VoiceInputDevice>();
        try
        {
            using var connection = new Connection(CancellationToken.None);
            var done = false;
            SourceCallback callback = (_, info, end, _) =>
            {
                if (end != 0) { done = true; return; }
                if (info == IntPtr.Zero) return;
                var source = Marshal.PtrToStructure<SourcePrefix>(info);
                var device = ParseSource(Marshal.PtrToStringUTF8(source.Name), Marshal.PtrToStringUTF8(source.Description));
                if (device is not null) devices.Add(device);
            };
            var operation = pa_context_get_source_info_list(connection.Context, callback, IntPtr.Zero);
            if (operation == IntPtr.Zero) return devices;
            try { connection.Wait(() => done, CancellationToken.None); }
            finally { pa_operation_cancel(operation); pa_operation_unref(operation); GC.KeepAlive(callback); }
        }
        catch (DllNotFoundException) { }
        catch (InvalidOperationException) { }
        return devices;
    }
    internal static void Capture(string deviceId, VoiceAudioBuffer audio, Action started, CancellationToken cancellation)
    {
        VoiceAudioBuffer.Select(Devices(), deviceId);
        using var connection = new Connection(cancellation);
        var spec = new SampleSpec { Format = 3, Rate = VoiceAudioBuffer.SampleRate, Channels = 1 }; // S16LE
        var stream = pa_stream_new(connection.Context, "BoosterAI voice", ref spec, IntPtr.Zero);
        if (stream == IntPtr.Zero) throw LocalVoiceRuntime.Error("voice.error.capture");
        try
        {
            var attributes = new BufferAttr { MaxLength = 64000, TargetLength = uint.MaxValue,
                Prebuffer = uint.MaxValue, MinRequest = uint.MaxValue, Fragment = 3200 };
            cancellation.ThrowIfCancellationRequested();
            // DONT_MOVE prevents the server rerouting a disconnected source to a different microphone.
            Check(pa_stream_connect_record(stream, deviceId[6..], ref attributes, 0x0200));
            connection.Wait(() =>
            {
                var state = pa_stream_get_state(stream);
                if (state >= 3) throw LocalVoiceRuntime.Error("voice.error.capture");
                return state == 2;
            }, cancellation);
            started();
            var samples = new short[32000];
            while (!cancellation.IsCancellationRequested && !audio.Full)
            {
                connection.Poll();
                if (pa_stream_get_state(stream) != 2) throw LocalVoiceRuntime.Error("voice.error.capture");
                Check(pa_stream_peek(stream, out var data, out var bytes));
                var size = (ulong)bytes;
                if (size > 0)
                {
                    if (size > (ulong)samples.Length * 2 || size % 2 != 0) throw LocalVoiceRuntime.Error("voice.error.capture");
                    var count = (int)size / 2;
                    if (data == IntPtr.Zero) Array.Clear(samples, 0, count); // A stream hole represents silence.
                    else Marshal.Copy(data, samples, 0, count);
                    audio.Append(samples.AsSpan(0, count));
                    Check(pa_stream_drop(stream));
                }
                else cancellation.WaitHandle.WaitOne(10);
            }
        }
        finally { pa_stream_disconnect(stream); pa_stream_unref(stream); }
    }
    private sealed class Connection : IDisposable
    {
        private IntPtr loop;
        internal IntPtr Context { get; private set; }
        internal Connection(CancellationToken cancellation)
        {
            try
            {
                loop = pa_mainloop_new();
                if (loop == IntPtr.Zero) throw LocalVoiceRuntime.Error("voice.error.capture");
                Context = pa_context_new(pa_mainloop_get_api(loop), "BoosterAI");
                if (Context == IntPtr.Zero) throw LocalVoiceRuntime.Error("voice.error.capture");
                // Explicit Unix sockets only; never connect the recording to a remote Pulse server.
                var server = Environment.GetEnvironmentVariable("PULSE_SERVER");
                if (string.IsNullOrEmpty(server) || !(server.StartsWith("unix:", StringComparison.Ordinal) || server.StartsWith('/')))
                    server = "unix:" + Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? $"/run/user/{geteuid()}", "pulse", "native");
                Check(pa_context_connect(Context, server, 1, IntPtr.Zero)); // NOAUTOSPAWN
                Wait(() => pa_context_get_state(Context) == 4, cancellation);
            }
            catch { Dispose(); throw; }
        }
        internal void Wait(Func<bool> ready, CancellationToken cancellation)
        {
            var elapsed = Stopwatch.StartNew();
            while (!ready())
            {
                cancellation.ThrowIfCancellationRequested();
                if (elapsed.Elapsed > TimeSpan.FromSeconds(2)) throw LocalVoiceRuntime.Error("voice.error.capture");
                Poll();
                cancellation.WaitHandle.WaitOne(5);
            }
        }
        internal void Poll()
        {
            Check(pa_mainloop_iterate(loop, 0, out _));
            if (pa_context_get_state(Context) >= 5) throw LocalVoiceRuntime.Error("voice.error.capture");
        }
        public void Dispose()
        {
            if (Context != IntPtr.Zero) { pa_context_disconnect(Context); pa_context_unref(Context); Context = IntPtr.Zero; }
            if (loop != IntPtr.Zero) { pa_mainloop_free(loop); loop = IntPtr.Zero; }
        }
    }
    private static void Check(int result) { if (result < 0) throw LocalVoiceRuntime.Error("voice.error.capture"); }
    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libpulse.so.0")] private static extern IntPtr pa_mainloop_new();
    [DllImport("libpulse.so.0")] private static extern void pa_mainloop_free(IntPtr loop);
    [DllImport("libpulse.so.0")] private static extern IntPtr pa_mainloop_get_api(IntPtr loop);
    [DllImport("libpulse.so.0")] private static extern int pa_mainloop_iterate(IntPtr loop, int block, out int result);
    [DllImport("libpulse.so.0")] private static extern IntPtr pa_context_new(IntPtr api, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport("libpulse.so.0")] private static extern int pa_context_connect(IntPtr context, [MarshalAs(UnmanagedType.LPUTF8Str)] string server, int flags, IntPtr spawn);
    [DllImport("libpulse.so.0")] private static extern void pa_context_disconnect(IntPtr context);
    [DllImport("libpulse.so.0")] private static extern void pa_context_unref(IntPtr context);
    [DllImport("libpulse.so.0")] private static extern int pa_context_get_state(IntPtr context);
    [DllImport("libpulse.so.0")] private static extern IntPtr pa_context_get_source_info_list(IntPtr context, SourceCallback callback, IntPtr user);
    [DllImport("libpulse.so.0")] private static extern void pa_operation_cancel(IntPtr operation);
    [DllImport("libpulse.so.0")] private static extern void pa_operation_unref(IntPtr operation);
    [DllImport("libpulse.so.0")] private static extern IntPtr pa_stream_new(IntPtr context, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, ref SampleSpec spec, IntPtr channelMap);
    [DllImport("libpulse.so.0")] private static extern int pa_stream_connect_record(IntPtr stream, [MarshalAs(UnmanagedType.LPUTF8Str)] string device, ref BufferAttr attributes, int flags);
    [DllImport("libpulse.so.0")] private static extern int pa_stream_get_state(IntPtr stream);
    [DllImport("libpulse.so.0")] private static extern int pa_stream_peek(IntPtr stream, out IntPtr data, out UIntPtr bytes);
    [DllImport("libpulse.so.0")] private static extern int pa_stream_drop(IntPtr stream);
    [DllImport("libpulse.so.0")] private static extern int pa_stream_disconnect(IntPtr stream);
    [DllImport("libpulse.so.0")] private static extern void pa_stream_unref(IntPtr stream);
}
