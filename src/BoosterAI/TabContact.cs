using Avalonia.Controls;

namespace BoosterAI;

public sealed partial class TabViewModel
{
    // Per row, never saved. A new tab or a restored session gets a new address even with the same name and track.
    internal string MessageAddress { get; } = "@" + Guid.NewGuid().ToString("N");
    internal string ContactName => Parent == null ? Name.Trim() : $"{Parent.Name.Trim()} / {Name.Trim()}";
}

public sealed partial class MainViewModel
{
    private readonly HashSet<(string From, string To)> _contactGrants = [];
    private bool _askingContact;
    internal Func<ChoiceQuestion, TimeSpan, Task<bool>>? ConfirmContact { get; set; }

    internal static ChoiceQuestion ContactQuestion(string from, string to) =>
        new(Loc.Get("contact.title"), Loc.Format("contact.heading", from, to), Loc.Format("contact.body", from, to),
            Loc.Get("contact.allow"), Loc.Get("contact.deny"));

    private bool HasConsent(TabViewModel a, TabViewModel b) =>
        _contactGrants.Contains((a.MessageAddress, b.MessageAddress)) || _contactGrants.Contains((b.MessageAddress, a.MessageAddress));

    private bool ContactAvailable(TabViewModel a, TabViewModel b) =>
        _cfg is { TabStatusChannel: true, TabMessages: true } && a != b && Tabs.Contains(a) && Tabs.Contains(b)
        && CanReceive(a) && CanReceive(b);

    internal bool CanExchangeMessages(TabViewModel sender, TabViewModel receiver) =>
        ContactAvailable(sender, receiver) && ((sender.Parent ?? sender) == (receiver.Parent ?? receiver) || HasConsent(sender, receiver));

    private string ContactLabel(TabViewModel tab) =>
        Tabs.Any(t => t != tab && t.IsRunning && t.ContactName.Equals(tab.ContactName, StringComparison.OrdinalIgnoreCase))
            ? $"{tab.ContactName} ({tab.MessageAddress[..9]})" : tab.ContactName;

    private async Task RequestContact(TabViewModel sender, TabMessage request, string answer)
    {
        var receiver = Tabs.FirstOrDefault(t => t.MessageAddress == request.To);
        const string unavailable = "error: Contact unavailable. Check the running tabs and messaging settings.";
        string result;
        if (receiver == null || !ContactAvailable(sender, receiver)) result = unavailable;
        else if (CanExchangeMessages(sender, receiver)) result = "ok: Contact already allowed.";
        else if (_askingContact) result = "error: A contact request is already open. Try again later.";
        else if (ConfirmContact is not { } ask) result = unavailable;
        else
        {
            _askingContact = true;
            var (from, to) = (ContactLabel(sender), ContactLabel(receiver));
            try
            {
                var remaining = Math.Clamp(request.ExpiresAt - Clock().ToUnixTimeMilliseconds(), 1, 900000);
                if (!await ask(ContactQuestion(from, to), TimeSpan.FromMilliseconds(remaining)))
                    result = "error: Contact denied or request closed.";
                else if (Clock().ToUnixTimeMilliseconds() >= request.ExpiresAt || !ContactAvailable(sender, receiver)
                    || from != ContactLabel(sender) || to != ContactLabel(receiver))
                    result = unavailable;
                else
                {
                    _contactGrants.Add((sender.MessageAddress, receiver.MessageAddress));
                    result = "ok: Contact allowed for these two tabs until BoosterAI restarts.";
                    UpdateTabPeers();
                }
            }
            catch (InvalidOperationException) { result = unavailable; } // The owner window has closed.
            finally { _askingContact = false; }
        }
        WriteMessageAnswer(request, answer, result);
    }
}

public partial class MainWindow
{
    private async Task<bool> ConfirmContact(ChoiceQuestion question, TimeSpan remaining)
    {
        var owner = DialogOwner;
        if (!owner.IsVisible || owner.WindowState == WindowState.Minimized) App.Restore(this);
        var dialog = new ConfirmChoiceWindow(question);
        using var timeout = new CancellationTokenSource();
        var answer = dialog.ShowDialog<ChoiceAnswer>(owner);
        if (await Task.WhenAny(answer, Task.Delay(remaining, timeout.Token)) != answer) dialog.Close();
        timeout.Cancel();
        return await answer == ChoiceAnswer.Confirm;
    }
}
