using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using ClipForge.App.Services;
using ClipForge.App.ViewModels;

namespace ClipForge.App.Views;

/// <summary>Adds and removes tags on the selected clips. It only collects the choices; LibraryViewModel saves them.</summary>
public partial class TagsDialog : Window
{
    public TagsDialog(IReadOnlyList<TagChoice> choices, int clipCount)
    {
        InitializeComponent();
        Choices = choices;
        TitleText.Text = clipCount == 1 ? "Tags" : $"Tags for {clipCount} items";
        TagList.ItemsSource = choices;
        MixedNote.Visibility = choices.Any(c => c.IsMixed) ? Visibility.Visible : Visibility.Collapsed;
    }

    public IReadOnlyList<TagChoice> Choices { get; }

    /// <summary>As typed, comma separated.</summary>
    public string NewTags => NewTagsBox.Text;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowChrome.ApplyCaption(this, "Surface");
    }

    private void OnSave(object sender, RoutedEventArgs e) => DialogResult = true;
}
