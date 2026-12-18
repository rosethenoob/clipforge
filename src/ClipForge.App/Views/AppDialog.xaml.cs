using System;
using System.Windows;
using ClipForge.App.Services;

namespace ClipForge.App.Views;

/// <summary>ClipForge's own message box. Open it through <see cref="Dialogs"/>.</summary>
/// <remarks>
/// Focus starts on the button that changes nothing, and Esc presses it, so a
/// stray Enter or Space never deletes anything.
/// </remarks>
public partial class AppDialog : Window
{
    /// <param name="confirmLabel">What the action does ("Delete profile"), or null for a message with only a close button.</param>
    /// <param name="otherLabel">A second action between the two, such as "Discard changes".</param>
    public AppDialog(string title, string text, string? confirmLabel, string cancelLabel, bool destructive, string? otherLabel = null)
    {
        InitializeComponent();
        Title = "ClipForge";
        TitleText.Text = title;
        BodyText.Text = text;
        CancelButton.Content = cancelLabel;
        if (otherLabel is not null)
        {
            OtherButton.Content = otherLabel;
            OtherButton.Visibility = Visibility.Visible;
        }
        if (confirmLabel is null)
        {
            ConfirmButton.Visibility = Visibility.Collapsed;
            CancelButton.IsDefault = true;
        }
        else
        {
            ConfirmButton.Content = confirmLabel;
            ConfirmButton.Style = (Style)FindResource(destructive ? "DangerFilledButton" : "PrimaryButton");
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowChrome.ApplyCaption(this, "Surface");
    }

    /// <summary>For the pop-up with three buttons. Stay unless a button says otherwise, so Esc and the X are safe.</summary>
    internal LeaveChoice Choice { get; private set; } = LeaveChoice.Stay;

    /// <summary>
    /// Shows a text box for an answer. Enter confirms here, since typing an answer and pressing Enter is the point,
    /// and this is never used for anything destructive.
    /// </summary>
    /// <param name="check">Returns why the text can't be used, or null to accept it.</param>
    internal void AskForInput(string initial, string label, Func<string, string?> check)
    {
        InputBox.Text = initial;
        InputBox.Visibility = Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(InputBox, label);
        _check = check;
        ConfirmButton.IsDefault = true;
        Loaded += (_, _) =>
        {
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }

    internal string Input => InputBox.Text.Trim();

    private Func<string, string?>? _check;

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (_check?.Invoke(Input) is { } problem)
        {
            InputError.Text = problem;
            InputError.Visibility = Visibility.Visible;
            InputBox.Focus();
            return;
        }
        Choice = LeaveChoice.Save;
        DialogResult = true;
    }

    private void OnOther(object sender, RoutedEventArgs e)
    {
        Choice = LeaveChoice.Discard;
        DialogResult = false;
    }
}
