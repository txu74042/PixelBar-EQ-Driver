namespace PixelBar.Driver.Protocol;

/// <summary>
/// Encodes a monochrome pixel framebuffer into the EDIFIER Halo PixelBar 0x17
/// raw-framebuffer binary format (1064 bytes = two 532-byte units).
///
/// Hardware-calibrated physical LED mapping (verified to 0.0-pixel precision on physical PID_A160):
///   - Physical display is 241x32 continuous LEDs (x = 0..240, y = 0..31).
///   - Unit 0 covers physical rows 0..15; Unit 1 covers physical rows 16..31.
///   - Each unit = 20-byte header [0x02, 0x00, unitIndex*4, 0xFF, 0xFF, 15x 0x00] + 512 bytes (four 128B pages).
///   - Even 8-row bands (pages 0 &amp; 1, y=0..7 and y=16..23):
///       * physical x = 0..112   -> bufX = 0..112
///       * dead seam (5 cols)    -> bufX = 113..117 (skipped by hardware)
///       * physical x = 113..240 -> bufX = 118..245
///   - Odd 8-row bands (pages 2 &amp; 3, y=8..15 and y=24..31):
///       * dead left (10 cols)   -> bufX = 0..9     (skipped by hardware)
///       * physical x = 0..112   -> bufX = 10..122
///       * dead seam (5 cols)    -> bufX = 123..127 (skipped by hardware)
///       * physical x = 113..240 -> bufX = 128..255
/// </summary>
public static class PixelBitmapEncoder
{
    public const int Width = 256;
    public const int Height = 32;
    public const int UsableWidth = 241;      // 0..240 seamless physical LED columns
    public const int SeamColumn = 113;       // physical column where 5-col dead seam occurs
    public const int SeamSkipPx = 5;         // 5 skipped buffer columns at the seam
    public const int OddBandOffsetPx = 10;   // +10 buffer column shift on odd 8-row bands
    public const int HalfWidth = 128;
    public const int UnitHeaderSize = 20;
    public const int UnitDataSize = 512;
    public const int EncodedLength = 2 * (UnitHeaderSize + UnitDataSize); // 1064 bytes

    /// <summary>
    /// Encodes a flat row-major 256x32 buffer (<c>pixels[y * 256 + x] != 0</c> = lit LED, x in 0..240)
    /// into the 1064-byte payload accepted by <see cref="PixelBarDevice.PushPixelBitmap"/>,
    /// applying both the +10px odd-band shift and the 5px seam skip at column 113.
    /// </summary>
    public static byte[] Encode(ReadOnlySpan<byte> pixels256x32)
    {
        if (pixels256x32.Length != Width * Height)
            throw new ArgumentException($"Expected {Width * Height} pixels (256x32), got {pixels256x32.Length}.", nameof(pixels256x32));

        var output = new byte[EncodedLength];
        int dst = 0;

        for (int unitIndex = 0; unitIndex < 2; unitIndex++)
        {
            int yBase = unitIndex * 16;

            // 20-byte unit header
            output[dst + 0] = 0x02;
            output[dst + 1] = 0x00;
            output[dst + 2] = (byte)(unitIndex * 4);
            output[dst + 3] = 0xFF;
            output[dst + 4] = 0xFF;
            dst += UnitHeaderSize;

            // Four 128x8 quadrant pages
            for (int page = 0; page < 4; page++)
            {
                bool isOddBand = page >= 2; // y = 8..15 and y = 24..31
                int xBase = (page == 0 || page == 2) ? 0 : HalfWidth;
                int pageY = yBase + (isOddBand ? 8 : 0);

                for (int x = 0; x < HalfWidth; x++)
                {
                    int bufX = xBase + x;
                    int srcX = MapBufferColumnToPhysicalX(bufX, isOddBand);
                    byte col = 0;

                    if ((uint)srcX < UsableWidth)
                    {
                        for (int bit = 0; bit < 8; bit++)
                        {
                            if (pixels256x32[(pageY + bit) * Width + srcX] != 0)
                                col |= (byte)(1 << bit);
                        }
                    }

                    output[dst++] = col;
                }
            }
        }

        return output;
    }

    private static int MapBufferColumnToPhysicalX(int bufX, bool isOddBand)
    {
        int shifted = isOddBand ? bufX - OddBandOffsetPx : bufX;
        if (shifted < 0) return -1;
        if (shifted < SeamColumn) return shifted;
        if (shifted < SeamColumn + SeamSkipPx) return -1; // Hardware dead seam (5 cols)
        return shifted - SeamSkipPx;
    }
}
