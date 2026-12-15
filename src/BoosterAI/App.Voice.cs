using Avalonia.Controls;

namespace BoosterAI;

public partial class App
{
    /// <summary>Keep the dispatcher alive until the owned preparation and model processes have been cancelled and reaped.</summary>
    internal static void AttachVoicePreparationShutdown(Window main, MainViewModel vm)
    {
        var waiting = false;
        main.Closing += async (_, e) =>
        {
            // MainWindow's earlier handler owns hide-to-tray, exit confirmation and update deferrals.
            if (e.Cancel) return;
            if (waiting) { e.Cancel = true; return; }
            var cleanup = vm.StopVoicePreparationAsync();
            if (cleanup.IsCompletedSuccessfully) return;
            e.Cancel = true;
            waiting = true;
            try { await cleanup; }
            finally { waiting = false; main.Close(); }
        };
    }
}
