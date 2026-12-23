using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>
/// Settings → Allmänt (#731): a side navigation over pages grouped by purpose, like Minne och kontext. Every page stays mounted
/// (only the chosen one is visible), so edits survive switching pages and tabs and are saved on close as before.
/// </summary>
public partial class SettingsWindow
{
    internal const int GeneralTabIndex = 1;

    // The General pages in side-navigation order; the last slot shows either Terminal or Issueflow.
    internal const int GeneralBehavior = 0;
    internal const int GeneralNotifications = 1;
    internal const int GeneralQuota = 2;
    internal const int GeneralUpdates = 3;
    internal const int GeneralCurrency = 4;
    internal const int GeneralExperimental = 5;
    internal const int GeneralTerminal = 6;

    /// <summary>The ids <c>--screenshot --tab general --section</c> accepts, in page order (English, then Swedish aliases).</summary>
    internal static readonly string[][] GeneralSectionIds =
    [
        ["behavior", "behaviour", "beteende"],
        ["notifications", "sound", "aviseringar"],
        ["quota", "agents", "kvot"],
        ["updates", "uppdateringar"],
        ["currency", "valuta"],
        ["experimental", "experimentellt"],
        ["terminal", "environment", "miljo", "issueflow"],
    ];

    /// <summary>The page index for a <c>--section</c> id, or null for an unknown one.</summary>
    internal static int? GeneralSectionFor(string? id)
    {
        for (var i = 0; i < GeneralSectionIds.Length; i++)
            if (GeneralSectionIds[i].Contains(id, StringComparer.OrdinalIgnoreCase)) return i;
        return null;
    }

    /// <summary>Terminal and environment choices exist on Linux (the terminal) and in the macOS preview (its notes); on Windows
    /// the runtime is WSL, under Minne och kontext → WSL och miljö.</summary>
    internal bool HasGeneralTerminalPage => _issueflow is null;

    private void ConfigureGeneral(IssueflowCredentials? issueflow)
    {
        var remove = issueflow is null ? GeneralTerminal + 1 : GeneralTerminal;
        GeneralSections.Items.RemoveAt(remove);
        GeneralPages.Children.RemoveAt(remove);
        if (issueflow is not null) ConfigureIssueflow(issueflow);
        GeneralSections.SelectionChanged += (_, _) => ShowGeneralPage();
        ShowGeneralPage();
    }

    public int SelectedGeneralSectionIndex
    {
        get => GeneralSections.SelectedIndex;
        set => GeneralSections.SelectedIndex = Math.Clamp(value, 0, GeneralSections.ItemCount - 1);
    }

    private void ShowGeneralPage()
    {
        var index = Math.Max(0, GeneralSections.SelectedIndex);
        for (var i = 0; i < GeneralPages.Children.Count; i++) GeneralPages.Children[i].IsVisible = i == index;
    }

    /// <summary>Opens General on one of its pages (deep links: the Accounts page's currency pointer, the terminal error action).</summary>
    internal void ShowGeneral(int section)
    {
        SelectedTabIndex = GeneralTabIndex;
        SelectedGeneralSectionIndex = section;
    }

    private void OnShowCurrency(object? sender, RoutedEventArgs e) => ShowGeneral(GeneralCurrency);
}
