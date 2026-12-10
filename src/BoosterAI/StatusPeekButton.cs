using Avalonia.Controls;
using Avalonia.Input;

namespace BoosterAI;

/// <summary>
/// Consumes activation keys before the window's default launch action can handle them. <see cref="ActivatedByKeyboard"/> tells a
/// click from Enter/Space during the Click event: both open the column's dedicated resource or token detail page.
/// </summary>
public sealed class StatusPeekButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);
    private Key? _pressed;

    /// <summary>True only while the Click event raised by Enter or Space runs.</summary>
    internal bool ActivatedByKeyboard { get; private set; }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
        {
            e.Handled = true;
            _pressed ??= e.Key;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
        {
            var activate = _pressed == e.Key;
            _pressed = null;
            if (activate)
            {
                ActivatedByKeyboard = true;
                try { OnClick(); }
                finally { ActivatedByKeyboard = false; }
            }
            e.Handled = true;
            return;
        }
        base.OnKeyUp(e);
    }

    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e)
    {
        _pressed = null;
        base.OnLostFocus(e);
    }
}
