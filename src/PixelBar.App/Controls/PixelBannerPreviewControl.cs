using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PixelBar.App.Services;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Brush = System.Windows.Media.Brush;

namespace PixelBar.App.Controls;

/// <summary>
/// True 1:1 WYSIWYG 246x32 physical LED Matrix Preview Card.
/// Renders the EXACT 1-bit pixel framebuffer pushed via HID 0x17 to the Halo PixelBar speaker,
/// using clean solid LED pixels with HighQuality resampling so NO rows are ever dropped or zebra-striped!
/// </summary>
public sealed class PixelBannerPreviewControl : FrameworkElement
{
    private const int SrcW = PixelMatrixRenderer.W;       // 256 buffer stride
    private const int VisW = PixelMatrixRenderer.UsableW; // 246 physical aligned width
    private const int LedH = PixelMatrixRenderer.H;       // 32 physical rows

    private static readonly Brush BezelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x05, 0x06, 0x09)));

    private bool _isHovered;
    private bool _isSelected;
    private Color _ledColor;
    private byte[] _pixels;
    private WriteableBitmap? _cachedBitmap;

    public PixelScreenPreset Preset { get; }
    public event Action<PixelScreenPreset>? Clicked;

    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; InvalidateVisual(); } }
    }

    public Color LedColor
    {
        get => _ledColor;
        set
        {
            if (_ledColor != value)
            {
                _ledColor = value;
                RebuildLedBitmap();
                InvalidateVisual();
            }
        }
    }

    public PixelBannerPreviewControl(PixelScreenPreset preset, Color ledColor)
    {
        Preset = preset;
        _ledColor = ledColor;
        _pixels = PixelMatrixRenderer.RenderPreset(preset.Id, DateTime.Now);
        Height = 56;
        Cursor = System.Windows.Input.Cursors.Hand;
        ToolTip = $"{preset.Title} — {preset.Subtitle}";
        SnapsToDevicePixels = true;
        RebuildLedBitmap();
    }

    public void RefreshClock()
    {
        if (!Preset.HasLiveClock) return;
        _pixels = PixelMatrixRenderer.RenderPreset(Preset.Id, DateTime.Now);
        RebuildLedBitmap();
        InvalidateVisual();
    }

    protected override void OnMouseEnter(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        _isHovered = true;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _isHovered = false;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        Clicked?.Invoke(Preset);
        e.Handled = true;
    }

    private void RebuildLedBitmap()
    {
        // Pure 1:1 native-resolution LED matrix (246x32) with solid luminous pixels (zero artificial zebra stripes!)
        var wb = new WriteableBitmap(VisW, LedH, 96, 96, PixelFormats.Bgra32, null);
        var buf = new byte[VisW * LedH * 4];

        byte lr = _ledColor.R;
        byte lg = _ledColor.G;
        byte lb = _ledColor.B;

        for (int y = 0; y < LedH; y++)
        {
            int srcRow = y * SrcW;
            int dstRow = y * VisW;
            for (int x = 0; x < VisW; x++)
            {
                int idx = (dstRow + x) * 4;
                if (_pixels[srcRow + x] != 0)
                {
                    buf[idx + 0] = lb;
                    buf[idx + 1] = lg;
                    buf[idx + 2] = lr;
                    buf[idx + 3] = 255;
                }
                else
                {
                    buf[idx + 0] = 9;
                    buf[idx + 1] = 6;
                    buf[idx + 2] = 5;
                    buf[idx + 3] = 255;
                }
            }
        }

        wb.WritePixels(new Int32Rect(0, 0, VisW, LedH), buf, VisW * 4, 0);
        wb.Freeze();
        _cachedBitmap = wb;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 60 || h < 24) return;

        var rect = new Rect(1, 1, w - 2, h - 2);

        if (_isSelected)
        {
            dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(100, 0x30, 0xD1, 0x58)), 3.0),
                new Rect(0, 0, w, h), 11, 11);
        }

        Color borderColor = _isSelected
            ? Color.FromRgb(0x30, 0xD1, 0x58)
            : _isHovered
                ? Color.FromArgb(165, _ledColor.R, _ledColor.G, _ledColor.B)
                : Color.FromArgb(36, 255, 255, 255);
        double borderThick = _isSelected ? 1.8 : 1.1;

        dc.DrawRoundedRectangle(BezelBrush, new Pen(new SolidColorBrush(borderColor), borderThick), rect, 10, 10);

        // Preserve exact physical aspect ratio (246:32) with HighQuality scaling so every single pixel row renders cleanly!
        double padX = 10;
        double padY = 6;
        double availW = Math.Max(32, w - padX * 2);
        double availH = Math.Max(12, h - padY * 2);
        double aspect = (double)VisW / LedH;
        double targetW = Math.Min(availW, availH * aspect);
        double targetH = targetW / aspect;
        double imgX = (w - targetW) * 0.5;
        double imgY = (h - targetH) * 0.5;

        if (_cachedBitmap is not null)
        {
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Fant);
            dc.DrawImage(_cachedBitmap, new Rect(imgX, imgY, targetW, targetH));
        }

        if (_isSelected)
        {
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58)), null, new Point(w - 10, 10), 3.4, 3.4);
        }
    }

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}
