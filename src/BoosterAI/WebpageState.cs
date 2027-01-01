namespace BoosterAI;

/// <summary>One explicitly submitted address across all panes. Redirects never replace it.</summary>
internal sealed class WebpageState(Func<string> read, Action<string> save)
{
    internal string Url => WebpageView.NormalizeUrl(read()) ?? "";
    internal event Action? Changed;

    internal void Open(string normalizedUrl)
    {
        if (WebpageView.NormalizeUrl(normalizedUrl) is not { } address) return;
        if (Url != address) save(address);
        Changed?.Invoke();
    }
}

public sealed partial class MainViewModel
{
    private WebpageState? _webpage;
    internal WebpageState Webpage => _webpage ??= new(() => _cfg.WebpageUrl, address =>
    {
        _cfg.WebpageUrl = address;
        Save();
    });
}
