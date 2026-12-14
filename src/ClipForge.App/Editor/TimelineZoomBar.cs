using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ClipForge.App.Themes;
using ClipForge.App.ViewModels;
using ClipForge.Core.Editing;

namespace ClipForge.App.Editor;

/// <summary>
/// Scroll/zoom bar under the timeline: the bar is the visible window of the
/// edit. Drag the middle to scroll, drag a round grip to zoom.
/// </summary>
public sealed class TimelineZoomBar : FrameworkElement
{
    private const double GripRadius = 5;
    private readonly Brush _trackBrush = Palette.Brush("TimelineLane");
    private readonly Brush _barBrush = Palette.Brush("ControlBorder");
    private readonly Brush _gripBrush = Palette.Brush("TextMuted");

    private EditorViewModel? _vm;
    private enum Drag { None, Bar, Left, Right }
    private Drag _drag;
    private double _downX;
    private double _downStart;
    private double _downEnd;

    public TimelineZoomBar()
    {
        Height = 16;
        DataContextChanged += (_, e) =>
        {
            if (_vm is not null)
                _vm.PropertyChanged -= OnChanged;
            _vm = e.NewValue as EditorViewModel;
            if (_vm is not null)
                _vm.PropertyChanged += OnChanged;
            InvalidateVisual();
        };
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EditorViewModel.PixelsPerSecond) or nameof(EditorViewModel.ScrollSeconds)
            or nameof(EditorViewModel.Timeline) or nameof(EditorViewModel.TimelineViewWidth))
            InvalidateVisual();
    }

    /// <summary>Seconds the bar represents: the edit plus some room, or the visible span if that's longer.</summary>
    private double TotalSeconds
    {
        get
        {
            var vm = _vm!;
            var visible = vm.TimelineViewWidth / vm.PixelsPerSecond;
            return Math.Max(Math.Max(1, Ticks.ToSeconds(vm.Timeline.Duration) * 1.08), vm.ScrollSeconds + visible);
        }
    }

    private (double Left, double Right) BarX()
    {
        var vm = _vm!;
        var usable = Math.Max(1, ActualWidth - 2 * GripRadius);
        var total = TotalSeconds;
        var left = GripRadius + vm.ScrollSeconds / total * usable;
        var right = GripRadius + (vm.ScrollSeconds + vm.TimelineViewWidth / vm.PixelsPerSecond) / total * usable;
        return (left, Math.Max(left + 6, right));
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var dc = drawingContext;
        dc.DrawRectangle(_trackBrush, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_vm?.Project is null)
            return;
        var (left, right) = BarX();
        var mid = ActualHeight / 2;
        dc.DrawRoundedRectangle(_barBrush, null, new Rect(left, mid - 4, right - left, 8), 4, 4);
        dc.DrawEllipse(_gripBrush, null, new Point(left, mid), GripRadius, GripRadius);
        dc.DrawEllipse(_gripBrush, null, new Point(right, mid), GripRadius, GripRadius);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_vm?.Project is null)
            return;
        var x = e.GetPosition(this).X;
        var (left, right) = BarX();
        _drag = Math.Abs(x - left) <= GripRadius + 2 ? Drag.Left
            : Math.Abs(x - right) <= GripRadius + 2 ? Drag.Right
            : Drag.Bar;
        if (_drag == Drag.Bar && (x < left || x > right))
        {
            // Click outside the bar: centre the view there.
            var visible = _vm.TimelineViewWidth / _vm.PixelsPerSecond;
            _vm.ScrollSeconds = Math.Max(0, SecondsAt(x) - visible / 2);
            (left, right) = BarX();
        }
        _downX = x;
        _downStart = _vm.ScrollSeconds;
        _downEnd = _vm.ScrollSeconds + _vm.TimelineViewWidth / _vm.PixelsPerSecond;
        CaptureMouse();
        e.Handled = true;
    }

    private double SecondsAt(double x) => (x - GripRadius) / Math.Max(1, ActualWidth - 2 * GripRadius) * TotalSeconds;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag == Drag.None || _vm is null)
            return;
        var deltaSeconds = SecondsAt(e.GetPosition(this).X) - SecondsAt(_downX);
        var width = _vm.TimelineViewWidth;
        switch (_drag)
        {
            case Drag.Bar:
                _vm.ScrollSeconds = Math.Max(0, _downStart + deltaSeconds);
                break;
            case Drag.Left:
            {
                var start = Math.Clamp(_downStart + deltaSeconds, 0, _downEnd - 0.05);
                _vm.PixelsPerSecond = Math.Clamp(width / (_downEnd - start), 2, 2000);
                _vm.ScrollSeconds = start;
                break;
            }
            case Drag.Right:
            {
                var end = Math.Max(_downStart + 0.05, _downEnd + deltaSeconds);
                _vm.PixelsPerSecond = Math.Clamp(width / (end - _downStart), 2, 2000);
                break;
            }
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        _drag = Drag.None;
        ReleaseMouseCapture();
    }
}
