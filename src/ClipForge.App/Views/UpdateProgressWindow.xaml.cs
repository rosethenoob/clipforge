using System;
using System.Windows;
using ClipForge.App.Services;

namespace ClipForge.App.Views;

/// <summary>Shown for the few seconds in which the files are replaced. See <see cref="UpdateInstaller"/>.</summary>
public partial class UpdateProgressWindow : Window
{
    public UpdateProgressWindow() => InitializeComponent();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowChrome.ApplyCaption(this, "Background");
    }
}
