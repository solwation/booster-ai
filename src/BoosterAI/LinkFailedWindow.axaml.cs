using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>Shown when a link cannot be opened (#750): the address as selectable text, to copy and open by hand.</summary>
public partial class LinkFailedWindow : ZoomableWindow
{
    // Required by the XAML previewer.
    public LinkFailedWindow() : this("") { }

    private LinkFailedWindow(string url)
    {
        InitializeComponent();
        UrlText.Text = url;
    }

    /// <summary>
    /// Opens <paramref name="url"/> in the browser for a button in <paramref name="source"/>'s window; when that fails, shows this
    /// window over it and returns it. Null when the link opened (and in headless screenshots, which never start a browser).
    /// </summary>
    internal static LinkFailedWindow? OpenLink(Control source, string url, Func<string, bool>? open = null)
    {
        // An injected opener starts no browser, so only the default one is skipped in screenshot mode.
        if ((open is null && Screenshot.Active) || (open ?? ExternalLink.Open)(url)) return null;
        var window = new LinkFailedWindow(url);
        if (TopLevel.GetTopLevel(source) is Window owner) _ = window.ShowDialog(owner);
        else window.Show();
        return window;
    }

    /// <summary>A local path from a terminal could not be opened (#792): shows it to copy.</summary>
    internal static LinkFailedWindow ShowPath(Control source, string path)
    {
        var window = new LinkFailedWindow(path) { Title = Loc.Get("linkFailed.path.title") };
        window.Explanation.Text = Loc.Get("linkFailed.path.text");
        if (TopLevel.GetTopLevel(source) is Window owner) _ = window.ShowDialog(owner);
        else window.Show();
        return window;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
