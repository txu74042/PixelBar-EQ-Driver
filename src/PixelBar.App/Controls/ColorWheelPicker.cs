using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Brushes = System.Windows.Media.Brushes;

namespace PixelBar.App.Controls;

/// <summary>
/// High-DPI anti-aliased interactive HSV Color Wheel (Hue = angle, Saturation = radius, Value = 1.0)
/// crafted for effortless visual LED color selection without ever asking users for raw hex codes.
/// </summary>
public sealed class ColorWheelPicker : FrameworkElement
{
    private const int BitmapResolution = 256;
    private static readonly WriteableBitmap WheelBitmap = BuildWheelBitmap(BitmapResolution);

    private double _hueDeg = 210.0; // Default Apple Blue (#0A84FF)
    private double _saturation = 0.96;
    private bool _isDragging;

    public Color SelectedColor { get; private set; } = Color.FromRgb(0x0A, 0x84, 0xFF);

    /// <summary>Fires smoothly during drag or click whenever the picked color changes.</summary>
    public event Action<Color>? ColorChanged;

    /// <summary>Fires when the user finishes selecting (mouse up or single click).</summary>
    public event Action<Color>? ColorCommitted;

    public ColorWheelPicker()
    {
        Cursor = System.Windows.Input.Cursors.Hand;
        Focusable = false;
        SnapsToDevicePixels = false;
    }

    public void SetColor(Color color, bool raiseEvent = false)
    {
        RgbToHsv(color.R, color.G, color.B, out double h, out double s, out _);
        _hueDeg = h;
        _saturation = s;
        SelectedColor = HsvToColor(_hueDeg, _saturation, 1.0);
        InvalidateVisual();
        if (raiseEvent) ColorChanged?.Invoke(SelectedColor);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        double size = Math.Min(w, h);
        if (size < 16) return;

        double left = (w - size) * 0.5;
        double top = (h - size) * 0.5;
        double radius = size * 0.5 - 3.0;
        double cx = w * 0.5;
        double cy = h * 0.5;

        // Subtle recessed outer rim
        dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)), 1.2),
            new Point(cx, cy), radius + 1.4, radius + 1.4);

        // Anti-aliased pre-rendered HSV disc
        dc.DrawImage(WheelBitmap, new Rect(left + 3.0, top + 3.0, radius * 2.0, radius * 2.0));

        // Floating Apple-style selection reticle
        double rad = _hueDeg * Math.PI / 180.0;
        double dist = Math.Clamp(_saturation, 0.0, 1.0) * (radius - 2.0);
        double px = cx + Math.Cos(rad) * dist;
        double py = cy + Math.Sin(rad) * dist;

        // Outer soft contrast shadow ring
        dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(145, 0, 0, 0)), 3.2),
            new Point(px, py), 7.5, 7.5);
        // Inner vivid color fill + crisp white halo
        dc.DrawEllipse(new SolidColorBrush(SelectedColor), new Pen(Brushes.White, 2.2),
            new Point(px, py), 6.8, 6.8);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _isDragging = true;
        CaptureMouse();
        PickAt(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isDragging) return;
        PickAt(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_isDragging) return;
        _isDragging = false;
        ReleaseMouseCapture();
        PickAt(e.GetPosition(this));
        ColorCommitted?.Invoke(SelectedColor);
        e.Handled = true;
    }

    private void PickAt(Point pt)
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        double radius = size * 0.5 - 3.0;
        if (radius <= 4) return;

        double dx = pt.X - ActualWidth * 0.5;
        double dy = pt.Y - ActualHeight * 0.5;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        double sat = Math.Clamp(dist / radius, 0.0, 1.0);
        double hue = Math.Atan2(dy, dx) * 180.0 / Math.PI;
        if (hue < 0) hue += 360.0;

        _hueDeg = hue;
        _saturation = sat;
        SelectedColor = HsvToColor(_hueDeg, _saturation, 1.0);
        InvalidateVisual();
        ColorChanged?.Invoke(SelectedColor);
    }

    private static WriteableBitmap BuildWheelBitmap(int size)
    {
        var bmp = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
        byte[] pixels = new byte[size * size * 4];
        double half = (size - 1) * 0.5;
        double radius = half - 1.0;

        for (int y = 0; y < size; y++)
        {
            double dy = y - half;
            for (int x = 0; x < size; x++)
            {
                double dx = x - half;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                int idx = (y * size + x) * 4;

                if (dist > radius + 1.0)
                {
                    pixels[idx + 3] = 0;
                    continue;
                }

                // Smooth 1.2px edge antialiasing
                double alpha = dist <= radius - 0.5 ? 1.0 : Math.Clamp((radius + 0.7 - dist) / 1.2, 0.0, 1.0);
                double sat = Math.Clamp(dist / radius, 0.0, 1.0);
                double hue = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                if (hue < 0) hue += 360.0;

                var c = HsvToColor(hue, sat, 1.0);
                // Premultiplied BGRA for crisp WPF compositing
                pixels[idx + 0] = (byte)(c.B * alpha);
                pixels[idx + 1] = (byte)(c.G * alpha);
                pixels[idx + 2] = (byte)(c.R * alpha);
                pixels[idx + 3] = (byte)(255.0 * alpha);
            }
        }

        bmp.WritePixels(new Int32Rect(0, 0, size, size), pixels, size * 4, 0);
        bmp.Freeze();
        return bmp;
    }

    public static Color HsvToColor(double hueDeg, double sat, double val)
    {
        double h = ((hueDeg % 360.0) + 360.0) % 360.0;
        double c = val * sat;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = val - c;

        (double r1, double g1, double b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((b1 + m) * 255.0), 0, 255));
    }

    public static void RgbToHsv(byte r, byte g, byte b, out double hueDeg, out double sat, out double val)
    {
        double rd = r / 255.0, gd = g / 255.0, bd = b / 255.0;
        double max = Math.Max(rd, Math.Max(gd, bd));
        double min = Math.Min(rd, Math.Min(gd, bd));
        double delta = max - min;

        val = max;
        sat = max <= 0.0001 ? 0.0 : delta / max;

        if (delta <= 0.0001)
        {
            hueDeg = 0;
        }
        else if (max == rd)
        {
            hueDeg = 60.0 * (((gd - bd) / delta) % 6.0);
        }
        else if (max == gd)
        {
            hueDeg = 60.0 * (((bd - rd) / delta) + 2.0);
        }
        else
        {
            hueDeg = 60.0 * (((rd - gd) / delta) + 4.0);
        }

        if (hueDeg < 0) hueDeg += 360.0;
    }

    /// <summary>Friendly Chinese color name so users never see ugly raw hex codes.</summary>
    public static string DescribeColorZh(Color c)
    {
        RgbToHsv(c.R, c.G, c.B, out double h, out double s, out double v);
        if (v < 0.12) return "已关灯";
        if (s < 0.14) return "纯净白";
        if (s < 0.35) return h is >= 25 and <= 65 ? "暖米白" : "冰川白";
        return h switch
        {
            < 16 or >= 345 => "炽焰红",
            < 38 => "落日橙",
            < 64 => "暖阳金",
            < 95 => "青柠黄",
            < 155 => "极光绿",
            < 198 => "冰川青",
            < 245 => "星海蓝",
            < 288 => "幻夜紫",
            < 326 => "霓虹品红",
            _ => "樱花粉"
        };
    }
}
