using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ClipForge.App.Themes;
using ClipForge.App.ViewModels;
using ClipForge.Core.Help;

namespace ClipForge.App.Views;

/// <summary>
/// Draws the open topic as a FlowDocument in the app's own colors: keys as keys, notes in boxes, paths into Settings as
/// links, and the user's own shortcuts in place of the default ones. Drawn again for every topic.
/// </summary>
public partial class GuideView : UserControl
{
    private readonly Dictionary<string, Block> _anchors = [];
    private GuideViewModel? _viewModel;

    public GuideView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Watch(e.NewValue as GuideViewModel);
        Unloaded += (_, _) => Watch(null);
    }

    private void Watch(GuideViewModel? viewModel)
    {
        if (_viewModel is not null)
        {
            _viewModel.JumpRequested -= Jump;
            _viewModel.PropertyChanged -= OnViewModelChanged;
        }
        _viewModel = viewModel;
        if (_viewModel is null)
            return;
        _viewModel.JumpRequested += Jump;
        _viewModel.PropertyChanged += OnViewModelChanged;
        ShowTopic();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GuideViewModel.Topic))
            ShowTopic();
    }

    private void ShowTopic()
    {
        if (_viewModel is not { Topic: { } topic } viewModel)
        {
            Reader.Document = null;
            return;
        }
        Reader.Document = Render(topic, viewModel.Places);
        var section = viewModel.TakeSection();
        Dispatcher.BeginInvoke(() =>
        {
            Jump(section);
            // What was clicked is gone now. Without this the arrow keys would do nothing, instead of scrolling.
            if (!SearchBox.IsKeyboardFocusWithin)
                Reader.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel is { Topic: not null } inTopic)
        {
            inTopic.BackCommand.Execute(null);
            SearchBox.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _viewModel is { Search.Length: > 0 } searching)
        {
            searching.ClearSearchCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    /// <summary>Puts a heading at the top of the reader. Empty = the start of the topic.</summary>
    private void Jump(string id)
    {
        var scroller = FindScrollViewer(Reader);
        if (id.Length == 0 || !_anchors.TryGetValue(id, out var block))
            scroller?.ScrollToTop();
        // BringIntoView only makes it visible (often at the bottom); scrolling the
        // viewer's own ScrollViewer to the heading's offset puts it at the top.
        else if (scroller is not null && block.ContentStart.GetCharacterRect(LogicalDirection.Forward) is { IsEmpty: false } rect)
            scroller.ScrollToVerticalOffset(scroller.VerticalOffset + rect.Top - 8);
        else
            block.BringIntoView();
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer)
                return viewer;
            if (FindScrollViewer(child) is { } found)
                return found;
        }
        return null;
    }

    // ---- Rendering --------------------------------------------------------------

    private Brush ThemeBrush(string key) => (Brush)FindResource(key);

    private FlowDocument Render(GuideTopic topic, IReadOnlyList<GuidePlace> places)
    {
        _anchors.Clear();
        var document = new FlowDocument
        {
            FontFamily = (FontFamily)FindResource("UiFont"),
            FontSize = 14,
            LineHeight = 22,
            Foreground = ThemeBrush("TextBrush"),
            Background = Brushes.Transparent,
            PagePadding = new Thickness(0, 0, 24, 32),
            MaxPageWidth = 780,
            TextAlignment = TextAlignment.Left,
        };
        document.Blocks.Add(new Paragraph(new Run(topic.Title)) { FontSize = 26, LineHeight = 34, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        if (places.Count > 0)
            document.Blocks.Add(new BlockUIContainer(PlaceButtons(places)) { Margin = new Thickness(0, 0, 0, 14) });
        foreach (var section in topic.Sections)
        {
            if (section != topic.Sections[0])
            {
                var heading = new Paragraph(new Run(section.Title)) { FontSize = 18, LineHeight = 26, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 20, 0, 6) };
                _anchors[section.Id] = heading;
                document.Blocks.Add(heading);
            }
            foreach (var block in section.Blocks)
                document.Blocks.Add(RenderBlock(block));
        }
        return document;
    }

    private WrapPanel PlaceButtons(IReadOnlyList<GuidePlace> places)
    {
        var panel = new WrapPanel();
        foreach (var place in places)
        {
            var button = new Button { Content = place.Label, Command = _viewModel!.GoToCommand, CommandParameter = place, Margin = new Thickness(0, 0, 8, 0) };
            Ui.SetGlyph(button, "\uE8A7");
            panel.Children.Add(button);
        }
        return panel;
    }

    private Block RenderBlock(GuideBlock block) => block switch
    {
        GuideParagraph paragraph => Para(paragraph.Spans, new Thickness(0, 0, 0, 10)),
        GuideList list => List(list),
        GuideTable table => Table(table),
        GuideNote note => Note(note),
        _ => new Paragraph(),
    };

    private Paragraph Note(GuideNote note)
    {
        var paragraph = Para(note.Spans, new Thickness(0, 4, 0, 14));
        paragraph.Background = ThemeBrush("SurfaceBrush");
        paragraph.BorderBrush = ThemeBrush(note.IsWarning ? "WarningBrush" : "TertiaryBrush");
        paragraph.BorderThickness = new Thickness(3, 0, 0, 0);
        paragraph.Padding = new Thickness(14, 10, 14, 10);
        return paragraph;
    }

    private Paragraph Para(IReadOnlyList<InlineSpan> spans, Thickness margin)
    {
        var paragraph = new Paragraph { Margin = margin };
        foreach (var span in spans)
        {
            foreach (var inline in Inlines(span))
                paragraph.Inlines.Add(inline);
        }
        return paragraph;
    }

    private IEnumerable<Inline> Inlines(InlineSpan span)
    {
        if (span.Link is { } link)
            return [LinkTo(link, span.Text)];
        if (span.Code)
            return [new Run(span.Text) { FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 13, Background = ThemeBrush("SurfaceRaisedBrush") }];
        if (span.Bold)
        {
            if (GuideViewModel.LinkOf(span.Text) is { } place)
                return [LinkTo(place, span.Text)];
            if (GuideKeys.Of(span.Text) is not null)
                return Keys(span.Text);
        }
        var run = new Run(span.Text);
        if (span.Bold)
            run.FontWeight = FontWeights.SemiBold;
        if (span.Italic)
            run.FontStyle = FontStyles.Italic;
        return [run];
    }

    private Hyperlink LinkTo(string target, string text)
    {
        var link = new Hyperlink(new Run(text)) { Foreground = ThemeBrush("AccentBrush"), FocusVisualStyle = (Style)FindResource("FocusRing") };
        link.Click += (_, _) => _viewModel?.Follow(target);
        return link;
    }

    /// <summary>A shortcut drawn as keys, the user's own one if it's one of ClipForge's.</summary>
    private IEnumerable<Inline> Keys(string text)
    {
        var current = _viewModel?.CurrentShortcut(text) ?? text;
        if (current.Length == 0)
        {
            yield return new Run("(no shortcut set)") { Foreground = ThemeBrush("TextMutedBrush") };
            yield break;
        }
        var keys = GuideKeys.Of(current) ?? [current];
        for (var i = 0; i < keys.Count; i++)
        {
            if (i > 0)
                yield return new Run("\u2009+\u2009") { Foreground = ThemeBrush("TextMutedBrush") };
            yield return new InlineUIContainer(KeyCap(keys[i])) { BaselineAlignment = BaselineAlignment.Center };
        }
    }

    private Border KeyCap(string key) => new()
    {
        Background = ThemeBrush("ControlBrush"),
        BorderBrush = ThemeBrush("ControlBorderBrush"),
        BorderThickness = new Thickness(1, 1, 1, 2), // the thicker edge makes it look like a key
        CornerRadius = (CornerRadius)FindResource("RadiusSmall"),
        Padding = new Thickness(6, 0, 6, 1),
        MinWidth = 22,
        Child = new TextBlock { Text = key, FontSize = 12, LineHeight = 17, FontWeight = FontWeights.SemiBold, Foreground = ThemeBrush("TextBrush"), HorizontalAlignment = HorizontalAlignment.Center },
    };

    private List List(GuideList list)
    {
        var result = new List
        {
            MarkerStyle = list.Ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            Margin = new Thickness(0, 0, 0, 10),
            Padding = new Thickness(22, 0, 0, 0),
        };
        foreach (var item in list.Items)
        {
            var listItem = new ListItem(Para(item.Spans, new Thickness(0, 0, 0, 3)));
            if (item.Children is { } children)
            {
                var nested = List(children);
                nested.Margin = new Thickness(0, 0, 0, 4);
                listItem.Blocks.Add(nested);
            }
            result.ListItems.Add(listItem);
        }
        return result;
    }

    private Table Table(GuideTable table)
    {
        var result = new Table { CellSpacing = 0, Margin = new Thickness(0, 4, 0, 14), BorderBrush = ThemeBrush("BorderBrush"), BorderThickness = new Thickness(1) };
        // FlowDocument tables don't size Auto columns sensibly (rows balloon), so each
        // column gets a star share from its longest cell, clamped so short columns
        // like "Shortcut" stay readable and long text columns don't squeeze the rest.
        var columns = table.Header.Count;
        for (var c = 0; c < columns; c++)
        {
            var isKeys = GuideMarkdown.PlainText(table.Header[c]) is "Key" or "Shortcut"; // drawn keys are wider than their text
            var longest = table.Rows.Prepend(table.Header)
                .Select(row => c < row.Count ? GuideMarkdown.PlainText(row[c]).Length : 0)
                .DefaultIfEmpty(0).Max();
            result.Columns.Add(new TableColumn { Width = new GridLength(Math.Clamp(isKeys ? longest * 2 : longest, isKeys ? 24 : 8, 60), GridUnitType.Star) });
        }
        var group = new TableRowGroup();
        var header = table.Header.Select(GuideMarkdown.PlainText).ToList();
        group.Rows.Add(Row(table.Header, header: true, keyColumn: -1));
        foreach (var row in table.Rows)
            group.Rows.Add(Row(row, header: false, keyColumn: header.FindIndex(h => h is "Key" or "Shortcut")));
        result.RowGroups.Add(group);
        return result;
    }

    private TableRow Row(IReadOnlyList<IReadOnlyList<InlineSpan>> cells, bool header, int keyColumn)
    {
        var row = new TableRow();
        if (header)
            row.Background = ThemeBrush("SurfaceRaisedBrush");
        for (var i = 0; i < cells.Count; i++)
        {
            var paragraph = i == keyColumn ? KeyCell(GuideMarkdown.PlainText(cells[i])) : Para(cells[i], new Thickness(0));
            if (header)
                paragraph.FontWeight = FontWeights.SemiBold;
            row.Cells.Add(new TableCell(paragraph)
            {
                Padding = new Thickness(10, 6, 10, 6),
                BorderBrush = ThemeBrush("BorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            });
        }
        return row;
    }

    private Paragraph KeyCell(string text)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0) };
        foreach (var (part, keys) in GuideKeys.Split(text))
        {
            if (keys is null)
                paragraph.Inlines.Add(new Run(part) { Foreground = ThemeBrush("TextMutedBrush") });
            else
                paragraph.Inlines.AddRange(Keys(part).ToList());
        }
        return paragraph;
    }
}
