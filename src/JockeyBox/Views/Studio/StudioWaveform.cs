using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace JockeyBox.Views.Studio;

/// <summary>
/// The Studio's waveform strip: the vocal stem's envelope, the marked ranges drawn
/// over it, the playhead, and a drag that marks a new range.
///
/// <para>Plain <see cref="FrameworkElement"/> on purpose: it needs no template and
/// no resource dictionary of its own, so it can be dropped into the window without
/// the UserControl merge rule. It draws only; every decision (snap, merge, gate) is
/// the view model's.</para>
/// </summary>
public sealed class StudioWaveform : FrameworkElement
{
    public static readonly DependencyProperty PeaksProperty = DependencyProperty.Register(
        nameof(Peaks), typeof(IReadOnlyList<float>), typeof(StudioWaveform),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DurationSecondsProperty = DependencyProperty.Register(
        nameof(DurationSeconds), typeof(double), typeof(StudioWaveform),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PositionSecondsProperty = DependencyProperty.Register(
        nameof(PositionSeconds), typeof(double), typeof(StudioWaveform),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RangesProperty = DependencyProperty.Register(
        nameof(Ranges), typeof(IEnumerable<StudioRangeItem>), typeof(StudioWaveform),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<float>? Peaks
    {
        get => (IReadOnlyList<float>?)GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    public double DurationSeconds
    {
        get => (double)GetValue(DurationSecondsProperty);
        set => SetValue(DurationSecondsProperty, value);
    }

    public double PositionSeconds
    {
        get => (double)GetValue(PositionSecondsProperty);
        set => SetValue(PositionSecondsProperty, value);
    }

    public IEnumerable<StudioRangeItem>? Ranges
    {
        get => (IEnumerable<StudioRangeItem>?)GetValue(RangesProperty);
        set => SetValue(RangesProperty, value);
    }

    /// <summary>Raised when a drag finished: the operator wants a range here.</summary>
    public event Action<double, double>? SelectionCompleted;

    /// <summary>Raised on a click (no drag): move the playhead there.</summary>
    public event Action<double>? SeekRequested;

    private Point _dragStart;
    private double _dragStartSeconds;
    private double _dragEndSeconds;
    private bool _dragging;

    private static readonly Brush WaveBackground = new SolidColorBrush(Color.FromRgb(0x1B, 0x1B, 0x1D));
    private static readonly Brush Midline = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x40));
    private static readonly Brush Envelope = new SolidColorBrush(Color.FromRgb(0x7F, 0x9E, 0xB8));
    private static readonly Brush EnabledFill = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0x8A, 0x3D));
    private static readonly Brush EnabledEdge = new SolidColorBrush(Color.FromRgb(0xFF, 0xA0, 0x50));
    private static readonly Brush DisabledFill = new SolidColorBrush(Color.FromArgb(0x28, 0x9A, 0x9A, 0xA5));
    private static readonly Brush DisabledEdge = new SolidColorBrush(Color.FromRgb(0x7A, 0x7A, 0x84));
    private static readonly Brush Playhead = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));
    private static readonly Brush SelectionFill = new SolidColorBrush(Color.FromArgb(0x66, 0x6F, 0xCF, 0xFF));

    public StudioWaveform()
    {
        SnapsToDevicePixels = true;
        Cursor = Cursors.Cross;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        dc.DrawRectangle(WaveBackground, null, bounds);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 1 || height <= 1) return;

        double duration = DurationSeconds;
        double mid = height / 2;
        dc.DrawLine(new Pen(Midline, 1), new Point(0, mid), new Point(width, mid));

        // Ranges under the envelope, so the operator still sees the audio they cut.
        if (Ranges is not null && duration > 0)
        {
            foreach (var range in Ranges)
            {
                double x0 = XFor(range.StartSeconds, width, duration);
                double x1 = XFor(range.EndSeconds, width, duration);
                var rect = new Rect(x0, 0, Math.Max(1, x1 - x0), height);
                dc.DrawRectangle(range.Enabled ? EnabledFill : DisabledFill,
                    new Pen(range.Enabled ? EnabledEdge : DisabledEdge, 1), rect);
            }
        }

        if (Peaks is { Count: > 0 } peaks)
        {
            var pen = new Pen(Envelope, 1);
            double step = width / peaks.Count;
            for (int i = 0; i < peaks.Count; i++)
            {
                double amplitude = Math.Min(1.0, peaks[i]) * (mid - 2);
                double x = (i + 0.5) * step;
                dc.DrawLine(pen, new Point(x, mid - amplitude), new Point(x, mid + amplitude));
            }
        }

        if (_dragging)
        {
            double x0 = XFor(Math.Min(_dragStartSeconds, _dragEndSeconds), width, duration);
            double x1 = XFor(Math.Max(_dragStartSeconds, _dragEndSeconds), width, duration);
            dc.DrawRectangle(SelectionFill, null, new Rect(x0, 0, Math.Max(1, x1 - x0), height));
        }

        if (duration > 0)
        {
            double x = XFor(PositionSeconds, width, duration);
            dc.DrawLine(new Pen(Playhead, 1), new Point(x, 0), new Point(x, height));
        }
    }

    private static double XFor(double seconds, double width, double duration) =>
        duration <= 0 ? 0 : Math.Clamp(seconds, 0, duration) / duration * width;

    private double SecondsAt(Point point)
    {
        if (ActualWidth <= 0 || DurationSeconds <= 0) return 0;
        return Math.Clamp(point.X / ActualWidth, 0, 1) * DurationSeconds;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _dragStart = e.GetPosition(this);
        _dragStartSeconds = SecondsAt(_dragStart);
        _dragEndSeconds = _dragStartSeconds;
        _dragging = true;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;

        _dragEndSeconds = SecondsAt(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_dragging) return;

        _dragging = false;
        ReleaseMouseCapture();
        _dragEndSeconds = SecondsAt(e.GetPosition(this));
        InvalidateVisual();

        if (Math.Abs(_dragEndSeconds - _dragStartSeconds) * Math.Max(1, ActualWidth) / Math.Max(0.001, DurationSeconds) < 3)
            SeekRequested?.Invoke(_dragStartSeconds);
        else
            SelectionCompleted?.Invoke(Math.Min(_dragStartSeconds, _dragEndSeconds),
                                       Math.Max(_dragStartSeconds, _dragEndSeconds));

        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_dragging) return;

        // Losing the pointer ends the drag where it left, rather than leaving a
        // stuck capture that eats the next click in the window.
        _dragging = false;
        ReleaseMouseCapture();
        InvalidateVisual();
    }
}
