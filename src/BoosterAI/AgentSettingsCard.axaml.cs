using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

public partial class AgentSettingsCard : UserControl
{
    public AgentSettingsCard() => InitializeComponent();

    /// <summary>A mode was picked, or (true) the current one is to be written again; the window asks and applies.</summary>
    internal event Action<AgentInfo, bool>? ModeRequested;
    /// <summary>Settings at this agent's section: 0 overview, 2 context, 3 accounts.</summary>
    internal event Action<AgentInfo, int>? SettingsRequested;

    private AgentInfo? Agent => (DataContext as AccountStatisticsViewModel)?.Settings;

    private void OnMode(object? sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && Agent is { } agent && agent.SelectedMode.Mode != agent.CurrentMode) ModeRequested?.Invoke(agent, false);
    }

    private void OnRepair(object? sender, RoutedEventArgs e)
    {
        if (Agent is { } agent) ModeRequested?.Invoke(agent, true);
    }

    private void OnOpenSettings(object? sender, RoutedEventArgs e)
    {
        if (Agent is { } agent && sender is Button { Tag: string section }) SettingsRequested?.Invoke(agent, int.Parse(section, System.Globalization.CultureInfo.InvariantCulture));
    }
}
