using System.Windows.Controls;
using System.Windows.Input;

namespace ClipForge.App.Views;

/// <summary>Plain bindings, plus the player's keys while the page has focus.</summary>
public partial class SessionsView : UserControl
{
    public SessionsView() => InitializeComponent();

    private void OnTimelineEntryClicked(Core.Library.TimelineEntry entry) =>
        (DataContext as ViewModels.SessionsViewModel)?.OpenTimelineEntryCommand.Execute(entry);

    /// <summary>
    /// Space, M and F reach the player from anywhere on the page. Arrow keys
    /// are left to the session list, and text boxes keep every key.
    /// </summary>
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || Keyboard.FocusedElement is TextBox || e.Key is not (Key.Space or Key.M or Key.F))
            return;
        e.Handled = Player.HandleKey(e.Key);
    }
}
