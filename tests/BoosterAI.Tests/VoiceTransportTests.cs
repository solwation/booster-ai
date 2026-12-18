using System.Text;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

[Collection(ConfigFileCollection.Name)]
public sealed class VoiceTransportTests
{
    private sealed class Fixture : IDisposable
    {
        internal readonly string Root = Directory.CreateTempSubdirectory("booster-voice-transport-").FullName;
        internal readonly MainViewModel Vm;
        internal TabViewModel Row => Vm.Tabs[0];
        internal string Log => Path.Combine(Row.Session!.Directory, Row.Track!.Id + ".log");
        internal string Screen => Path.Combine(Row.Session!.Directory, Row.Track!.Id + ".screen");
        internal string Input => Path.Combine(Row.Session!.Directory, Row.Track!.Id + ".term");
        internal Fixture()
        {
            ConfigStore.UseFile(Path.Combine(Root, "config.json"));
            Vm = new(new AppConfig { Tabs = [new() { Name = "Atlas", Llm = "claude" }] });
            Row.LaunchedAs = new() { Llm = "claude" }; Row.Session = new TabSession(Root, DateTime.UtcNow); Row.Track = Row.Session.NewTrack();
            File.WriteAllText(Log, "1 start pid=42 starttime=1\n2 cli-start\n3 mirror-ready protocol=1\n4 ready\n");
            WriteScreen("first"); Row.SetState(TabState.Running, null); Row.RefreshInputState(Row.Session.ReadLog(Row.Track!.Id), DateTime.UtcNow);
        }
        internal void WriteScreen(string stream) => File.WriteAllText(Screen, new MirrorHeader(stream, 0, 80, 24, false, null, 0).Format() + "\u001b[?2004hReady");
        internal string TakeKeys()
        {
            var lines = ControlFileTaker.Take(Input); if (lines is null) return "";
            return string.Concat(lines.Where(l => l.StartsWith("keys ")).Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l[5..]))));
        }
        public void Dispose() { Vm.Dispose(); TestFolder.Delete(Root); }
    }
    [Fact]
    public Task TransportUsesBracketedPasteThenSeparateEnterWithoutClearingDraft() => UiSession.RunAsync(async () =>
    {
        using var f = new Fixture(); var recipient = f.Vm.VoiceRecipientFor(f.Row); Assert.NotNull(recipient); Assert.True(recipient.IsValid());
        var send = recipient.Send("line one\nline two", CancellationToken.None); var keys = new List<string>();
        for (var n = 0; n < 300 && !send.IsCompleted; n++) { var read = f.TakeKeys(); if (read.Length > 0) keys.Add(read); await Task.Delay(10); }
        var last = f.TakeKeys(); if (last.Length > 0) keys.Add(last);
        Assert.True(await send.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal([TerminalKeys.PasteStart + "line one\rline two" + TerminalKeys.PasteEnd, "\r"], keys);
        Assert.DoesNotContain("\u0015", string.Concat(keys), StringComparison.Ordinal);
    });
    [Fact]
    public Task TransportPreservesSwedishCharactersThroughBase64ControlFile() => UiSession.RunAsync(async () =>
    {
        const string text = "Å, Ä och Ö\nå, ä och ö";
        using var f = new Fixture(); var recipient = f.Vm.VoiceRecipientFor(f.Row)!;
        var send = recipient.Send(text, CancellationToken.None); var keys = new List<string>();
        for (var n = 0; n < 300 && !send.IsCompleted; n++) { var read = f.TakeKeys(); if (read.Length > 0) keys.Add(read); await Task.Delay(10); }
        var last = f.TakeKeys(); if (last.Length > 0) keys.Add(last);
        Assert.True(await send.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal([TerminalKeys.PasteStart + "Å, Ä och Ö\rå, ä och ö" + TerminalKeys.PasteEnd, "\r"], keys);
    });
    [Fact]
    public Task RestartAfterPasteCannotReceiveEnter() => UiSession.RunAsync(async () =>
    {
        using var f = new Fixture(); var recipient = f.Vm.VoiceRecipientFor(f.Row)!;
        var send = recipient.Send("a prompt", CancellationToken.None); var pasted = "";
        for (var n = 0; n < 100 && pasted.Length == 0; n++) { pasted = f.TakeKeys(); if (pasted.Length == 0) await Task.Delay(10); }
        Assert.Contains("a prompt", pasted); f.WriteScreen("replacement"); File.AppendAllText(f.Log, "5 cli-start\n6 mirror-ready protocol=1\n");
        Assert.False(await send.WaitAsync(TimeSpan.FromSeconds(5))); Assert.False(recipient.IsValid()); Assert.Equal("", f.TakeKeys());
    });
    [Fact]
    public Task FrozenRecipientRejectsNewStreamEvenBeforeLogReflectsRestart() => UiSession.RunAsync(async () =>
    {
        using var f = new Fixture(); var recipient = f.Vm.VoiceRecipientFor(f.Row)!;
        f.WriteScreen("replacement"); Assert.False(recipient.IsValid()); Assert.False(await recipient.Send("must not send", CancellationToken.None)); Assert.False(File.Exists(f.Input));
    });
}
