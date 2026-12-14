namespace BoosterAI;

internal static class VoiceAutoSubmitDelay
{
    internal const int DefaultSeconds = 5, MinimumSeconds = 1, MaximumSeconds = 60;
    internal static int Normalize(int seconds) => Math.Clamp(seconds, MinimumSeconds, MaximumSeconds);
}
