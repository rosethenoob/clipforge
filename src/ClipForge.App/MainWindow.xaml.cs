using System;
using System.Windows;
using ClipForge.App.Services;
using ClipForge.App.ViewModels;
using ClipForge.App.Views;

namespace ClipForge.App;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Content = new ShellView();
    }

    /// <summary>Builds the navigation and the current page again, so they pick up the layout that was just loaded.</summary>
    public void RebuildShell()
    {
        SettingsView.KeepPlace();
        Content = new ShellView();
        WindowChrome.ApplyCaption(this, "Surface");
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowChrome.ApplyCaption(this, "Surface");
    }
}
