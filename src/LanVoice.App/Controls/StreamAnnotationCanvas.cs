using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LanVoice.App.Controls;

/// <summary>
/// Transparent overlay canvas for drawing ephemeral, gradually fading pointer lines (2 seconds)
/// over a live stream. Handles uniform aspect-ratio letterboxing so normalized [0..1] coordinates
/// always map to the exact pixel on the streamed monitor or window.
/// </summary>
public sealed class StreamAnnotationCanvas : FrameworkElement
{
    public const double DefaultHoldMs = 550.0;
    public const double DefaultLifetimeMs = 2000.0;
    private const double DragThresholdPx = 4.0;
    private const double MinPointStepPx = 2.5;
    private const double BatchFlushIntervalMs = 40.0;
    private const int MaxPointsPerBatch = 16;

    public static readonly IReadOnlyList<(string Name, string Hex)> Palette =
    [
        ("Красный", "#FF3B30"),
        ("Жёлтый", "#FACC15"),
        ("Зелёный", "#22C55E"),
        ("Голубой", "#38BDF8"),
        ("Розовый", "#E879F9"),
        ("Белый", "#FFFFFF")
    ];

    public static readonly DependencyProperty VideoSourceProperty = DependencyProperty.Register(
        nameof(VideoSource), typeof(ImageSource), typeof(StreamAnnotationCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsDrawingEnabledProperty = DependencyProperty.Register(
        nameof(IsDrawingEnabled), typeof(bool), typeof(StreamAnnotationCanvas),
        new PropertyMetadata(false, OnDrawingEnabledChanged));

    public static readonly DependencyProperty DrawOnClickOnlyModeProperty = DependencyProperty.Register(
        nameof(DrawOnClickOnlyMode), typeof(bool), typeof(StreamAnnotationCanvas),
        new PropertyMetadata(false, OnDrawingEnabledChanged));

    public static readonly DependencyProperty StrokeColorHexProperty = DependencyProperty.Register(
        nameof(StrokeColorHex), typeof(string), typeof(StreamAnnotationCanvas),
        new PropertyMetadata("#FF3B30"));

    public static readonly DependencyProperty ShowAuthorLabelsProperty = DependencyProperty.Register(
        nameof(ShowAuthorLabels), typeof(bool), typeof(StreamAnnotationCanvas),
        new PropertyMetadata(true));

    private sealed class AnnotationStroke
    {
        public required List<(float X, float Y)> Points { get; init; }
        public required Color Color { get; init; }
        public string? AuthorNickname { get; init; }
        public long CreatedTimestamp { get; init; }
    }

    private readonly List<AnnotationStroke> _strokes = [];
    private readonly List<(float X, float Y)> _pendingBatch = [];
    private bool _isRenderingHooked;
    private bool _hasActiveStrokes;

    private bool _isPointerDown;
    private bool _hasDragged;
    private Point _pointerDownPos;
    private Point _lastAddedPos;
    private long _lastBatchFlushTimestamp;
    private AnnotationStroke? _liveLocalStroke;

    public StreamAnnotationCanvas()
    {
        ClipToBounds = true;
        Unloaded += (_, _) => UnhookRendering();
    }

    public ImageSource? VideoSource
    {
        get => (ImageSource?)GetValue(VideoSourceProperty);
        set => SetValue(VideoSourceProperty, value);
    }

    public bool IsDrawingEnabled
    {
        get => (bool)GetValue(IsDrawingEnabledProperty);
        set => SetValue(IsDrawingEnabledProperty, value);
    }

    /// <summary>
    /// When true, even a single click places a dot and does not fire <see cref="VideoClicked"/>.
    /// When false, dragging draws a line while a clean single click fires <see cref="VideoClicked"/>.
    /// </summary>
    public bool DrawOnClickOnlyMode
    {
        get => (bool)GetValue(DrawOnClickOnlyModeProperty);
        set => SetValue(DrawOnClickOnlyModeProperty, value);
    }

    public string StrokeColorHex
    {
        get => (string)GetValue(StrokeColorHexProperty);
        set => SetValue(StrokeColorHexProperty, value);
    }

    public bool ShowAuthorLabels
    {
        get => (bool)GetValue(ShowAuthorLabelsProperty);
        set => SetValue(ShowAuthorLabelsProperty, value);
    }

    public event Action<float[], string>? StrokeSegmentProduced;
    public event Action? VideoClicked;
    public event Action? VideoDoubleClicked;
    public event Action<bool>? HasActiveStrokesChanged;

    private static void OnDrawingEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StreamAnnotationCanvas canvas)
        {
            canvas.IsHitTestVisible = canvas.IsDrawingEnabled;
            canvas.Cursor = canvas.IsDrawingEnabled && canvas.DrawOnClickOnlyMode ? Cursors.Cross : null;
        }
    }

    public static double ComputeOpacity(double ageMs, double holdMs = DefaultHoldMs, double totalMs = DefaultLifetimeMs)
    {
        if (ageMs <= 0)
            return 1.0;
        if (ageMs >= totalMs)
            return 0.0;
        if (ageMs <= holdMs)
            return 1.0;

        double t = (ageMs - holdMs) / (totalMs - holdMs);
        double inv = 1.0 - t;
        return inv * inv;
    }

    public static Rect ComputeUniformVideoRect(double containerWidth, double containerHeight, double videoWidth, double videoHeight)
    {
        if (containerWidth <= 0 || containerHeight <= 0)
            return Rect.Empty;
        if (videoWidth <= 0 || videoHeight <= 0)
            return new Rect(0, 0, containerWidth, containerHeight);

        double scale = Math.Min(containerWidth / videoWidth, containerHeight / videoHeight);
        double rw = videoWidth * scale;
        double rh = videoHeight * scale;
        double rx = (containerWidth - rw) * 0.5;
        double ry = (containerHeight - rh) * 0.5;
        return new Rect(rx, ry, rw, rh);
    }

    private Rect GetVideoRect()
    {
        double cw = ActualWidth;
        double ch = ActualHeight;
        if (cw <= 0 || ch <= 0)
            return Rect.Empty;

        if (VideoSource is BitmapSource bmp && bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
            return ComputeUniformVideoRect(cw, ch, bmp.PixelWidth, bmp.PixelHeight);

        if (VideoSource != null && VideoSource.Width > 0 && VideoSource.Height > 0)
            return ComputeUniformVideoRect(cw, ch, VideoSource.Width, VideoSource.Height);

        return new Rect(0, 0, cw, ch);
    }

    public void AddRemoteStroke(float[] normalizedPoints, string colorHex, string? authorNickname = null)
    {
        if (normalizedPoints is not { Length: >= 2 } || (normalizedPoints.Length & 1) != 0)
            return;

        var pts = new List<(float X, float Y)>(normalizedPoints.Length / 2);
        for (int i = 0; i < normalizedPoints.Length; i += 2)
        {
            float x = Math.Clamp(normalizedPoints[i], 0f, 1f);
            float y = Math.Clamp(normalizedPoints[i + 1], 0f, 1f);
            pts.Add((x, y));
        }

        _strokes.Add(new AnnotationStroke
        {
            Points = pts,
            Color = ParseColor(colorHex),
            AuthorNickname = string.IsNullOrWhiteSpace(authorNickname) ? null : authorNickname,
            CreatedTimestamp = Stopwatch.GetTimestamp()
        });

        TrimExcessStrokes();
        EnsureRenderingHooked();
        UpdateActiveState(true);
        InvalidateVisual();
    }

    public void Clear()
    {
        _strokes.Clear();
        _pendingBatch.Clear();
        _liveLocalStroke = null;
        _isPointerDown = false;
        _hasDragged = false;
        UnhookRendering();
        UpdateActiveState(false);
        InvalidateVisual();
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters)
    {
        if (!IsDrawingEnabled)
            return null;
        return new PointHitTestResult(this, hitTestParameters.HitPoint);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!IsDrawingEnabled)
            return;

        if (e.ClickCount == 2 && !DrawOnClickOnlyMode)
        {
            CancelPointerCapture();
            VideoDoubleClicked?.Invoke();
            e.Handled = true;
            return;
        }

        var pos = e.GetPosition(this);
        var rect = GetVideoRect();
        if (rect.IsEmpty || rect.Width <= 1 || rect.Height <= 1)
            return;

        _isPointerDown = true;
        _hasDragged = false;
        _pointerDownPos = pos;
        _lastAddedPos = pos;
        _pendingBatch.Clear();
        _liveLocalStroke = null;
        _lastBatchFlushTimestamp = Stopwatch.GetTimestamp();

        if (TryToNormalized(pos, rect, out var norm))
        {
            _pendingBatch.Add(norm);
        }

        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isPointerDown || !IsDrawingEnabled)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishPointerStroke();
            return;
        }

        var pos = e.GetPosition(this);
        if (!_hasDragged)
        {
            double dist = (pos - _pointerDownPos).Length;
            if (dist < DragThresholdPx)
                return;

            _hasDragged = true;
            StartNewLocalStrokeFromPending();
        }

        if ((pos - _lastAddedPos).Length < MinPointStepPx)
            return;

        var rect = GetVideoRect();
        if (!TryToNormalized(pos, rect, out var norm))
            return;

        _lastAddedPos = pos;
        _pendingBatch.Add(norm);

        if (_liveLocalStroke == null)
            StartNewLocalStrokeFromPending();
        else
            _liveLocalStroke.Points.Add(norm);

        EnsureRenderingHooked();
        UpdateActiveState(true);
        InvalidateVisual();

        long now = Stopwatch.GetTimestamp();
        double elapsedMs = (now - _lastBatchFlushTimestamp) * 1000.0 / Stopwatch.Frequency;
        if (_pendingBatch.Count >= MaxPointsPerBatch || (elapsedMs >= BatchFlushIntervalMs && _pendingBatch.Count >= 2))
        {
            FlushPendingBatch(keepAnchorForContinuation: true);
        }

        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_isPointerDown)
            return;

        FinishPointerStroke();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_isPointerDown)
            FinishPointerStroke();
    }

    private void FinishPointerStroke()
    {
        bool wasDragged = _hasDragged;
        var rect = GetVideoRect();
        var downPos = _pointerDownPos;

        _isPointerDown = false;
        _hasDragged = false;
        _liveLocalStroke = null;
        if (IsMouseCaptured)
            ReleaseMouseCapture();

        if (wasDragged)
        {
            FlushPendingBatch(keepAnchorForContinuation: false);
            return;
        }

        _pendingBatch.Clear();

        if (DrawOnClickOnlyMode)
        {
            if (TryToNormalized(downPos, rect, out var norm))
            {
                var dotPts = new float[] { norm.X, norm.Y, norm.X, norm.Y };
                AddRemoteStroke(dotPts, StrokeColorHex, authorNickname: null);
                StrokeSegmentProduced?.Invoke(dotPts, StrokeColorHex);
            }
        }
        else
        {
            VideoClicked?.Invoke();
        }
    }

    private void CancelPointerCapture()
    {
        _isPointerDown = false;
        _hasDragged = false;
        _liveLocalStroke = null;
        _pendingBatch.Clear();
        if (IsMouseCaptured)
            ReleaseMouseCapture();
    }

    private void StartNewLocalStrokeFromPending()
    {
        var stroke = new AnnotationStroke
        {
            Points = [.. _pendingBatch],
            Color = ParseColor(StrokeColorHex),
            AuthorNickname = null,
            CreatedTimestamp = Stopwatch.GetTimestamp()
        };
        _liveLocalStroke = stroke;
        _strokes.Add(stroke);
        TrimExcessStrokes();
        EnsureRenderingHooked();
        UpdateActiveState(true);
    }

    private void FlushPendingBatch(bool keepAnchorForContinuation)
    {
        if (_pendingBatch.Count < 2)
        {
            if (!keepAnchorForContinuation)
                _pendingBatch.Clear();
            return;
        }

        var arr = new float[_pendingBatch.Count * 2];
        for (int i = 0; i < _pendingBatch.Count; i++)
        {
            arr[i * 2] = MathF.Round(_pendingBatch[i].X, 4);
            arr[i * 2 + 1] = MathF.Round(_pendingBatch[i].Y, 4);
        }

        StrokeSegmentProduced?.Invoke(arr, StrokeColorHex);
        _lastBatchFlushTimestamp = Stopwatch.GetTimestamp();

        if (keepAnchorForContinuation)
        {
            var anchor = _pendingBatch[^1];
            _pendingBatch.Clear();
            _pendingBatch.Add(anchor);
            // Start a fresh timed local segment so the tail fades smoothly while drawing continues
            StartNewLocalStrokeFromPending();
        }
        else
        {
            _pendingBatch.Clear();
        }
    }

    private static bool TryToNormalized(Point p, Rect videoRect, out (float X, float Y) norm)
    {
        if (videoRect.IsEmpty || videoRect.Width <= 1 || videoRect.Height <= 1)
        {
            norm = default;
            return false;
        }

        float nx = (float)Math.Clamp((p.X - videoRect.X) / videoRect.Width, 0.0, 1.0);
        float ny = (float)Math.Clamp((p.Y - videoRect.Y) / videoRect.Height, 0.0, 1.0);
        norm = (nx, ny);
        return true;
    }

    private void TrimExcessStrokes()
    {
        const int maxStrokes = 240;
        if (_strokes.Count > maxStrokes)
            _strokes.RemoveRange(0, _strokes.Count - maxStrokes);
    }

    private void EnsureRenderingHooked()
    {
        if (!_isRenderingHooked)
        {
            CompositionTarget.Rendering += OnCompositionRendering;
            _isRenderingHooked = true;
        }
    }

    private void UnhookRendering()
    {
        if (_isRenderingHooked)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _isRenderingHooked = false;
        }
    }

    private void UpdateActiveState(bool active)
    {
        if (_hasActiveStrokes != active)
        {
            _hasActiveStrokes = active;
            HasActiveStrokesChanged?.Invoke(active);
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        bool anyAlive = false;

        for (int i = _strokes.Count - 1; i >= 0; i--)
        {
            double ageMs = (now - _strokes[i].CreatedTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (ageMs >= DefaultLifetimeMs && !ReferenceEquals(_strokes[i], _liveLocalStroke))
                _strokes.RemoveAt(i);
            else
                anyAlive = true;
        }

        if (!anyAlive)
        {
            UnhookRendering();
            UpdateActiveState(false);
        }

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_strokes.Count == 0)
            return;

        var rect = GetVideoRect();
        if (rect.IsEmpty || rect.Width <= 1 || rect.Height <= 1)
            return;

        long now = Stopwatch.GetTimestamp();
        double coreThickness = Math.Clamp(rect.Width / 260.0, 2.5, 5.5);
        double haloThickness = coreThickness + 3.2;

        // Track the latest visible tip per author so we only draw one nickname tag per person
        Dictionary<string, (Point Tip, Color Color, double Opacity)>? authorTags = ShowAuthorLabels ? new(StringComparer.Ordinal) : null;

        for (int s = 0; s < _strokes.Count; s++)
        {
            var stroke = _strokes[s];
            if (stroke.Points.Count == 0)
                continue;

            double ageMs = (now - stroke.CreatedTimestamp) * 1000.0 / Stopwatch.Frequency;
            double opacity = ComputeOpacity(ageMs);
            if (opacity <= 0.005)
                continue;

            byte coreAlpha = (byte)Math.Clamp(Math.Round(opacity * 255), 0, 255);
            byte haloAlpha = (byte)Math.Clamp(Math.Round(opacity * 175), 0, 255);

            var haloColor = Color.FromArgb(haloAlpha, 0, 0, 0);
            var coreColor = Color.FromArgb(coreAlpha, stroke.Color.R, stroke.Color.G, stroke.Color.B);

            var p0 = new Point(rect.X + stroke.Points[0].X * rect.Width, rect.Y + stroke.Points[0].Y * rect.Height);
            Point lastPt = p0;

            bool isDot = stroke.Points.Count == 1 ||
                         (stroke.Points.Count == 2 &&
                          Math.Abs(stroke.Points[0].X - stroke.Points[1].X) < 0.0005f &&
                          Math.Abs(stroke.Points[0].Y - stroke.Points[1].Y) < 0.0005f);

            if (isDot)
            {
                double r = coreThickness * 1.45;
                var haloBrush = new SolidColorBrush(haloColor);
                haloBrush.Freeze();
                var coreBrush = new SolidColorBrush(coreColor);
                coreBrush.Freeze();
                dc.DrawEllipse(haloBrush, null, p0, r + 2.0, r + 2.0);
                dc.DrawEllipse(coreBrush, null, p0, r, r);
            }
            else
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(p0, isFilled: false, isClosed: false);
                    for (int i = 1; i < stroke.Points.Count; i++)
                    {
                        var pt = new Point(rect.X + stroke.Points[i].X * rect.Width, rect.Y + stroke.Points[i].Y * rect.Height);
                        ctx.LineTo(pt, isStroked: true, isSmoothJoin: true);
                        lastPt = pt;
                    }
                }
                geo.Freeze();

                var haloBrush = new SolidColorBrush(haloColor);
                haloBrush.Freeze();
                var haloPen = new Pen(haloBrush, haloThickness)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                haloPen.Freeze();

                var coreBrush = new SolidColorBrush(coreColor);
                coreBrush.Freeze();
                var corePen = new Pen(coreBrush, coreThickness)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                corePen.Freeze();

                dc.DrawGeometry(null, haloPen, geo);
                dc.DrawGeometry(null, corePen, geo);
            }

            if (authorTags != null && !string.IsNullOrEmpty(stroke.AuthorNickname))
            {
                authorTags[stroke.AuthorNickname] = (lastPt, stroke.Color, opacity);
            }
        }

        if (authorTags != null && authorTags.Count > 0 && rect.Width >= 280)
        {
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

            foreach (var (nick, info) in authorTags)
            {
                byte textAlpha = (byte)Math.Clamp(Math.Round(info.Opacity * 245), 0, 255);
                byte bgAlpha = (byte)Math.Clamp(Math.Round(info.Opacity * 175), 0, 255);

                var fgBrush = new SolidColorBrush(Color.FromArgb(textAlpha, 255, 255, 255));
                fgBrush.Freeze();
                var bgBrush = new SolidColorBrush(Color.FromArgb(bgAlpha, 12, 16, 24));
                bgBrush.Freeze();
                var borderBrush = new SolidColorBrush(Color.FromArgb(textAlpha, info.Color.R, info.Color.G, info.Color.B));
                borderBrush.Freeze();
                var borderPen = new Pen(borderBrush, 1.0);
                borderPen.Freeze();

                var ft = new FormattedText(nick, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, 11, fgBrush, dpi);
                double padX = 5, padY = 2;
                double w = ft.Width + padX * 2;
                double h = ft.Height + padY * 2;
                double x = Math.Clamp(info.Tip.X + 8, rect.X + 4, Math.Max(rect.X + 4, rect.Right - w - 4));
                double y = Math.Clamp(info.Tip.Y - h - 4, rect.Y + 4, Math.Max(rect.Y + 4, rect.Bottom - h - 4));

                dc.DrawRoundedRectangle(bgBrush, borderPen, new Rect(x, y, w, h), 4, 4);
                dc.DrawText(ft, new Point(x + padX, y + padY));
            }
        }
    }

    private static Color ParseColor(string? hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && ColorConverter.ConvertFromString(hex) is Color c)
                return c;
        }
        catch
        {
        }
        return Color.FromRgb(0xFF, 0x3B, 0x30);
    }
}
