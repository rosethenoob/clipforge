using System.Windows;
using System.Windows.Controls;
using ClipForge.App.ViewModels;

namespace ClipForge.App.Views;

public partial class ProfilesView : UserControl
{
    public ProfilesView()
    {
        InitializeComponent();
        // Device and window lists come from the engine; fetch them each time
        // the page is shown so a newly plugged-in mic is there.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true && DataContext is ProfilesViewModel vm)
                _ = vm.ActivateAsync();
        };
    }

    /// <summary>Lists running programs in a menu under the button; picking one adds it to the profile.</summary>
    private void OnRunningAppsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ProfilesViewModel vm)
            return;
        vm.RefreshRunningAppsCommand.Execute(null);
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var app in vm.RunningApps)
            menu.Items.Add(new MenuItem { Header = app.Label, Command = vm.AddRunningAppCommand, CommandParameter = app.Value });
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = "Nothing else is running with a window", IsEnabled = false });
        menu.IsOpen = true;
    }
}
