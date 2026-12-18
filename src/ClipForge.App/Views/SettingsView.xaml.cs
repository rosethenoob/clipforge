using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ClipForge.App.Services;
using ClipForge.App.Themes;
using ClipForge.App.ViewModels;

namespace ClipForge.App.Views;

public partial class SettingsView : UserControl
{
    /// <summary>Space kept above a card after jumping to it.</summary>
    private const double JumpMargin = 24;

    private readonly List<(RadioButton Button, FrameworkElement Card)> _sections = [];
    // Set while the scroll position picks the current section, so that doesn't scroll back.
    private bool _following;
    private bool _jumping;

    private static double s_offset;
    private static double? s_restoreOffset;

    /// <summary>Call before the page is built again for another theme or layout, so it doesn't jump back to the top.</summary>
    public static void KeepPlace() => s_restoreOffset = s_offset;

    public SettingsView()
    {
        InitializeComponent();
        BuildSections();
        HookOverlayPreview();
        Loaded += (_, _) =>
        {
            if (s_restoreOffset is { } offset)
            {
                Scroller.UpdateLayout();
                Scroller.ScrollToVerticalOffset(offset);
            }
            s_restoreOffset = null;
            if (DataContext is SettingsViewModel { OpenAt: { } section } settings)
            {
                settings.OpenAt = null;
                Scroller.UpdateLayout();
                if (_sections.Find(s => (string)s.Button.Content == section) is { Button: { } button })
                    button.IsChecked = true; // scrolls there
            }
        };
    }

    /// <summary>One entry per card, named by its title, so a new card shows up here by itself.</summary>
    private void BuildSections()
    {
        foreach (var card in Cards.Children.OfType<Border>())
        {
            if (card.Child is not StackPanel { Children: [TextBlock title, ..] })
                continue; // the note about the active profile has no title
            var button = new RadioButton { Style = (Style)FindResource("NavButton"), Content = title.Text, GroupName = "SettingsSections" };
            button.Checked += (_, _) =>
            {
                if (!_following)
                    JumpTo(card);
            };
            // Also when it's already the current section: the page may be scrolled partway down it.
            button.Click += (_, _) => JumpTo(card);
            _sections.Add((button, card));
            Sections.Children.Add(button);
        }
    }

    private void JumpTo(FrameworkElement card)
    {
        // At the bottom of the page several cards fit at once, so the scroll position alone
        // would move the selection off the one that was picked. Ignore the scroll this causes.
        _jumping = true;
        UiMotion.ScrollTo(Scroller, Scroller.VerticalOffset + card.TranslatePoint(new Point(0, 0), Scroller).Y - JumpMargin, () => _jumping = false);
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (s_restoreOffset is null)
            s_offset = Scroller.VerticalOffset;
        if (_jumping || _sections.Count == 0 || Scroller.ViewportHeight <= 0)
            return;
        var current = Scroller.VerticalOffset >= Scroller.ScrollableHeight - 1 && Scroller.ScrollableHeight > 0
            ? _sections[^1]
            : _sections.LastOrDefault(s => s.Card.TranslatePoint(new Point(0, 0), Scroller).Y <= JumpMargin * 2);
        _following = true;
        (current.Button ?? _sections[0].Button).IsChecked = true;
        _following = false;
    }

    private void OnPreviewCleanup(object sender, RoutedEventArgs e)
    {
        if (Application.Current is not App { Services: { } services })
            return;
        ClipForge.Core.Storage.StoragePlan plan;
        try
        {
            plan = StorageGuard.Preview(services);
        }
        catch (System.IO.IOException ex)
        {
            Dialogs.Tell("Cleanup preview", "Couldn't check your clips right now. Try again in a moment.\n\n" + ex.Message);
            return;
        }
        var archive = services.Settings.Storage.ArchiveRoot;
        var verb = archive.Length > 0 ? "move" : "delete";
        var text = plan.Deletions.Count == 0
            ? $"With the saved settings, cleanup wouldn't {verb} anything right now."
            : $"With the saved settings, cleanup would {verb} {plan.Deletions.Count} {(plan.Deletions.Count == 1 ? "clip" : "clips")}{(archive.Length > 0 ? " to " + archive : "")}:\n\n" +
              string.Join("\n", plan.Deletions.Take(15).Select(d => $"• {System.IO.Path.GetFileName(d.Candidate.Path)}  ({d.Reason})")) +
              (plan.Deletions.Count > 15 ? $"\n…and {plan.Deletions.Count - 15} more" : "");
        if (plan.Warning is not null)
            text += "\n\n" + plan.Warning;
        Dialogs.Tell("Cleanup preview", text);
    }
}
