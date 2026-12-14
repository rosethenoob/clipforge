using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ClipForge.App.Views;

/// <summary>
/// A wrap panel that only creates the cards that are on screen (plus one row
/// above and below), for the Library grid.
/// </summary>
/// <remarks>
/// WHY: WPF's WrapPanel isn't virtualised, so a library of a few thousand
/// clips built a few thousand cards (and decoded as many thumbnails) up
/// front, which made the Library slow to open and heavy on memory. This panel
/// keeps that cost proportional to the window size instead.
///
/// ASSUMES every item is the same size, which holds for the Library cards
/// (fixed width and height). The size is measured once from the first card;
/// switching templates swaps in a new panel, so it never goes stale.
///
/// The panel is its own scroller (<see cref="IScrollInfo"/>) because a
/// virtualising panel has to know the scroll offset to pick which items to
/// create. Offsets are in pixels so scrolling feels like the old WrapPanel.
/// Standard (non-recycling) virtualisation: containers are created and
/// thrown away as rows scroll in and out, which is cheap for these cards.
/// </remarks>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    /// <summary>One mouse-wheel notch, matching what the non-virtual WrapPanel scrolled.</summary>
    private const double WheelStep = 48;
    private const double LineStep = 16;
    private const int CacheRows = 1;

    private Size _itemSize = Size.Empty;
    private Size _extent;
    private Size _viewport;
    private Point _offset;
    private int _perRow = 1;

    // ---- Layout -------------------------------------------------------------

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;
        // Touching the generator before generating makes sure InternalChildren is hooked up to it.
        _ = InternalChildren;
        if (count == 0)
        {
            CleanUp(0, -1);
            UpdateScrollInfo(availableSize, new Size(0, 0));
            return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, 0);
        }

        if (_itemSize.IsEmpty)
            MeasureFirstItem();

        var width = double.IsInfinity(availableSize.Width) ? _itemSize.Width : availableSize.Width;
        _perRow = Math.Max(1, (int)Math.Floor(width / Math.Max(1, _itemSize.Width)));
        var rows = (count + _perRow - 1) / _perRow;
        var extent = new Size(width, rows * _itemSize.Height);
        var viewport = new Size(width, double.IsInfinity(availableSize.Height) ? extent.Height : availableSize.Height);
        UpdateScrollInfo(viewport, extent);

        var firstRow = Math.Max(0, (int)Math.Floor(_offset.Y / _itemSize.Height) - CacheRows);
        var lastRow = Math.Min(rows - 1, (int)Math.Floor((_offset.Y + viewport.Height) / _itemSize.Height) + CacheRows);
        var first = firstRow * _perRow;
        var last = Math.Min(count - 1, (lastRow + 1) * _perRow - 1);

        Realize(first, last);
        CleanUp(first, last);
        return new Size(width, viewport.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var generator = ItemContainerGenerator;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var index = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            InternalChildren[i].Arrange(SlotFor(index));
        }
        return finalSize;
    }

    private Rect SlotFor(int index)
    {
        var row = index / _perRow;
        var column = index % _perRow;
        return new Rect(new Point(column * _itemSize.Width, row * _itemSize.Height - _offset.Y), _itemSize);
    }

    /// <summary>Creates item 0 just to learn the card size; CleanUp drops it again if it's off screen.</summary>
    private void MeasureFirstItem()
    {
        Realize(0, 0);
        var child = InternalChildren[0];
        child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _itemSize = child.DesiredSize.Width > 0 && child.DesiredSize.Height > 0 ? child.DesiredSize : new Size(1, 1);
    }

    /// <summary>
    /// Creates the containers for items first..last that don't exist yet.
    /// InternalChildren must stay in item order: the generator maps child
    /// positions to item indexes by that order.
    /// </summary>
    private void Realize(int first, int last)
    {
        var generator = ItemContainerGenerator;
        var start = generator.GeneratorPositionFromIndex(first);
        var childIndex = start.Offset == 0 ? start.Index : start.Index + 1;
        using (generator.StartAt(start, GeneratorDirection.Forward, allowStartAtRealizedItem: true))
        {
            for (var index = first; index <= last; index++, childIndex++)
            {
                if (generator.GenerateNext(out var isNew) is not UIElement child)
                    continue;
                if (isNew)
                {
                    if (childIndex >= InternalChildren.Count)
                        AddInternalChild(child);
                    else
                        InsertInternalChild(childIndex, child);
                    generator.PrepareItemContainer(child);
                }
                child.Measure(_itemSize.IsEmpty ? new Size(double.PositiveInfinity, double.PositiveInfinity) : _itemSize);
            }
        }
    }

    /// <summary>Throws away containers outside first..last.</summary>
    private void CleanUp(int first, int last)
    {
        var generator = ItemContainerGenerator;
        for (var i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            var index = generator.IndexFromGeneratorPosition(position);
            if (index < first || index > last)
            {
                generator.Remove(position, 1);
                RemoveInternalChildRange(i, 1);
            }
        }
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        // Reset is handled by the base class (it clears every child).
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move)
            RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
        base.OnItemsChanged(sender, args);
    }

    /// <summary>Keyboard navigation and ScrollIntoView reach items that have no container yet through here.</summary>
    protected override void BringIndexIntoView(int index)
    {
        if (_itemSize.IsEmpty || index < 0)
            return;
        var top = index / _perRow * _itemSize.Height;
        if (top < _offset.Y)
            SetVerticalOffset(top);
        else if (top + _itemSize.Height > _offset.Y + _viewport.Height)
            SetVerticalOffset(top + _itemSize.Height - _viewport.Height);
        UpdateLayout(); // so the caller finds the container straight after
    }

    // ---- IScrollInfo ----------------------------------------------------------

    private void UpdateScrollInfo(Size viewport, Size extent)
    {
        var changed = viewport != _viewport || extent != _extent;
        _viewport = viewport;
        _extent = extent;
        // The list can shrink (a filter) under the current offset: keep it in range.
        var maxOffset = Math.Max(0, _extent.Height - _viewport.Height);
        if (_offset.Y > maxOffset)
        {
            _offset.Y = maxOffset;
            changed = true;
        }
        if (changed)
            ScrollOwner?.InvalidateScrollInfo();
    }

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offset.Y;
    public ScrollViewer? ScrollOwner { get; set; }

    public void LineUp() => SetVerticalOffset(_offset.Y - LineStep);
    public void LineDown() => SetVerticalOffset(_offset.Y + LineStep);
    public void PageUp() => SetVerticalOffset(_offset.Y - _viewport.Height);
    public void PageDown() => SetVerticalOffset(_offset.Y + _viewport.Height);
    public void MouseWheelUp() => SetVerticalOffset(_offset.Y - WheelStep);
    public void MouseWheelDown() => SetVerticalOffset(_offset.Y + WheelStep);

    // The panel never scrolls sideways: it wraps to the width instead.
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void SetHorizontalOffset(double offset) { }

    public void SetVerticalOffset(double offset)
    {
        offset = Math.Clamp(offset, 0, Math.Max(0, _extent.Height - _viewport.Height));
        if (Math.Abs(offset - _offset.Y) < 0.5)
            return;
        _offset.Y = offset;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    /// <summary>Scrolls a focused card fully into view (arrow keys, clicking a half-visible card).</summary>
    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual is not UIElement element || _itemSize.IsEmpty)
            return Rect.Empty;
        var childIndex = InternalChildren.IndexOf(element);
        if (childIndex < 0)
        {
            // A descendant of a card: walk up to the card itself.
            for (DependencyObject? parent = VisualTreeHelper.GetParent(visual); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is UIElement card && InternalChildren.IndexOf(card) is var found and >= 0)
                {
                    childIndex = found;
                    break;
                }
            }
        }
        if (childIndex < 0)
            return Rect.Empty;
        var index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(childIndex, 0));
        BringIndexIntoView(index);
        return SlotFor(index);
    }
}
