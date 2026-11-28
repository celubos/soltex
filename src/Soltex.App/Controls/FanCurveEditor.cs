using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Soltex.Cooling;

namespace Soltex.App.Controls;

/// <summary>
/// A fan or pump curve, edited on the curve: temperature runs left to right, speed bottom to top. Drag a point to move it
/// (it stays between its neighbours and never below the channel's minimum); double-click empty space to add a point,
/// double-click a point or press Delete to remove it. The last point is fixed: everything runs at 100% from the
/// full-speed temperature. The shaded band at the bottom is below the minimum, and a line marks the current temperature.
/// Keyboard: 1–9 pick a point, Left and Right change its temperature, Up and Down its speed (Shift for steps of 5),
/// Insert adds a point after it, Delete removes it.
/// </summary>
public sealed class FanCurveEditor : FrameworkElement
{
    private const double LeftMargin = 40, BottomMargin = 22, TopMargin = 10, RightMargin = 12, HandleRadius = 8, HitRadius = 15;

    public static readonly DependencyProperty CurveBrushProperty = Register(nameof(CurveBrush));
    public static readonly DependencyProperty GridBrushProperty = Register(nameof(GridBrush));
    public static readonly DependencyProperty LabelBrushProperty = Register(nameof(LabelBrush));
    public static readonly DependencyProperty PlotBrushProperty = Register(nameof(PlotBrush));
    public static readonly DependencyProperty HandleBrushProperty = Register(nameof(HandleBrush));
    public static readonly DependencyProperty HandleTextBrushProperty = Register(nameof(HandleTextBrush));
    public static readonly DependencyProperty SelectedTextBrushProperty = Register(nameof(SelectedTextBrush));
    public static readonly DependencyProperty FocusBrushProperty = Register(nameof(FocusBrush));
    public static readonly DependencyProperty NowBrushProperty = Register(nameof(NowBrush));

    private static DependencyProperty Register(string name) => DependencyProperty.Register(name, typeof(Brush), typeof(FanCurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? CurveBrush { get => (Brush?)GetValue(CurveBrushProperty); set => SetValue(CurveBrushProperty, value); }
    public Brush? GridBrush { get => (Brush?)GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }
    public Brush? LabelBrush { get => (Brush?)GetValue(LabelBrushProperty); set => SetValue(LabelBrushProperty, value); }
    public Brush? PlotBrush { get => (Brush?)GetValue(PlotBrushProperty); set => SetValue(PlotBrushProperty, value); }
    public Brush? HandleBrush { get => (Brush?)GetValue(HandleBrushProperty); set => SetValue(HandleBrushProperty, value); }
    public Brush? HandleTextBrush { get => (Brush?)GetValue(HandleTextBrushProperty); set => SetValue(HandleTextBrushProperty, value); }
    public Brush? SelectedTextBrush { get => (Brush?)GetValue(SelectedTextBrushProperty); set => SetValue(SelectedTextBrushProperty, value); }
    public Brush? FocusBrush { get => (Brush?)GetValue(FocusBrushProperty); set => SetValue(FocusBrushProperty, value); }
    public Brush? NowBrush { get => (Brush?)GetValue(NowBrushProperty); set => SetValue(NowBrushProperty, value); }

    private List<CurvePoint> points = [new(20, 25), new(50, 100)];
    private CurveRange range = CurveRange.Coolant;
    private int minimum = CoolingLimits.FanMinimum;
    private double? now;
    private string subject = "Fan";
    private int selected, hovered = -1, dragging = -1;
    private bool changedDuringDrag, dragMoving;
    private Point dragStart;
    private CurvePoint dragOrigin = new(20, 25);

    public FanCurveEditor()
    {
        Focusable = true;
        FocusVisualStyle = null; // the selected point draws its own focus ring
        MinHeight = 180;
        SnapsToDevicePixels = true;
        SetResourceReference(CurveBrushProperty, "Studio.AccentBrush");
        SetResourceReference(GridBrushProperty, "Studio.StrokeBrush");
        SetResourceReference(LabelBrushProperty, "Studio.TextTertiaryBrush");
        SetResourceReference(PlotBrushProperty, "Studio.BaseBrush");
        SetResourceReference(HandleBrushProperty, "Studio.RaisedBrush");
        SetResourceReference(HandleTextBrushProperty, "Studio.TextBrush");
        SetResourceReference(SelectedTextBrushProperty, "Studio.OnAccentBrush");
        SetResourceReference(FocusBrushProperty, "Studio.TextBrush");
        SetResourceReference(NowBrushProperty, "Studio.TextSecondaryBrush");
        AutomationProperties.SetHelpText(this, "Numbers 1 to 9 pick a point. Left and Right change its temperature, Up and Down its speed, with Shift for steps of 5. Insert adds a point, Delete removes it.");
        UpdateStatus();
    }

    /// <summary>Raised for every change while editing (each drag step, each key).</summary>
    public event EventHandler? CurveChanged;

    /// <summary>Raised when an edit is finished (the mouse is released, a key edit, a point added or removed): the time to save.</summary>
    public event EventHandler? EditCompleted;

    public FanCurve Curve => new([.. points]);
    public int SelectedIndex => selected;
    public IReadOnlyList<CurvePoint> Points => points;

    /// <summary>Shows a curve with its range and minimum (made safe first). Does not raise <see cref="CurveChanged"/>.</summary>
    public void SetCurve(FanCurve curve, CurveRange curveRange, int minimumDuty, string name)
    {
        ArgumentNullException.ThrowIfNull(curve);
        ArgumentNullException.ThrowIfNull(curveRange);
        range = curveRange;
        minimum = minimumDuty;
        subject = name;
        points = [.. curve.Sanitize(minimumDuty, curveRange).Points];
        selected = Math.Clamp(selected, 0, points.Count - 2);
        AutomationProperties.SetName(this, name + " curve");
        UpdateStatus();
        InvalidateVisual();
    }

    /// <summary>The temperature now, marked on the curve; null hides the mark.</summary>
    public double? CurrentTemperature
    {
        get => now;
        set
        {
            if (now == value) return;
            now = value;
            InvalidateVisual();
        }
    }

    // ---- geometry ----

    private Rect PlotArea => new(LeftMargin, TopMargin, Math.Max(1, ActualWidth - LeftMargin - RightMargin), Math.Max(1, ActualHeight - TopMargin - BottomMargin));
    private double X(double temperature, Rect area) => area.Left + (Math.Clamp(temperature, range.Lowest, range.Highest) - range.Lowest) / (range.Highest - range.Lowest) * area.Width;
    private static double Y(double duty, Rect area) => area.Top + (100 - Math.Clamp(duty, 0, 100)) / 100 * area.Height;
    private double TemperatureAt(double x, Rect area) => range.Lowest + Math.Clamp((x - area.Left) / area.Width, 0, 1) * (range.Highest - range.Lowest);
    private static double DutyAt(double y, Rect area) => 100 - Math.Clamp((y - area.Top) / area.Height, 0, 1) * 100;
    private Point HandlePoint(int index, Rect area) => new(X(points[index].Temperature, area), Y(points[index].Duty, area));
    private bool IsFixed(int index) => index == points.Count - 1;

    /// <summary>Where a point is drawn (tests press on it).</summary>
    internal Point PointAt(int index) => HandlePoint(index, PlotArea);

    private int HitTest(Point point)
    {
        Rect area = PlotArea;
        int best = -1;
        double bestDistance = HitRadius;
        for (int i = points.Count - 1; i >= 0; i--)
        {
            double distance = (HandlePoint(i, area) - point).Length - (i == selected ? 2 : 0);
            if (distance < bestDistance) { bestDistance = distance; best = i; }
        }
        return best;
    }

    // ---- drawing ----

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 480 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 240 : Math.Min(availableSize.Height, 240));

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (ActualWidth < LeftMargin + RightMargin + 20 || ActualHeight < TopMargin + BottomMargin + 20) return;
        Rect area = PlotArea;
        double dim = IsEnabled ? 1 : 0.45;
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        Typeface typeface = new(TextElement.GetFontFamily(this), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        Color accent = (CurveBrush as SolidColorBrush)?.Color ?? Colors.MediumPurple;
        Pen grid = new(GridBrush, 1);

        drawingContext.DrawRoundedRectangle(PlotBrush, null, area, 6, 6);
        drawingContext.PushClip(new RectangleGeometry(area, 6, 6));
        // Below the minimum: shaded, the curve can't go there.
        drawingContext.PushOpacity(0.35);
        drawingContext.DrawRectangle(GridBrush, null, new Rect(area.Left, Y(minimum, area), area.Width, area.Bottom - Y(minimum, area)));
        drawingContext.Pop();
        drawingContext.PushOpacity(0.55);
        for (int t = (range.Lowest / 10 + 1) * 10; t < range.Highest; t += 10)
        {
            double x = Math.Round(X(t, area)) + 0.5;
            drawingContext.DrawLine(grid, new Point(x, area.Top), new Point(x, area.Bottom));
        }
        foreach (int duty in new[] { 25, 50, 75 })
        {
            double y = Math.Round(Y(duty, area)) + 0.5;
            drawingContext.DrawLine(grid, new Point(area.Left, y), new Point(area.Right, y));
        }
        drawingContext.Pop();
        // From the full-speed point everything runs at 100%.
        double full = Math.Round(X(range.FullSpeed, area)) + 0.5;
        drawingContext.DrawLine(new Pen(LabelBrush, 1) { DashStyle = DashStyles.Dash }, new Point(full, area.Top), new Point(full, area.Bottom));

        StreamGeometry line = new(), fill = new();
        using (StreamGeometryContext context = line.Open())
        {
            context.BeginFigure(new Point(area.Left, Y(points[0].Duty, area)), false, false);
            foreach (CurvePoint p in points) context.LineTo(new Point(X(p.Temperature, area), Y(p.Duty, area)), true, true);
            context.LineTo(new Point(area.Right, Y(points[^1].Duty, area)), true, true);
        }
        using (StreamGeometryContext context = fill.Open())
        {
            context.BeginFigure(new Point(area.Left, area.Bottom), true, true);
            context.LineTo(new Point(area.Left, Y(points[0].Duty, area)), false, false);
            foreach (CurvePoint p in points) context.LineTo(new Point(X(p.Temperature, area), Y(p.Duty, area)), false, false);
            context.LineTo(new Point(area.Right, Y(points[^1].Duty, area)), false, false);
            context.LineTo(new Point(area.Right, area.Bottom), false, false);
        }
        line.Freeze();
        fill.Freeze();
        drawingContext.DrawGeometry(new SolidColorBrush(Color.FromArgb((byte)(38 * dim), accent.R, accent.G, accent.B)), null, fill);
        drawingContext.PushOpacity(dim);
        drawingContext.DrawGeometry(null, new Pen(CurveBrush, 2.25) { LineJoin = PenLineJoin.Round }, line);
        drawingContext.Pop();

        // The temperature now, and the speed the curve gives there.
        if (now is { } temperature && range.IsSane(temperature))
        {
            double x = Math.Round(X(temperature, area)) + 0.5;
            double duty = Curve.DutyAt(temperature);
            drawingContext.DrawLine(new Pen(NowBrush, 1.25), new Point(x, area.Top), new Point(x, area.Bottom));
            drawingContext.DrawEllipse(NowBrush, null, new Point(x, Y(duty, area)), 4, 4);
            FormattedText label = Text(FormattableString.Invariant($"now {temperature:0.0} °C"), typeface, pixelsPerDip, 11, NowBrush);
            double labelX = x + 6 + label.Width > area.Right ? x - 6 - label.Width : x + 6;
            drawingContext.DrawText(label, new Point(labelX, area.Top + 4));
        }
        drawingContext.Pop(); // clip

        foreach (int duty in new[] { 0, 25, 50, 75, 100 })
        {
            FormattedText text = Text(duty.ToString(CultureInfo.InvariantCulture) + "%", typeface, pixelsPerDip, 11, LabelBrush);
            drawingContext.DrawText(text, new Point(area.Left - 6 - text.Width, Y(duty, area) - text.Height / 2));
        }
        for (int t = (range.Lowest + 9) / 10 * 10; t <= range.Highest; t += 10)
        {
            FormattedText text = Text(t.ToString(CultureInfo.InvariantCulture) + " °C", typeface, pixelsPerDip, 11, LabelBrush);
            double x = Math.Clamp(X(t, area) - text.Width / 2, area.Left - 4, area.Right - text.Width);
            drawingContext.DrawText(text, new Point(x, area.Bottom + 4));
        }

        for (int i = 0; i < points.Count; i++) if (i != selected) DrawHandle(drawingContext, i, area, typeface, pixelsPerDip, dim);
        DrawHandle(drawingContext, selected, area, typeface, pixelsPerDip, dim);
    }

    private void DrawHandle(DrawingContext drawingContext, int index, Rect area, Typeface typeface, double pixelsPerDip, double dim)
    {
        Point center = HandlePoint(index, area);
        bool isSelected = index == selected, isFixed = IsFixed(index);
        double radius = (isFixed ? HandleRadius - 3 : HandleRadius) + (isSelected || index == hovered || index == dragging ? 2 : 0);
        drawingContext.PushOpacity(dim);
        if (isSelected && IsKeyboardFocused)
            drawingContext.DrawEllipse(null, new Pen(FocusBrush, 2), center, radius + 4, radius + 4);
        if (isFixed) drawingContext.DrawEllipse(CurveBrush, null, center, radius, radius);
        else if (isSelected) drawingContext.DrawEllipse(CurveBrush, null, center, radius, radius);
        else drawingContext.DrawEllipse(HandleBrush, new Pen(CurveBrush, 1.75), center, radius, radius);
        if (!isFixed)
        {
            FormattedText text = Text((index + 1).ToString(CultureInfo.InvariantCulture), typeface, pixelsPerDip, 10.5, isSelected ? SelectedTextBrush : HandleTextBrush, FontWeights.SemiBold);
            drawingContext.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
        }
        drawingContext.Pop();
    }

    private static FormattedText Text(string value, Typeface typeface, double pixelsPerDip, double size, Brush? brush, FontWeight? weight = null)
    {
        Typeface face = weight is { } w ? new Typeface(typeface.FontFamily, FontStyles.Normal, w, FontStretches.Normal) : typeface;
        return new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, brush ?? Brushes.Gray, pixelsPerDip);
    }

    // ---- editing ----

    /// <summary>Moves a point, kept between its neighbours (a degree apart), at or above the minimum, and no lower than the point before.</summary>
    internal bool Move(int index, int temperature, int duty)
    {
        if (index < 0 || index >= points.Count || IsFixed(index)) return false;
        int low = index == 0 ? range.Lowest : points[index - 1].Temperature + 1;
        int high = points[index + 1].Temperature - 1;
        int floor = index == 0 ? minimum : Math.Max(minimum, points[index - 1].Duty);
        int ceiling = points[index + 1].Duty;
        CurvePoint moved = new(Math.Clamp(temperature, low, Math.Max(low, high)), Math.Clamp(duty, floor, Math.Max(floor, ceiling)));
        if (moved == points[index]) return false;
        points[index] = moved;
        Changed();
        return true;
    }

    /// <summary>Adds a point at a temperature, on the curve; false when the curve is full or a point is already there.</summary>
    internal bool Add(int temperature)
    {
        if (points.Count >= FanCurve.MaximumPoints || temperature <= range.Lowest - 1 || temperature >= range.FullSpeed) return false;
        if (points.Any(p => p.Temperature == temperature)) return false;
        int duty = (int)Math.Ceiling(Curve.DutyAt(temperature) - 1e-9);
        points.Add(new CurvePoint(temperature, Math.Clamp(duty, minimum, 100)));
        points.Sort((a, b) => a.Temperature.CompareTo(b.Temperature));
        selected = points.FindIndex(p => p.Temperature == temperature);
        Changed();
        return true;
    }

    /// <summary>Removes a point; the fixed last point and the last movable one stay.</summary>
    internal bool Remove(int index)
    {
        if (index < 0 || IsFixed(index) || points.Count <= FanCurve.MinimumPoints) return false;
        points.RemoveAt(index);
        selected = Math.Clamp(index - 1, 0, points.Count - 2);
        Changed();
        return true;
    }

    internal void Select(int index)
    {
        int next = Math.Clamp(index, 0, points.Count - 1);
        if (next == selected) return;
        selected = next;
        UpdateStatus();
        InvalidateVisual();
    }

    private void Changed()
    {
        UpdateStatus();
        InvalidateVisual();
        CurveChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Completed() => EditCompleted?.Invoke(this, EventArgs.Empty);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        Point position = e.GetPosition(this);
        int hit = HitTest(position);
        if (e.ClickCount == 2)
        {
            if (hit >= 0 ? Remove(hit) : Add((int)Math.Round(TemperatureAt(position.X, PlotArea)))) Completed();
            e.Handled = true;
            return;
        }
        if (hit < 0) return;
        Select(hit);
        if (IsFixed(hit)) return;
        BeginDrag(hit, position);
        CaptureMouse();
        e.Handled = true;
    }

    /// <summary>How far the pointer must move before a press on a point becomes a drag; a click only selects.</summary>
    internal const double DragThreshold = 4;

    /// <summary>A press on a point: nothing moves until the pointer travels <see cref="DragThreshold"/>.</summary>
    internal void BeginDrag(int index, Point start)
    {
        dragging = index;
        dragStart = start;
        dragOrigin = points[index];
        dragMoving = false;
        changedDuringDrag = false;
    }

    /// <summary>
    /// The pointer moved while pressed: the point follows the pointer's travel from where it was pressed (not the pointer
    /// itself, so pressing a little off its centre doesn't make it jump).
    /// </summary>
    internal void DragTo(Point position)
    {
        if (dragging < 0) return;
        Vector travel = position - dragStart;
        if (!dragMoving && travel.Length < DragThreshold) return;
        dragMoving = true;
        Rect area = PlotArea;
        Point target = new Point(X(dragOrigin.Temperature, area), Y(dragOrigin.Duty, area)) + travel;
        if (Move(dragging, (int)Math.Round(TemperatureAt(target.X, area)), (int)Math.Round(DutyAt(target.Y, area)))) changedDuringDrag = true;
    }

    /// <summary>The press ended: saves when the drag changed the curve.</summary>
    internal void EndDrag()
    {
        if (dragging < 0) return;
        dragging = -1;
        InvalidateVisual();
        if (changedDuringDrag) Completed();
        changedDuringDrag = false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point position = e.GetPosition(this);
        if (dragging >= 0 && e.LeftButton == MouseButtonState.Pressed)
        {
            DragTo(position);
            return;
        }
        int hit = HitTest(position);
        if (hit != hovered)
        {
            hovered = hit;
            Cursor = hit >= 0 && !IsFixed(hit) ? Cursors.SizeAll : null;
            ToolTip = hit >= 0 && IsFixed(hit) ? FormattableString.Invariant($"100% from {range.FullSpeed} °C, always") : null;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (dragging < 0) return;
        EndDrag();
        ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        EndDrag();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (hovered < 0) return;
        hovered = -1;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 5 : 1;
        CurvePoint point = points[selected];
        bool edited;
        switch (e.Key)
        {
            case >= Key.D1 and <= Key.D9: Select(e.Key - Key.D1); e.Handled = true; return;
            case >= Key.NumPad1 and <= Key.NumPad9: Select(e.Key - Key.NumPad1); e.Handled = true; return;
            case Key.Left: edited = Move(selected, point.Temperature - step, point.Duty); break;
            case Key.Right: edited = Move(selected, point.Temperature + step, point.Duty); break;
            case Key.Up: edited = Move(selected, point.Temperature, point.Duty + step); break;
            case Key.Down: edited = Move(selected, point.Temperature, point.Duty - step); break;
            case Key.Insert:
                int after = selected + 1 < points.Count ? (points[selected].Temperature + points[selected + 1].Temperature) / 2 : point.Temperature + 1;
                edited = Add(after);
                break;
            case Key.Delete or Key.Back: edited = Remove(selected); break;
            default: return;
        }
        if (edited) Completed();
        e.Handled = true;
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnGotKeyboardFocus(e); InvalidateVisual(); }
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); InvalidateVisual(); }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IsEnabledProperty) InvalidateVisual();
    }

    internal string Describe(int index)
    {
        CurvePoint p = points[index];
        return IsFixed(index)
            ? FormattableString.Invariant($"{subject}: 100% from {p.Temperature} °C, fixed")
            : FormattableString.Invariant($"{subject} point {index + 1} of {points.Count - 1}: {p.Duty}% at {p.Temperature} °C");
    }

    private void UpdateStatus() => AutomationProperties.SetItemStatus(this, Describe(selected));
}
