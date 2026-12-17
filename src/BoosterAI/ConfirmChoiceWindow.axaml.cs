using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>
/// A question window (#279): the model switch, its unknown-activity check and turning on the automatic switch, with Cancel as the
/// default; and the context handover question (#375), with a third button and the action as the default. Returns a <see cref="ChoiceAnswer"/>.
/// </summary>
public partial class ConfirmChoiceWindow : ZoomableWindow
{
    // Required by the XAML previewer.
    public ConfirmChoiceWindow() : this(new ChoiceQuestion("", "", "", "", "")) { }

    public ConfirmChoiceWindow(ChoiceQuestion question)
    {
        DataContext = question;
        InitializeComponent();
        if (question.HasDanger) Width = 580;
        Opened += (_, _) => (question.ConfirmIsDefault ? ConfirmChoice : CancelChoice).Focus();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(ChoiceAnswer.Cancel);
    private void OnAlternative(object? sender, RoutedEventArgs e) => Close(ChoiceAnswer.Alternative);
    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(ChoiceAnswer.Confirm);
    private void OnDanger(object? sender, RoutedEventArgs e) => Close(ChoiceAnswer.Danger);
}
