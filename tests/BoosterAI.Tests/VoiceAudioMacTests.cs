using System.Runtime.InteropServices;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>Runs only on macOS, where CoreAudio and AVFoundation exist; the macOS test run covers it.</summary>
/// <summary>Records from a real microphone: only on a Mac with an input device whose user already allowed microphone access.</summary>
public sealed class MacMicrophoneFactAttribute : FactAttribute
{
    public MacMicrophoneFactAttribute() => Skip = !OperatingSystem.IsMacOS()
        ? "macOS only: it records through CoreAudio."
        : VoiceAudioMac.Devices().Count == 0 || VoiceAudioMac.Authorization() != MicrophoneAccess.Granted
            ? "Needs a microphone and granted microphone access (System Settings → Privacy & Security → Microphone); CI runners have neither, and a test must never show the permission prompt."
            : null;
}

/// <summary>macOS voice capture (#636): the PCM format, device and permission decisions run everywhere; native calls on macOS.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class VoiceAudioMacTests : IDisposable
{
    private readonly string _language = Loc.Language;

    public void Dispose() => Loc.Use(_language);

    [Fact]
    public void RecordsTheSameMono16KhzSigned16BitPcmAsLinux()
    {
        var format = VoiceAudioMac.Format();
        Assert.Equal(40, Marshal.SizeOf<VoiceAudioMac.StreamFormat>()); // AudioStreamBasicDescription
        Assert.Equal(VoiceAudioBuffer.SampleRate, format.SampleRate);
        Assert.Equal(0x6C70636Du, format.FormatId); // 'lpcm'
        Assert.Equal(4u | 8u, format.FormatFlags); // signed integer, packed, native (little) endian
        Assert.Equal(1u, format.ChannelsPerFrame);
        Assert.Equal(16u, format.BitsPerChannel);
        Assert.Equal(2u, format.BytesPerFrame);
        Assert.Equal(2u, format.BytesPerPacket);
        Assert.Equal(1u, format.FramesPerPacket);
    }

    [Fact]
    public void FourCharacterCodesAreBigEndian()
    {
        Assert.Equal(0x64657623u, VoiceAudioMac.FourCC("dev#"));
        Assert.Equal(0x75696420u, VoiceAudioMac.FourCC("uid "));
        Assert.Equal(0x61716364u, VoiceAudioMac.FourCC("aqcd"));
    }

    [Fact]
    public void OnlyInputDevicesWithAUidAreListed()
    {
        Assert.Null(VoiceAudioMac.ParseDevice("BuiltInSpeakerDevice", "MacBook Pro Speakers", inputStreamBytes: 0));
        Assert.Null(VoiceAudioMac.ParseDevice("", "Nameless", 8));
        Assert.Null(VoiceAudioMac.ParseDevice(null, "Nameless", 8));
        var device = VoiceAudioMac.ParseDevice("BuiltInMicrophoneDevice", " MacBook Pro Microphone ", 8);
        Assert.Equal("coreaudio:BuiltInMicrophoneDevice", device!.Id);
        Assert.Equal("MacBook Pro Microphone", device.Name);
        Assert.Equal("AppleUSBAudioEngine:1", VoiceAudioMac.ParseDevice("AppleUSBAudioEngine:1", null, 8)!.Name);
    }

    [Theory]
    [InlineData(0, (int)MicrophoneAccess.NotDetermined)]
    [InlineData(1, (int)MicrophoneAccess.Restricted)]
    [InlineData(2, (int)MicrophoneAccess.Denied)]
    [InlineData(3, (int)MicrophoneAccess.Granted)]
    [InlineData(99, (int)MicrophoneAccess.Denied)]
    public void MapsTheAuthorizationStatus(long status, int expected) =>
        Assert.Equal((MicrophoneAccess)expected, VoiceAudioMac.ParseAuthorization(status));

    [Fact]
    public void OnlyAnUndecidedPermissionIsAskedFor()
    {
        Assert.True(VoiceAudioMac.MustAsk(MicrophoneAccess.NotDetermined));
        Assert.False(VoiceAudioMac.MustAsk(MicrophoneAccess.Granted));
    }

    [Theory]
    [InlineData("sv", "Systeminställningar → Integritet och säkerhet → Mikrofon")]
    [InlineData("en", "System Settings → Privacy & Security → Microphone")]
    public void ARefusedPermissionNamesTheSettingsPage(string language, string path)
    {
        Loc.Use(language);
        foreach (var access in new[] { MicrophoneAccess.Denied, MicrophoneAccess.Restricted })
            Assert.Contains(path, Assert.Throws<InvalidOperationException>(() => VoiceAudioMac.MustAsk(access)).Message);
    }

    [MacFact]
    public void ListsCoreAudioInputsAndReadsThePermissionWithoutAsking()
    {
        // Proves the P/Invoke signatures on a real Mac; a runner without a microphone lists none.
        var devices = VoiceAudioMac.Devices();
        Assert.All(devices, d => Assert.StartsWith(VoiceAudioMac.Prefix, d.Id));
        Assert.Equal(devices.Count, devices.Select(d => d.Id).Distinct().Count());
        Assert.True(Enum.IsDefined(VoiceAudioMac.Authorization()));
        Assert.True(PlatformSupport.Voice == (RuntimeInformation.OSArchitecture == Architecture.Arm64));
    }

    [MacFact]
    public async Task AMissingDeviceIsReportedWithoutOpeningTheMicrophone()
    {
        Loc.Use("en");
        await using var capture = new VoiceAudioMac();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => capture.StartAsync(VoiceAudioMac.Prefix + "no-such-device", CancellationToken.None));
        Assert.Equal(Loc.Get("voice.error.deviceMissing"), error.Message);
    }

    [MacMicrophoneFact]
    public async Task RecordsNormalizedSamplesFromTheFirstMicrophone()
    {
        await using var capture = new VoiceAudioMac();
        await capture.StartAsync(VoiceAudioMac.Devices()[0].Id, CancellationToken.None);
        await Task.Delay(500);
        var samples = await capture.StopAsync(CancellationToken.None);
        Assert.NotEmpty(samples);
        Assert.All(samples, s => Assert.InRange(s, -1f, 1f));
    }
}
