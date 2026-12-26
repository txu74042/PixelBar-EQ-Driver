using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PixelBar.Driver.Audio;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using FlowDirection = System.Windows.FlowDirection;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace PixelBar.App;

/// <summary>
/// Apple-grade GPU-accelerated acoustic frequency response curve renderer.
/// Supports both OLED Pure-Black Dark Mode and Cupertino Light Mode,
/// with 60 fps spring-damped morphing animations when switching presets or AI tuning.
/// </summary>
public sealed class EqCurveControl : FrameworkElement
{
    private static readonly double[] GridFreqs = { 32, 64, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
    private static readonly double[] GridDbs = { 12, 6, 0, -6, -12 };

    // Dark-mode (OLED Pure Black) pens & brushes
    private static readonly Pen DarkGridPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(20, 0xFF, 0xFF, 0xFF))), 1));
    private static readonly Pen DarkZeroPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(48, 0xFF, 0xFF, 0xFF))), 1.1));
    private static readonly Brush DarkLabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x78, 0x78, 0x7D)));
    private static readonly Pen DarkDotStroke = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF))), 1.8));
    private static readonly Brush DarkDotFill = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)));
    private static readonly Brush DarkDotHalo = Freeze(new SolidColorBrush(Color.FromArgb(52, 0x0A, 0x84, 0xFF)));
    private static readonly Brush DarkFillBrush = Freeze(new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromArgb(62, 0x0A, 0x84, 0xFF), 0.0),
            new(Color.FromArgb(18, 0x5E, 0x5C, 0xE6), 0.58),
            new(Color.FromArgb(0, 0x00, 0x00, 0x00), 1.0)
        },
        new Point(0.5, 0), new Point(0.5, 1)));

    // Light-mode (Cupertino Porcelain White) pens & brushes
    private static readonly Pen LightGridPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(20, 0x00, 0x00, 0x00))), 1));
    private static readonly Pen LightZeroPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(46, 0x00, 0x00, 0x00))), 1.1));
    private static readonly Brush LightLabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x86, 0x86, 0x8B)));
    private static readonly Pen LightDotStroke = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x00, 0x71, 0xE3))), 2.0));
    private static readonly Brush LightDotFill = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)));
    private static readonly Brush LightDotHalo = Freeze(new SolidColorBrush(Color.FromArgb(42, 0x00, 0x71, 0xE3)));
    private static readonly Brush LightFillBrush = Freeze(new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromArgb(52, 0x00, 0x71, 0xE3), 0.0),
            new(Color.FromArgb(16, 0x5E, 0x5C, 0xE6), 0.60),
            new(Color.FromArgb(0, 0xFF, 0xFF, 0xFF), 1.0)
        },
        new Point(0.5, 0), new Point(0.5, 1)));

    // Shared luminous acoustic curve strokes
    private static readonly Pen ActiveCurvePenDark = Freeze(new Pen(
        Freeze(new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Color.FromRgb(0x0A, 0x84, 0xFF), 0.0),
                new(Color.FromRgb(0x5E, 0x5C, 0xE6), 0.52),
                new(Color.FromRgb(0x64, 0xD2, 0xFF), 1.0)
            },
            new Point(0, 0.5), new Point(1, 0.5))),
        2.5) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });

    private static readonly Pen ActiveCurvePenLight = Freeze(new Pen(
        Freeze(new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Color.FromRgb(0x00, 0x71, 0xE3), 0.0),
                new(Color.FromRgb(0x58, 0x56, 0xD6), 0.55),
                new(Color.FromRgb(0x0A, 0x84, 0xFF), 1.0)
            },
            new Point(0, 0.5), new Point(1, 0.5))),
        2.5) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });

    private static readonly Pen ActiveGlowPenDark = Freeze(new Pen(
        Freeze(new SolidColorBrush(Color.FromArgb(54, 0x0A, 0x84, 0xFF))),
        7.0) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });

    private static readonly Pen ActiveGlowPenLight = Freeze(new Pen(
        Freeze(new SolidColorBrush(Color.FromArgb(30, 0x00, 0x71, 0xE3))),
        6.0) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });

    private static readonly Pen BypassCurvePen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93))), 1.8)
    {
        LineJoin = PenLineJoin.Round
    });

    private static readonly Brush BypassFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(14, 0x8E, 0x8E, 0x93)));
    private static readonly Brush DotBypassBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93)));
    private static readonly Pen DotBypassStrokePen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3C))), 1.4));
    private static readonly Brush SpectrumDarkBrush = Freeze(new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromArgb(120, 0x64, 0xD2, 0xFF), 0.0),
            new(Color.FromArgb(55, 0x0A, 0x84, 0xFF), 0.55),
            new(Color.FromArgb(12, 0x0A, 0x84, 0xFF), 1.0)
        },
        new Point(0.5, 0), new Point(0.5, 1)));
    private static readonly Brush SpectrumLightBrush = Freeze(new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromArgb(95, 0x00, 0x71, 0xE3), 0.0),
            new(Color.FromArgb(42, 0x58, 0x56, 0xD6), 0.6),
            new(Color.FromArgb(10, 0x00, 0x71, 0xE3), 1.0)
        },
        new Point(0.5, 0), new Point(0.5, 1)));
    private static readonly Typeface LabelFont = new(new System.Windows.Media.FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);

    private readonly EqProfile _displayProfile = new();
    private readonly double[] _currentGains = new double[10];
    private readonly double[] _targetGains = new double[10];
    private float[] _spectrumBands = Array.Empty<float>();
    private double _currentEnabled = 1.0;
    private double _targetEnabled = 1.0;
    private bool _hasInitialState;
    private bool _animating;
    private bool _isLightTheme;
    private long _lastTick;

    public bool IsLightTheme
    {
        get => _isLightTheme;
        set
        {
            if (_isLightTheme == value) return;
            _isLightTheme = value;
            InvalidateVisual();
        }
    }

    public EqCurveControl()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        Unloaded += (_, _) => StopAnimation();
    }

    public void SetSpectrum(float[] bands)
    {
        _spectrumBands = bands ?? Array.Empty<float>();
        InvalidateVisual();
    }

    public void SetProfile(EqProfile profile, bool animate = true)
    {
        int count = Math.Min(10, profile.Bands.Count);
        for (int i = 0; i < count; i++)
        {
            _displayProfile.Bands[i].FrequencyHz = profile.Bands[i].FrequencyHz;
            _displayProfile.Bands[i].Q = profile.Bands[i].Q;
            _displayProfile.Bands[i].FilterType = profile.Bands[i].FilterType;
            _targetGains[i] = profile.Bands[i].GainDb;
        }
        _targetEnabled = profile.Enabled ? 1.0 : 0.0;

        if (!_hasInitialState || !animate)
        {
            _hasInitialState = true;
            for (int i = 0; i < 10; i++) _currentGains[i] = _targetGains[i];
            _currentEnabled = _targetEnabled;
            SyncDisplayProfile();
            StopAnimation();
            InvalidateVisual();
            return;
        }

        StartAnimation();
    }

    private void StartAnimation()
    {
        if (_animating) return;
        _animating = true;
        _lastTick = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRenderFrame;
    }

    private void StopAnimation()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnRenderFrame;
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _lastTick) / (double)Stopwatch.Frequency, 0.001, 0.05);
        _lastTick = now;

        double alpha = 1.0 - Math.Exp(-18.0 * dt);
        double maxDiff = Math.Abs(_targetEnabled - _currentEnabled);
        _currentEnabled += (_targetEnabled - _currentEnabled) * alpha;

        for (int i = 0; i < 10; i++)
        {
            double diff = _targetGains[i] - _currentGains[i];
            if (Math.Abs(diff) > maxDiff) maxDiff = Math.Abs(diff);
            _currentGains[i] += diff * alpha;
        }

        if (maxDiff < 0.015)
        {
            for (int i = 0; i < 10; i++) _currentGains[i] = _targetGains[i];
            _currentEnabled = _targetEnabled;
            StopAnimation();
        }

        SyncDisplayProfile();
        InvalidateVisual();
    }

    private void SyncDisplayProfile()
    {
        _displayProfile.Enabled = _currentEnabled > 0.01;
        for (int i = 0; i < 10; i++)
        {
            _displayProfile.Bands[i].GainDb = (float)(_currentGains[i] * _currentEnabled);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 80 || h < 60) return;

        double padL = 34, padR = 16, padT = 14, padB = 24;
        double plotW = w - padL - padR;
        double plotH = h - padT - padB;
        double minLog = Math.Log10(20.0);
        double maxLog = Math.Log10(20000.0);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        double FreqToX(double f) => padL + (Math.Log10(f) - minLog) / (maxLog - minLog) * plotW;
        double DbToY(double db) => padT + (12.0 - Math.Clamp(db, -13.5, 13.5)) / 24.0 * plotH;

        var gridPen = _isLightTheme ? LightGridPen : DarkGridPen;
        var zeroPen = _isLightTheme ? LightZeroPen : DarkZeroPen;
        var labelBrush = _isLightTheme ? LightLabelBrush : DarkLabelBrush;

        foreach (double db in GridDbs)
        {
            double y = Math.Round(DbToY(db)) + 0.5;
            dc.DrawLine(db == 0 ? zeroPen : gridPen, new Point(padL, y), new Point(padL + plotW, y));
            var ft = new FormattedText(db == 0 ? "0" : $"{db:+0;-0}", CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, LabelFont, 10, labelBrush, dpi);
            dc.DrawText(ft, new Point(4, y - ft.Height * 0.5));
        }

        foreach (double f in GridFreqs)
        {
            double x = Math.Round(FreqToX(f)) + 0.5;
            dc.DrawLine(gridPen, new Point(x, padT), new Point(x, padT + plotH));
            string txt = f >= 1000 ? $"{f / 1000:0}k" : $"{f:0}";
            var ft = new FormattedText(txt, CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, LabelFont, 10, labelBrush, dpi);
            dc.DrawText(ft, new Point(x - ft.Width * 0.5, padT + plotH + 5));
        }

        if (!_hasInitialState) return;

        // Real-time WASAPI audio spectrum overlay softly behind the EQ curve
        if (_spectrumBands.Length > 0)
        {
            var barBrush = _isLightTheme ? SpectrumLightBrush : SpectrumDarkBrush;
            double slotW = plotW / _spectrumBands.Length;
            double barW = Math.Max(2.5, slotW * 0.56);
            double bottomY = padT + plotH;
            for (int i = 0; i < _spectrumBands.Length; i++)
            {
                float v = Math.Clamp(_spectrumBands[i], 0f, 1f);
                if (v < 0.02f) continue;
                double bh = v * (plotH * 0.88);
                double x = padL + i * slotW + (slotW - barW) * 0.5;
                dc.DrawRoundedRectangle(barBrush, null, new Rect(x, bottomY - bh, barW, bh), 2, 2);
            }
        }

        bool active = _currentEnabled > 0.15;
        double zeroY = DbToY(0);

        const int steps = 128;
        var curveGeo = new StreamGeometry();
        var fillGeo = new StreamGeometry();

        using (var cg = curveGeo.Open())
        using (var fg = fillGeo.Open())
        {
            for (int i = 0; i <= steps; i++)
            {
                double t = (double)i / steps;
                double f = Math.Pow(10.0, minLog + t * (maxLog - minLog));
                double db = _displayProfile.Enabled ? _displayProfile.EvaluateMagnitudeDb(f, 48000.0, includePreamp: false) : 0.0;
                double x = padL + t * plotW;
                double y = Math.Clamp(DbToY(db), padT, padT + plotH);
                var pt = new Point(x, y);

                if (i == 0)
                {
                    cg.BeginFigure(pt, isFilled: false, isClosed: false);
                    fg.BeginFigure(new Point(x, zeroY), isFilled: true, isClosed: true);
                    fg.LineTo(pt, isStroked: false, isSmoothJoin: false);
                }
                else
                {
                    cg.LineTo(pt, isStroked: true, isSmoothJoin: true);
                    fg.LineTo(pt, isStroked: false, isSmoothJoin: true);
                }

                if (i == steps)
                    fg.LineTo(new Point(x, zeroY), isStroked: false, isSmoothJoin: false);
            }
        }
        curveGeo.Freeze();
        fillGeo.Freeze();

        var fillBrush = active ? (_isLightTheme ? LightFillBrush : DarkFillBrush) : BypassFillBrush;
        var glowPen = _isLightTheme ? ActiveGlowPenLight : ActiveGlowPenDark;
        var curvePen = active ? (_isLightTheme ? ActiveCurvePenLight : ActiveCurvePenDark) : BypassCurvePen;
        var dotHalo = _isLightTheme ? LightDotHalo : DarkDotHalo;
        var dotFill = _isLightTheme ? LightDotFill : DarkDotFill;
        var dotStroke = _isLightTheme ? LightDotStroke : DarkDotStroke;

        dc.DrawGeometry(fillBrush, null, fillGeo);
        if (active) dc.DrawGeometry(null, glowPen, curveGeo);
        dc.DrawGeometry(null, curvePen, curveGeo);

        foreach (var b in _displayProfile.Bands)
        {
            double x = FreqToX(Math.Clamp(b.FrequencyHz, 20f, 20000f));
            double y = Math.Clamp(DbToY(b.GainDb), padT, padT + plotH);
            var center = new Point(x, y);
            if (active && Math.Abs(b.GainDb) > 0.15f)
                dc.DrawEllipse(dotHalo, null, center, 7.0, 7.0);
            dc.DrawEllipse(active ? dotFill : DotBypassBrush,
                active ? dotStroke : DotBypassStrokePen, center, 3.6, 3.6);
        }
    }

    private static T Freeze<T>(T obj) where T : Freezable
    {
        if (obj.CanFreeze) obj.Freeze();
        return obj;
    }
}
