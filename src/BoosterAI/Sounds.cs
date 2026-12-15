using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BoosterAI;

/// <summary>The sound effects (#240); each has a bundled WAV named <see cref="SoundCatalog.FileName"/>.</summary>
public enum SoundEffect { Finished, Error, QuotaLow, QuotaBack, Question }

/// <summary>Plays a sound effect without blocking; tests replace it so nothing is ever audible.</summary>
public interface ISoundPlayer
{
    void Play(SoundEffect effect);

    /// <summary>Plays at a volume of 0-100 percent (#564); players without volume support play at full volume.</summary>
    void Play(SoundEffect effect, int volume) => Play(effect);
}

public static class SoundCatalog
{
    /// <summary>At most one sound per effect within this time (#240).</summary>
    public static readonly TimeSpan Throttle = TimeSpan.FromSeconds(4);

    public static string FileName(SoundEffect e) => e switch
    {
        SoundEffect.Finished => "finished.wav",
        SoundEffect.Error => "error.wav",
        SoundEffect.QuotaLow => "quota-low.wav",
        SoundEffect.Question => "question.wav",
        _ => "quota-back.wav",
    };

    /// <summary>The effect for a name given to <c>--play-sound</c> (file name without .wav), or null.</summary>
    public static SoundEffect? Parse(string name) =>
        Enum.GetValues<SoundEffect>().Cast<SoundEffect?>().FirstOrDefault(e => FileName(e!.Value) == name + ".wav");

    public const int MaxVolume = 100;

    public static int ClampVolume(int volume) => Math.Clamp(volume, 0, MaxVolume);

    /// <summary>
    /// A copy of a 16-bit PCM WAV with every sample scaled linearly by <paramref name="volume"/> percent (#564); 100 returns the data
    /// unchanged and 0 is silence. Anything that is not 16-bit PCM is returned as it is.
    /// </summary>
    public static byte[] Scale(byte[] wav, int volume)
    {
        volume = ClampVolume(volume);
        if (volume == MaxVolume) return wav;
        var copy = (byte[])wav.Clone();
        var pos = 12;
        while (pos + 8 <= copy.Length)
        {
            var size = BitConverter.ToInt32(copy, pos + 4);
            if (copy[pos] == 'd' && copy[pos + 1] == 'a' && copy[pos + 2] == 't' && copy[pos + 3] == 'a')
            {
                var end = (int)Math.Min((long)copy.Length, (long)pos + 8 + Math.Max(size, 0));
                for (var i = pos + 8; i + 1 < end; i += 2)
                {
                    var scaled = (short)Math.Round(BitConverter.ToInt16(copy, i) * volume / (double)MaxVolume);
                    copy[i] = (byte)scaled;
                    copy[i + 1] = (byte)(scaled >> 8);
                }
                break;
            }
            pos += 8 + size + (size & 1);
        }
        return copy;
    }

    internal static byte[] Bytes(SoundEffect e)
    {
        var asm = typeof(SoundCatalog).Assembly;
        using var s = asm.GetManifestResourceStream("Sounds." + FileName(e))!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}

/// <summary>Silent: the default, so tests and screenshots never make a sound.</summary>
public sealed class NoSoundPlayer : ISoundPlayer
{
    public void Play(SoundEffect effect) { }
}

/// <summary>
/// The real player, no extra dependencies: winmm <c>PlaySound</c> from memory on Windows; <c>paplay</c> or <c>aplay</c> on Linux when
/// on PATH (one short child process that is waited for); otherwise silent.
/// </summary>
public sealed class SystemSoundPlayer : ISoundPlayer
{
    private const uint SndAsync = 0x1, SndNoDefault = 0x2, SndMemory = 0x4;

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW")]
    private static extern bool PlaySound(IntPtr sound, IntPtr module, uint flags);

    private readonly Dictionary<(SoundEffect, int), IntPtr> _memory = [];
    private readonly Dictionary<(SoundEffect, int), string> _files = [];

    public void Play(SoundEffect effect) => Play(effect, SoundCatalog.MaxVolume);

    public void Play(SoundEffect effect, int volume)
    {
        volume = SoundCatalog.ClampVolume(volume);
        if (volume == 0) return;
        try
        {
            if (OperatingSystem.IsWindows()) PlayWindows(effect, volume);
            else PlayLinux(effect, volume);
        }
        catch (Exception)
        {
            // A sound is a courtesy; never disturb the app.
        }
    }

    private void PlayWindows(SoundEffect effect, int volume)
    {
        IntPtr p;
        lock (_memory)
        {
            if (!_memory.TryGetValue((effect, volume), out p))
            {
                // SND_MEMORY with SND_ASYNC needs the buffer to stay valid while playing: keep it for the process lifetime.
                var bytes = SoundCatalog.Scale(SoundCatalog.Bytes(effect), volume);
                p = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, p, bytes.Length);
                _memory[(effect, volume)] = p;
            }
        }
        PlaySound(p, IntPtr.Zero, SndMemory | SndAsync | SndNoDefault);
    }

    private void PlayLinux(SoundEffect effect, int volume)
    {
        var tool = new[] { "paplay", "aplay" }.FirstOrDefault(Launcher.OnPath);
        if (tool is null) return;
        string file;
        lock (_files)
        {
            // paplay scales with --volume; aplay has no such option, so its file holds the scaled data.
            var scaled = tool == "aplay" ? volume : SoundCatalog.MaxVolume;
            if (!_files.TryGetValue((effect, scaled), out file!) || !File.Exists(file))
            {
                file = Path.Combine(Path.GetTempPath(), $"boosterai-{Environment.UserName}-{scaled}-{SoundCatalog.FileName(effect)}");
                File.WriteAllBytes(file, SoundCatalog.Scale(SoundCatalog.Bytes(effect), scaled));
                _files[(effect, scaled)] = file;
            }
        }
        var psi = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        if (tool == "aplay") psi.ArgumentList.Add("-q");
        else psi.ArgumentList.Add("--volume=" + (volume * 65536 / SoundCatalog.MaxVolume));
        psi.ArgumentList.Add(file);
        var proc = Process.Start(psi);
        if (proc is null) return;
        // Reap the short process so none is left behind.
        _ = Task.Run(() =>
        {
            try { if (!proc.WaitForExit(10_000)) proc.Kill(entireProcessTree: true); }
            catch (Exception) { /* gone already */ }
            finally { proc.Dispose(); }
        });
    }

    /// <summary>For <c>--play-sound</c>: plays and waits long enough for the asynchronous Windows playback to finish.</summary>
    public void PlayAndWait(SoundEffect effect, int volume = SoundCatalog.MaxVolume)
    {
        Play(effect, volume);
        Thread.Sleep(1500);
    }
}
