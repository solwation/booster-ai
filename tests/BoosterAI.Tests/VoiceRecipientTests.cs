using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

[Collection(ConfigFileCollection.Name)]
public sealed class VoiceRecipientTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-voice-recipients-").FullName;
    private readonly string _language = Loc.Language;
    public VoiceRecipientTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    public void Dispose() { Loc.Use(_language); TestFolder.Delete(_root); }

    [Fact]
    public Task MetadataDescribesRunningSubtabAndCannotRetargetAfterRestart() => UiSession.RunAsync(async () =>
    {
        using var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Llm = "claude", Color = "#3985FF", SubTabs = [new() { Name = "Review", Llm = "codex", Model = "gpt-test" }] }] });
        var row = vm.Tabs[1]; row.LaunchedAs = row.ToConfig(forLaunch: true); row.Session = new TabSession(_root, DateTime.UtcNow); row.Track = row.Session.NewTrack();
        var log = Path.Combine(row.Session.Directory, row.Track!.Id + ".log");
        var screen = Path.Combine(row.Session.Directory, row.Track.Id + ".screen");
        File.WriteAllText(log, "1 start pid=42 starttime=1\n2 cli-start\n3 mirror-ready protocol=1\n4 ready\n");
        File.WriteAllText(screen, new MirrorHeader("first", 0, 80, 24, false, null, 0).Format());
        row.SetState(TabState.Running, null); row.RefreshInputState(row.Session.ReadLog(row.Track.Id), DateTime.UtcNow);
        row.Llm = "claude"; row.Model = "next-model"; // a pending choice must not label the running recipient
        var recipient = vm.VoiceRecipientFor(row)!;
        Assert.True(recipient.IsValid()); Assert.Equal("codex", recipient.Agent); Assert.Equal("gpt-test", recipient.Model);
        Assert.Equal(vm.Tabs[0].Color, recipient.Color); Assert.Contains("Atlas › Review", recipient.DisplayName); Assert.Contains("gpt-test", recipient.DisplayName);
        await using var model = new VoicePromptViewModel(null, null, new("", "Ubuntu", false, true, "claude", "standard", ""), [recipient]); model.ShowSample(false);
        File.WriteAllText(screen, new MirrorHeader("replacement", 0, 80, 24, false, null, 0).Format());
        var restarted = vm.VoiceRecipientFor(row)!; model.UpdateRecipients([restarted]); model.Tick();
        Assert.Same(recipient, model.Recipient); Assert.False(model.CanSend); Assert.False(model.HasCountdown); Assert.False(recipient.IsValid()); Assert.True(restarted.IsValid());
        Assert.False(await recipient.Send("must not send", CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(row.Session.Directory, row.Track.Id + ".term")));
    });

    [Theory]
    [InlineData("sv", 650)][InlineData("en", 650)][InlineData("sv", 500)][InlineData("en", 500)]
    public void SelectedAndOpenRecipientsShowTheirColorIconAndAccessibleName(string language, int width) => UiSession.Run(() =>
    {
        Loc.Use(language);
        VoiceRecipient[] recipients = [
            new("1. Atlas", () => true, (_, _) => Task.FromResult(true), "claude", "claude-opus-5-5", "#37B36B"),
            new("2. Atlas › Review", () => true, (_, _) => Task.FromResult(true), "codex", "gpt-6-sol", "#37B36B"),
            new("3. Boreal", () => true, (_, _) => Task.FromResult(true), "agy", "gemini-4-neon", "#4E8DEB")];
        var model = new VoicePromptViewModel(null, null, new("", "Ubuntu", false, true, "claude", "standard", "", AutoSubmitSeconds: 12), recipients, recipients[1]);
        model.ShowSample(false); var window = new VoicePromptWindow(model) { Sample = true, Width = width }; window.Show(); Settle(window);
        try
        {
            var box = window.FindControl<ComboBox>("RecipientsBox")!;
            var icon = Assert.Single(box.GetVisualDescendants().OfType<AgentIcon>()); Assert.Equal("codex", icon.Cli); Assert.NotNull(icon.Source);
            var stripe = Assert.Single(box.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("voice-recipient-color"));
            Assert.Equal(recipients[1].ColorBrush.ToString(), stripe.Background!.ToString());
            Assert.Equal(recipients[1].DisplayName, AutomationProperties.GetHelpText(box));
            var send = window.FindControl<Button>("SendButton")!; var corner = send.TranslatePoint(new Point(send.Bounds.Width, send.Bounds.Height), window)!.Value;
            Assert.True(corner.X <= window.ClientSize.Width); Assert.True(corner.Y <= window.ClientSize.Height);
            Assert.Contains("12", window.FindControl<TextBlock>("SendLabel")!.Text); Save(window, $"voice-review-{language}-{width}.png");
            box.IsDropDownOpen = true; Settle(window);
            Assert.False(model.HasCountdown); Assert.Same(recipients[1], model.Recipient);
            var popup = box.GetVisualDescendants().OfType<Popup>().Single().Child!; popup.UpdateLayout();
            var icons = popup.GetVisualDescendants().OfType<AgentIcon>().ToList(); Assert.Equal(3, icons.Count);
            Assert.Equal(recipients.Select(r => r.Agent), icons.Select(i => i.Cli)); Assert.All(icons, i => Assert.NotNull(i.Source));
            foreach (var recipient in recipients)
                Assert.Contains(popup.GetVisualDescendants().OfType<Grid>(), g => AutomationProperties.GetName(g) == recipient.DisplayName);
            Save(window, $"voice-recipients-{language}-{width}.png", box, popup);
            box.IsDropDownOpen = false;
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ScreenshotVoiceWindowShowsTheSampleWithTheConfigsAgentTabsAsRecipients() => UiSession.Run(() =>
    {
        Loc.Use("en");
        using var vm = new MainViewModel(new AppConfig { Tabs = [
            new() { Name = "Atlas", Llm = "claude", Model = "claude-opus-5-5", SubTabs = [new() { Name = "Review", Llm = "codex" }] },
            new() { Name = "Shell", Llm = Catalog.ShellOnly }, new() { Name = "Boreal", Llm = "agy" }, new() { Name = "Cirrus", Llm = "claude" }] });
        foreach (var (section, listening) in new[] { ((string?)null, false), ("listening", true) })
        {
            var window = Assert.IsType<VoicePromptWindow>(Screenshot.Windows["voice"](new("voice.png", "voice", null, null, false, false, Section: section), vm, null!));
            window.Show(); Settle(window);
            try
            {
                var model = window.Model;
                Assert.True(window.Sample); Assert.Equal(listening, model.IsListening); Assert.Equal(!listening, model.HasCountdown);
                Assert.Equal(Loc.Get(listening ? "voice.sample.text" : "voice.sample.refined"), model.Text); Assert.Equal(Loc.Get("voice.sample.text"), model.Original); Assert.Equal(!listening, model.IsRefined);
                Assert.Equal(["1. Atlas", "2. Atlas › Review", "4. Boreal"], model.Recipients.Select(r => r.Name));
                Assert.Same(model.Recipients[0], model.Recipient); Assert.Equal("claude-opus-5-5", model.Recipient!.Model);
                Assert.Equal(vm.Tabs[0].Color, model.Recipients[1].Color);
            }
            finally { window.Close(); }
        }
    });

    private static void Settle(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(1); }
    private static void Save(Window window, string name, ComboBox? box = null, Control? popup = null)
    {
        if (Environment.GetEnvironmentVariable("BOOSTERAI_VOICE_FOLLOWUP_EVIDENCE") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory); AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        if (popup is null || box is null)
        {
            using var closed = window.CaptureRenderedFrame(); Assert.NotNull(closed); closed.Save(Path.Combine(directory, name)); return;
        }
        var size = popup.Bounds.Size;
        var scale = window.RenderScaling;
        using var list = new RenderTargetBitmap(PixelSize.FromSize(size, scale), new Vector(96 * scale, 96 * scale)); list.Render(popup);
        var at = box.TranslatePoint(new Point(0, box.Bounds.Height + 2), window)!.Value;
        // A popup has its own render root. Capture the underlying window only after closing the popup and
        // repainting it, so headless compositor damage from the other root cannot clip unrelated controls.
        // Opening the list already cancelled automatic sending; the clean base must retain the manual label.
        box.IsDropDownOpen = false;
        window.InvalidateVisual(); Settle(window);
        using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame);
        using var combined = new RenderTargetBitmap(frame.PixelSize, frame.Dpi);
        using (var context = combined.CreateDrawingContext()) { context.DrawImage(frame, new Rect(frame.Size)); context.DrawImage(list, new Rect(at, size)); }
        combined.Save(Path.Combine(directory, name));
    }
}
