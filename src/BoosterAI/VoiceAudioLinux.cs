using System.Runtime.InteropServices;

namespace BoosterAI;

/// <summary>ALSA named capture endpoints; no external recording program and no default-device fallback.</summary>
internal sealed class VoiceAudioLinux : VoiceAudioCapture
{
    internal static VoiceInputDevice? ParseHint(string? name, string? description, string? io)
    {
        // System aliases such as "default" or "pulse" can silently change microphones.
        // Only named hardware PCMs (using the card ID, never its volatile numeric index) qualify.
        if (io == "Output" || name is null || !name.StartsWith("plughw:CARD=", StringComparison.Ordinal)) return null;
        var card = name[12..].Split(',')[0];
        if (string.IsNullOrWhiteSpace(card) || int.TryParse(card, out _)) return null;
        var label = string.Join(" — ", (description ?? name).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return new("alsa:" + name, label);
    }
    internal static IReadOnlyList<VoiceInputDevice> Devices()
    {
        var pulse = VoiceAudioPulse.Devices();
        if (pulse.Count > 0) return pulse;
        var result = new List<VoiceInputDevice>();
        try
        {
            if (snd_device_name_hint(-1, "pcm", out var hints) < 0) return result;
            try
            {
                for (var i = 0; Marshal.ReadIntPtr(hints, i * IntPtr.Size) is var hint && hint != IntPtr.Zero; i++)
                {
                    var device = ParseHint(Hint(hint, "NAME"), Hint(hint, "DESC"), Hint(hint, "IOID"));
                    if (device is not null && result.All(d => d.Id != device.Id)) result.Add(device);
                }
            }
            finally { snd_device_name_free_hint(hints); }
        }
        catch (DllNotFoundException) { }
        return result;
    }
    private static string? Hint(IntPtr hint, string key)
    {
        var value = snd_device_name_get_hint(hint, key);
        try { return Marshal.PtrToStringUTF8(value); }
        finally { if (value != IntPtr.Zero) free(value); }
    }
    protected override void Capture(string deviceId, CancellationToken cancellation)
    {
        if (deviceId.StartsWith("pulse:", StringComparison.Ordinal))
        {
            VoiceAudioPulse.Capture(deviceId, Audio, Started, cancellation);
            return;
        }
        var selected = VoiceAudioBuffer.Select(Devices(), deviceId);
        Check(snd_pcm_open(out var pcm, selected.Id[5..], 1, 1)); // CAPTURE, NONBLOCK
        try
        {
            // S16_LE, RW_INTERLEAVED, mono 16 kHz. ALSA plug converts hardware rates as needed.
            Check(snd_pcm_set_params(pcm, 2, 3, 1, VoiceAudioBuffer.SampleRate, 1, 100000));
            cancellation.ThrowIfCancellationRequested();
            Started();
            var data = new short[1600];
            while (!cancellation.IsCancellationRequested && !Audio.Full)
            {
                var count = (long)snd_pcm_readi(pcm, data, (UIntPtr)data.Length);
                if (count > 0) Audio.Append(data.AsSpan(0, (int)count));
                else if (count == -32) Check(snd_pcm_prepare(pcm)); // Recover an overrun.
                else if (count is not (0 or -11)) Check((int)count); // EAGAIN
                else cancellation.WaitHandle.WaitOne(10);
            }
        }
        finally { snd_pcm_drop(pcm); snd_pcm_close(pcm); }
    }
    private static void Check(int result) { if (result < 0) throw LocalVoiceRuntime.Error("voice.error.capture"); }
    [DllImport("libasound.so.2")] private static extern int snd_device_name_hint(int card, [MarshalAs(UnmanagedType.LPUTF8Str)] string iface, out IntPtr hints);
    [DllImport("libasound.so.2")] private static extern int snd_device_name_free_hint(IntPtr hints);
    [DllImport("libasound.so.2")] private static extern IntPtr snd_device_name_get_hint(IntPtr hint, [MarshalAs(UnmanagedType.LPUTF8Str)] string id);
    [DllImport("libc")] private static extern void free(IntPtr ptr);
    [DllImport("libasound.so.2")] private static extern int snd_pcm_open(out IntPtr pcm, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int stream, int mode);
    [DllImport("libasound.so.2")] private static extern int snd_pcm_set_params(IntPtr pcm, int format, int access, uint channels, uint rate, int resample, uint latency);
    [DllImport("libasound.so.2")] private static extern IntPtr snd_pcm_readi(IntPtr pcm, [Out] short[] data, UIntPtr frames);
    [DllImport("libasound.so.2")] private static extern int snd_pcm_prepare(IntPtr pcm);
    [DllImport("libasound.so.2")] private static extern int snd_pcm_drop(IntPtr pcm);
    [DllImport("libasound.so.2")] private static extern int snd_pcm_close(IntPtr pcm);
}
