using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using JockeyBox.Settings;

namespace JockeyBox.Views.Shell;

/// <summary>
/// One draggable seam in the shell: a Thumb that resizes a single row or column,
/// clamps it to a floor and a ceiling, remembers the position in
/// <see cref="AppSettings.ShellSeams"/>, and can be moved from the keyboard.
///
/// <para><b>Why one control.</b> The four seams differ only in what they resize and
/// how far they may go; the drag arithmetic, the clamp, the persistence and the
/// keyboard path are the same, so they live here rather than four times over. The
/// dock's width splitter stays separate: it trades its host's whole width, which
/// has its own ceiling rule derived from the centre floor.</para>
///
/// <para><b>What it will not do.</b> It never invents a default position: a seam
/// with nothing stored keeps whatever the layout gives it (Auto content or a star
/// share), so a fresh install looks exactly like the layout before the splitters.</para>
/// </summary>
public partial class ShellSplitter : UserControl
{
    /// <summary>The drag zone's thickness, and the gap the seam costs when it moves.</summary>
    public const double BarThickness = 12;

    private const double Step = 8;
    private const double FineStep = 1;

    private RowDefinition? _row;
    private ColumnDefinition? _column;
    private double _min;
    private double _max;
    private string _seam = "";
    private AppSettings? _settings;
    private double _applied;

    /// <summary>The row/column size the layout gave this seam before it was bound,
    /// kept so a cleared seam can hand the size back instead of pinning it.</summary>
    private GridLength _bindLength;

    /// <summary>True once the operator (or the harness standing in for one) has
    /// actually moved this seam. Nothing is written to settings before that.</summary>
    private bool _userMoved;
    private double _otherMin;

    /// <summary>What the seam was last asked for, so a host resize can re-clamp it.</summary>
    private double _desired;

    public ShellSplitter()
    {
        InitializeComponent();
    }

    /// <summary>Raised after a drag or key move, with the seam's new pixel size.</summary>
    public event EventHandler<double>? Changed;

    /// <summary>The seam's current pixel size (0 when the row has not been laid out yet).</summary>
    public double Value => _row?.ActualHeight ?? _column?.ActualWidth ?? 0;

    /// <summary>The floor the seam may be dragged to.</summary>
    public double Minimum => _min;

    /// <summary>
    /// Optional test for "this position means auto". When a completed drag lands on
    /// such a value the seam stores 0 instead, so the layout is free to keep following
    /// the window (the waveform's fill) rather than being pinned at that size.
    /// </summary>
    public Func<double, bool>? IsAuto { get; set; }

    /// <summary>The ceiling the seam may be dragged to.</summary>
    public double Maximum => _max;

    /// <summary>
    /// Resize a row. The bar lies horizontally between the rows either side of it.
    /// </summary>
    /// <param name="otherMin">
    /// What the band under the seam needs, when it has a fixed minimum of its own
    /// (the track table's head, filter strip, column headers and one row). The
    /// ceiling is then the host's height minus that, so a drag can never push the
    /// content below the seam off the bottom of the pane.
    /// </param>
    public void BindRow(RowDefinition row, double min, double max, string seam,
                        string name, AppSettings? settings, double otherMin = 0)
    {
        _row = row;
        _column = null;
        _otherMin = otherMin;
        _bindLength = row.Height;
        Common(min, max, seam, name, settings);
        row.MinHeight = min;
        double saved = settings?.Seam(seam) ?? 0;

        // A position on either bound carries no intent: it is where a drag ran out,
        // or a value written by a build where the band was elastic (the transport's
        // old 46 is its own floor; the crossfader's 180 is its ceiling). Restoring
        // one would reserve a card's worth of dead air, or pin a band under the
        // content it has to draw. Drop it from the file, not just from the layout,
        // so a later build cannot be misled by it either.
        if (saved > 0 && (saved <= min + 0.5 || saved >= _max - 0.5))
        {
            Forget();
            return;
        }

        if (saved > 0)
        {
            _desired = Math.Clamp(saved, min, max);
            row.Height = new GridLength(_desired);
        }

        // A height remembered in a tall pane would push the table past its own
        // floor in a short one, so a bounded row re-clamps with the host's height.
        // It never persists, so growing the window again restores the position.
        if (otherMin > 0) HookHostSize();
    }

    /// <summary>
    /// Re-clamp whenever the host changes size. The control may be bound before it
    /// is in the tree (a tab's DataContext can arrive first), so the hook waits for
    /// Loaded in that case rather than being lost for the life of the seam.
    /// </summary>
    private void HookHostSize()
    {
        if (Parent is FrameworkElement host) host.SizeChanged += (_, _) => Reclamp();
        else Loaded += (_, _) =>
        {
            if (Parent is FrameworkElement late) late.SizeChanged += (_, _) => Reclamp();
        };

        // The first layout can be shorter than the pane the height was dragged in,
        // so clamp once as soon as the seam is loaded and has a host size.
        if (IsLoaded) Reclamp(); else Loaded += (_, _) => Reclamp();
    }

    /// <summary>
    /// Resize a column. The bar stands vertically between the columns either side.
    /// </summary>
    /// <param name="otherMin">
    /// What the column on the far side needs, when it has a fixed minimum of its own
    /// (the track table's six columns). The ceiling is then the host's width minus
    /// that, so a drag can never squeeze the neighbour into clipping.
    /// </param>
    public void BindColumn(ColumnDefinition column, double min, double max, string seam,
                           string name, AppSettings? settings, double otherMin = 0)
    {
        _column = column;
        _row = null;
        _otherMin = otherMin;
        _bindLength = column.Width;
        Common(min, max, seam, name, settings);
        column.MinWidth = min;
        double saved = settings?.Seam(seam) ?? 0;
        if (saved > 0 && (saved <= min + 0.5 || saved >= _max - 0.5))
        {
            Forget();
            saved = 0;
        }
        if (saved > 0)
        {
            _desired = Math.Clamp(saved, min, max);
            column.Width = new GridLength(_desired);
        }

        // A remembered width can outlive the dock it was dragged in: open the same
        // panel in a narrower window and it would squeeze the table past that table's
        // own minimum. The ceiling depends on the host's width, so re-clamp whenever
        // the host changes size - without forgetting the position, so widening again
        // restores it.
        if (Parent is FrameworkElement host)
            host.SizeChanged += (_, _) => Reclamp();
    }

    /// <summary>
    /// Raise the floor once the band's content has been measured.
    ///
    /// <para>A floor is not a preference: a seam may not drag a band below what its
    /// content needs, and a position remembered by an older layout has to clamp up to
    /// it rather than clip. Callers pass the content's measured height, so the call is
    /// idempotent - a floor already at or above it changes nothing.</para>
    /// </summary>
    public void SetFloor(double min)
    {
        min = Math.Max(1, Math.Ceiling(min));
        if (min <= _min + 0.5) return;
        _min = min;
        _max = Math.Max(_max, min);

        if (_row is not null) _row.MinHeight = min;
        else if (_column is not null) _column.MinWidth = min;

        // A remembered size below the floor was never reachable: it was written by a
        // build whose content was shorter, or against a floor this band no longer
        // has. The clamp would keep the layout right, but the number has to leave the
        // file as well, or every launch carries the same dead value forward.
        double saved = _settings?.Seam(_seam) ?? 0;
        if (saved > 0 && saved < min - 0.5)
        {
            Forget();
            return;
        }

        // Nothing stored, yet the layout left the band short of its content - only a
        // row that arrived pinned can do that. Hand it the floor.
        bool shortRow = _row is not null && _row.Height.IsAbsolute && _row.Height.Value < min;
        bool shortColumn = _column is not null && _column.Width.IsAbsolute && _column.Width.Value < min;
        if (saved <= 0 && (shortRow || shortColumn)) Write(min);
    }

    /// <summary>
    /// Drop this seam's remembered size: out of settings, so the file stops carrying
    /// a value nothing believes, and out of the layout, which returns to the size it
    /// had before the seam was bound - Auto for a content-sized band, its star share
    /// for a column. Used when the stored number turns out to be a bound rather than
    /// a choice, and when a measured floor rises past it.
    /// </summary>
    private void Forget()
    {
        RemoveStored();

        if (_row is not null) _row.Height = _bindLength;
        else if (_column is not null) _column.Width = _bindLength;
        _applied = 0;
        _desired = 0;
    }

    /// <summary>
    /// Delete this seam's key from settings, leaving the band where it is. Used when
    /// a drag ends on a bound: nothing is remembered, but the operator's band does
    /// not jump back under their pointer at the moment they let go.
    /// </summary>
    private void RemoveStored()
    {
        if (_settings is null || _seam.Length == 0 || _settings.Seam(_seam) == 0) return;
        _settings.RemoveSeam(_seam);
        _settings.Save();
    }

    /// <summary>
    /// The ceiling in force right now: the configured one, lowered to leave the
    /// neighbouring column its own minimum when the host is narrower than the seam
    /// was designed for.
    /// </summary>
    private double EffectiveMax()
    {
        if (_otherMin <= 0 || Parent is not FrameworkElement host) return _max;
        if (_column is not null && host.ActualWidth > 0)
        {
            return Math.Max(_min, Math.Min(_max, host.ActualWidth - _otherMin - BarThickness));
        }
        if (_row is not null && host.ActualHeight > 0)
        {
            return Math.Max(_min, Math.Min(_max, host.ActualHeight - _otherMin - BarThickness));
        }
        return _max;
    }

    private void Common(double min, double max, string seam, string name, AppSettings? settings)
    {
        _min = Math.Max(1, min);
        _max = Math.Max(_min, max);
        _seam = seam;
        _settings = settings;

        AutomationProperties.SetName(Handle, name);

        if (_column is not null)
        {
            Width = BarThickness;
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Stretch;
            Height = double.NaN;
            Handle.Cursor = Cursors.SizeWE;
            Handle.Template = (ControlTemplate)FindResource("VerticalBar");
        }
        else
        {
            // Row seams fill their whole 16 px row: Height=NaN + Stretch, so the
            // hit area is the gap and not a 12 px bar with a dead strip under it.
            // The drawn grip stays 2 px inside the template. Column seams are
            // unaffected: they keep their fixed 12 px bar beside the columns.
            Height = double.NaN;
            VerticalAlignment = VerticalAlignment.Stretch;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            Width = double.NaN;
            Handle.Cursor = Cursors.SizeNS;
            Handle.Template = (ControlTemplate)FindResource("HorizontalBar");
        }
    }

    private void Apply(double size, bool fromUser = false)
    {
        double current = Value;
        double clamped = Math.Clamp(size, _min, EffectiveMax());

        // The ceiling can sit below where the layout put the seam: the rail's
        // default is wider than a narrow dock can afford. Dragging toward the
        // ceiling must not then move the seam the other way - it stays put.
        if (fromUser && current > 0)
        {
            if (size > current && clamped < current) clamped = current;
            else if (size < current && clamped > current) clamped = current;
        }

        _applied = clamped;
        _desired = clamped;
        Write(clamped);
        Changed?.Invoke(this, clamped);
    }

    /// <summary>
    /// Re-apply the remembered position to the host's current width. Only columns
    /// have a neighbour to protect, so only they call this (on the host's size
    /// change); it never persists, so widening the dock again restores the position.
    /// </summary>
    private void Reclamp()
    {
        double desired = _desired > 0 ? _desired : Value;
        if (desired <= 0) return;
        double clamped = Math.Clamp(desired, _min, EffectiveMax());
        if (Math.Abs(clamped - Value) < 0.5) return;
        _desired = clamped;
        _applied = clamped;
        Write(clamped);
    }

    private void Write(double size)
    {
        if (_row is not null) _row.Height = new GridLength(size);
        else if (_column is not null) _column.Width = new GridLength(size);
    }

    private void OnDragDelta(object sender, DragDeltaEventArgs e)
    {
        // A vertical bar moves with the horizontal delta; the row bar with the
        // vertical one. Starting from Actual, not from the stored definition, so a
        // row that has never been dragged picks up where the layout put it.
        double delta = _column is not null ? e.HorizontalChange : e.VerticalChange;
        double current = _column is not null ? _column.ActualWidth : _row?.ActualHeight ?? 0;
        if (current <= 0) return;
        if (delta != 0) _userMoved = true;
        Apply(current + delta, fromUser: true);
        e.Handled = true;
    }

    private void OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        Persist();
        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? FineStep : Step;
        double current = _column is not null ? _column.ActualWidth : _row?.ActualHeight ?? 0;
        if (current <= 0) return;

        double? target = e.Key switch
        {
            Key.Up or Key.Left => current - step,
            Key.Down or Key.Right => current + step,
            Key.Home => _min,
            Key.End => EffectiveMax(),
            _ => null,
        };
        if (target is not { } size) return;

        _userMoved = true;
        Apply(size, fromUser: true);
        Persist();
        e.Handled = true;
    }

    /// <summary>
    /// Move the seam to a pixel size and persist it, without a pointer. The harness
    /// uses it (<c>--uishot-seam</c>) and it is the same path a completed drag takes.
    /// </summary>
    internal void MoveTo(double size)
    {
        _userMoved = true;
        Apply(size, fromUser: true);
        Persist();
    }

    private void Persist()
    {
        if (_settings is null || _seam.Length == 0) return;

        // Nothing is remembered until the operator has actually moved this seam.
        // Binding restores a position, it never creates one, so an untouched seam
        // leaves no key at all and the XAML floor and the measured content stay the
        // only authorities on how big the band is.
        if (!_userMoved) return;
        // The value just applied, not ActualHeight: a completed drag or a harness
        // move has not been laid out yet, so ActualHeight is still the old size and
        // settings.json would never hold what the operator sees.
        double value = _applied > 0 ? _applied : Value;
        if (value <= 0) return;

        // A position that means "auto" is stored as 0, not as the pixel value it
        // happens to be at this window size: otherwise a drag to the top would pin
        // the band and stop it growing when the window is made taller.
        if (IsAuto is { } isAuto && isAuto(value))
        {
            RemoveStored();
            return;
        }

        // A position sitting exactly on either bound is where the drag ran out, not
        // a size the operator chose: store nothing, so the band keeps following its
        // content instead of being pinned to a limit for ever.
        if (value <= _min + 0.5 || value >= _max - 0.5)
        {
            RemoveStored();
            return;
        }

        if (Math.Abs(_settings.Seam(_seam) - value) < 0.5) return;
        _settings.SetSeam(_seam, value);
        _settings.Save();
    }
}
