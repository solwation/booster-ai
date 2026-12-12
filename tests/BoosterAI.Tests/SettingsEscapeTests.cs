using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

/// <summary>Escape closes Settings through the normal close guard (#488).</summary>
[Collection(ConfigFileCollection.Name)]
public class SettingsEscapeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("booster-esc-").FullName;
    private readonly string _language = Loc.Language;

    public SettingsEscapeTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        WslConfigFile.UseCustomPath(Path.Combine(_root, ".wslconfig"));
    }

    public void Dispose()
    {
        Loc.Use(_language);
        WslConfigFile.UseCustomPath(null);
        TestFolder.Delete(_root);
    }

    private static MainViewModel Vm()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [], AutoCompactMode = AutoCompactPolicy.Manual });
        vm.ShowSampleAgents();
        return vm;
    }

    private static SettingsWindow Open(MainViewModel vm)
    {
        var w = new SettingsWindow(vm) { Width = 920, Height = 700 };
        w.Show();
        Dispatcher.UIThread.RunJobs();
        return w;
    }

    private static void Escape(SettingsWindow w)
    {
        w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void EscapeClosesSettingsWithoutUnsavedChanges() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var w = Open(Vm());
        Assert.False(w.FocusManager!.GetFocusedElement() is TextBox, "Settings must not open with a text box focused");
        Escape(w);
        Assert.False(w.IsVisible);
    });

    [Fact]
    public void EscapeWithUnsavedChangesAsksAndKeepsTheWindowOpen() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = Vm();
        var editor = vm.Setup.Agents.Single(a => a.Cli == "claude").Compact!;
        editor.Mode = editor.Modes.Single(m => m.Id == "custom");
        editor.Context = "200000"; editor.Custom = "150000";
        var w = Open(vm);
        try
        {
            w.Focus();
            Escape(w);
            Assert.True(w.IsVisible);
            Assert.True(w.AskingUnsaved);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void EscapeInATextBoxOnlyLeavesTheFieldAndASecondOneCloses() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var w = Open(Vm());
        var box = w.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible && t.Focusable);
        box.Focus();
        Dispatcher.UIThread.RunJobs();
        var text = box.Text;
        Assert.Same(box, w.FocusManager!.GetFocusedElement());
        Escape(w);
        Assert.True(w.IsVisible);
        Assert.Equal(text, box.Text);
        Assert.NotSame(box, w.FocusManager!.GetFocusedElement());
        Escape(w);
        Assert.False(w.IsVisible);
    });

    [Fact]
    public void AKeyAlreadyHandledByAPopupDoesNotClose() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var w = Open(Vm());
        try
        {
            Assert.False(w.HandleEscape(new KeyEventArgs { Key = Key.Escape, Handled = true }));
            Assert.True(w.IsVisible);
        }
        finally { w.Close(); }
    });
}
