namespace PixelBar.Driver.Protocol;

/// <summary>
/// Wire format of the Halo PixelBar control interface (usage page 0xFF14, 64-byte HID reports).
///
///   host -&gt; device : 2E AA ED &lt;cmd&gt; &lt;len-hi&gt; &lt;len-lo&gt; &lt;payload...&gt; &lt;checksum&gt; &lt;00 ...&gt;
///   device -&gt; host : 2F BB EC &lt;cmd&gt; &lt;len-hi&gt; &lt;len-lo&gt; &lt;payload...&gt; &lt;checksum&gt; &lt;00 ...&gt;
///
/// checksum = sum of every byte from 0xAA up to (but excluding) the checksum byte, low 8 bits.
///
/// SAFETY: the firmware trusts &lt;len-hi&gt;. A non-zero high length byte makes it wait for hundreds of
/// bytes that never arrive and the speaker stops responding until it is power-cycled. Every builder in
/// this file hard-codes a zero high byte and rejects payloads longer than <see cref="MaxPayload"/>.
/// </summary>
public static class PixelBarFrame
{
    public const int ReportSize = 64;
    public const byte HostMagic0 = 0x2E;
    public const byte HostMagic1 = 0xAA;
    public const byte HostMagic2 = 0xEC; // Official TempoHub 1.3.1 verified work-code (0xEC, not 0xED)
    public const byte DeviceMagic0 = 0x2F;
    public const byte DeviceMagic1 = 0xBB;
    public const byte DeviceMagic2 = 0xEC;

    /// <summary>64-byte report - 3 magic - 1 cmd - 2 length - 1 checksum = 57; capped at 50 (2B header + 48B UTF-8).</summary>
    public const int MaxPayload = 50;

    public static byte[] Build(byte command, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length,
                $"payload must be at most {MaxPayload} bytes; the firmware hangs on oversized frames");

        var packet = new byte[ReportSize];
        packet[0] = HostMagic0;
        packet[1] = HostMagic1;
        packet[2] = HostMagic2;
        packet[3] = command;
        packet[4] = 0;                       // length high byte is always 0 — never derive it
        packet[5] = (byte)payload.Length;    // length low byte
        payload.CopyTo(packet.AsSpan(6));

        int checksumIndex = 6 + payload.Length;
        byte sum = 0;
        for (int i = 1; i < checksumIndex; i++) sum += packet[i];
        packet[checksumIndex] = sum;
        return packet;
    }

    public static bool IsResponse(ReadOnlySpan<byte> packet, out byte command, out byte[] payload)
    {
        command = 0;
        payload = Array.Empty<byte>();
        if (packet.Length < 7) return false;
        if (packet[0] != DeviceMagic0 || packet[1] != DeviceMagic1 || packet[2] != DeviceMagic2) return false;

        command = packet[3];
        int length = (packet[4] << 8) | packet[5];
        if (length > packet.Length - 7) return false;

        byte sum = 0;
        for (int i = 1; i < 6 + length; i++) sum += packet[i];
        if (packet[6 + length] != sum) return false;

        payload = packet.Slice(6, length).ToArray();
        return true;
    }

    public static string Hex(ReadOnlySpan<byte> data)
        => Convert.ToHexString(data).Chunk(2).Select(c => new string(c.ToArray())).Aggregate((a, b) => a + " " + b);
}
