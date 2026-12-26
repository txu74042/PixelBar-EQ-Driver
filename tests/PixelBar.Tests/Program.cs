using System.Text;
using PixelBar.Assistant;
using PixelBar.Driver;
using PixelBar.Driver.Audio;
using PixelBar.Driver.Protocol;

// Self-contained test runner (no NuGet): dotnet run --project tests/PixelBar.Tests
int passed = 0, failed = 0;

void Check(string name, bool ok, string? detail = null)
{
    if (ok)
    {
        passed++;
        Console.WriteLine($"  PASS  {name}");
    }
    else
    {
        failed++;
        Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : $" — {detail}")}");
    }
}

byte Sum(byte[] packet, int from, int toExclusive)
{
    byte sum = 0;
    for (int i = from; i < toExclusive; i++) sum += packet[i];
    return sum;
}

Console.WriteLine("1. HID frame builder & parser");

var query = PixelBarFrame.Build((byte)PixelBarCommand.QueryVolume, ReadOnlySpan<byte>.Empty);
Check("report is 64 bytes", query.Length == 64);
Check("host magic 2E AA EC", query[0] == 0x2E && query[1] == 0xAA && query[2] == 0xEC);
Check("length high byte always 0", query[4] == 0);
Check("checksum over AA..length", query[6] == Sum(query, 1, 6));

bool threw = false;
try { PixelBarFrame.Build(0xEF, new byte[PixelBarFrame.MaxPayload + 1]); }
catch (ArgumentOutOfRangeException) { threw = true; }
Check("oversized payload rejected (firmware hang guard)", threw);

byte[] MakeReply(byte command, params byte[] payload)
{
    var reply = new byte[64];
    reply[0] = 0x2F; reply[1] = 0xBB; reply[2] = 0xEC; reply[3] = command;
    reply[4] = 0; reply[5] = (byte)payload.Length;
    payload.CopyTo(reply, 6);
    reply[6 + payload.Length] = Sum(reply, 1, 6 + payload.Length);
    return reply;
}

var volumeReply = MakeReply(0x66, 0x10, 0x0D);
Check("valid reply parsed", PixelBarFrame.IsResponse(volumeReply, out byte replyCommand, out byte[] replyPayload)
    && replyCommand == 0x66 && replyPayload.SequenceEqual(new byte[] { 0x10, 0x0D }));

var badChecksum = (byte[])volumeReply.Clone();
badChecksum[8] ^= 0xFF;
Check("bad checksum rejected", !PixelBarFrame.IsResponse(badChecksum, out _, out _));

Console.WriteLine();
Console.WriteLine("2. Native 6-band hardware EQ protocol (0x43 / 0x44 / 0x45)");

byte[] live0x43 =
{
    0x02, 0x06,
    0x00, 0x00, 0x3E, 0x00,
    0x01, 0x00, 0xFA, 0x04,
    0x02, 0x03, 0xE8, 0x06,
    0x03, 0x0F, 0xA0, 0x09,
    0x04, 0x1F, 0x40, 0x0C,
    0x05, 0x3E, 0x80, 0x0C,
};
Check("parse 0x43 26-byte hardware EQ reply", HardwareEqState.TryParse(live0x43, out var hwState) && hwState is { Bands.Count: 6 });
Check("band 0 decoded (62Hz, -6)", hwState!.Bands[0].FrequencyHz == 62 && hwState.Bands[0].GainStep == -6);
Check("band 2 decoded (1000Hz, 0)", hwState.Bands[2].FrequencyHz == 1000 && hwState.Bands[2].GainStep == 0);
Check("band 4 decoded (8000Hz, +6)", hwState.Bands[4].FrequencyHz == 8000 && hwState.Bands[4].GainStep == 6);

byte[] live0x45 =
{
    0x00, 0x00, 0x3E, 0x06,
    0x01, 0x00, 0xFA, 0x06,
    0x02, 0x03, 0xE8, 0x06,
    0x03, 0x0F, 0xA0, 0x06,
    0x04, 0x1F, 0x40, 0x06,
    0x05, 0x3E, 0x80, 0x06,
};
Check("parse 0x45 24-byte reset reply", HardwareEqState.TryParse(live0x45, out var resetState) && resetState!.Bands.All(b => b.GainStep == 0));

var bandWire = new HardwareEqBand(2, 1000, +3).ToWirePayload();
Check("0x44 wire payload [02 03 E8 09]", bandWire.SequenceEqual(new byte[] { 0x02, 0x03, 0xE8, 0x09 }));

var clampedBand = new HardwareEqBand(0, 62, 99);
Check("hardware EQ gain clamps to 0x0C max", clampedBand.RawGain == 0x0C);

Console.WriteLine();
Console.WriteLine("3. 10-band APO EQ math, presets & 348-byte binary IPC");

var testEq = EqPresets.FindByName("flat")!;
testEq.Bands[1].GainDb = 6.0f;  // 64 Hz
testEq.Bands[5].GainDb = -6.0f; // 1 kHz
testEq.Bands[8].GainDb = 4.0f;  // 8 kHz

double mag64 = testEq.EvaluateMagnitudeDb(64.0, 48000.0, includePreamp: false);
double mag1k = testEq.EvaluateMagnitudeDb(1000.0, 48000.0, includePreamp: false);
double mag8k = testEq.EvaluateMagnitudeDb(8000.0, 48000.0, includePreamp: false);
Check("biquad response @ 64Hz ≈ +6 dB", Math.Abs(mag64 - 6.0) < 0.2, $"{mag64:+0.00} dB");
Check("biquad response @ 1kHz ≈ -6 dB", Math.Abs(mag1k - (-6.0)) < 0.2, $"{mag1k:+0.00} dB");
Check("biquad response @ 8kHz ≈ +4 dB", Math.Abs(mag8k - 4.0) < 0.2, $"{mag8k:+0.00} dB");

testEq.ApplyAutoPreamp();
Check("auto-preamp compensates boost peak", testEq.PreampDb <= -5.5f, $"{testEq.PreampDb:0.0} dB");

var hwProjected = testEq.ProjectToHardware6Bands();
Check("project 10-band -> 6-band HW DSP", hwProjected.Length == 6 && hwProjected[0] > 0 && hwProjected[2] < 0 && hwProjected[4] > 0,
    string.Join(",", hwProjected));

Check("preset alias '去闷' -> clear-desk", EqPresets.FindByName("去闷")?.Name == "clear-desk");
Check("preset alias 'fps' -> fps-game", EqPresets.FindByName("fps")?.Name == "fps-game");
Check("preset alias '深夜' -> late-night", EqPresets.FindByName("深夜")?.Name == "late-night");

byte[] blob = ApoStateClient.SerializeBlob(testEq, revision: 7);
Check("APO IPC blob is exactly 348 bytes", blob.Length == 348);
Check("APO IPC blob checksum valid", ApoStateClient.ValidateBlob(blob));
var corruptBlob = (byte[])blob.Clone();
corruptBlob[50] ^= 0x55;
Check("APO IPC rejects corrupt blob", !ApoStateClient.ValidateBlob(corruptBlob));

Console.WriteLine();
Console.WriteLine("4. AI Assistant Tool Calling & Offline Fallback");

string tmpCfg = Path.Combine(Path.GetTempPath(), "pixelbar-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tmpCfg);
try
{
    using var ctrl = new SpeakerController(tmpCfg);
    var tools = new SpeakerTools(ctrl);

    var (_, ev1) = tools.Execute("apply_eq_preset", "{\"preset\":\"fps-game\"}");
    Check("tool apply_eq_preset executes", ev1.Success && ctrl.CurrentEq.Name == "fps-game");

    var (_, ev2) = tools.Execute("adjust_eq_tonal", "{\"bass_delta_db\":-3,\"vocal_mid_delta_db\":2}");
    Check("tool adjust_eq_tonal updates EQ", ev2.Success && ctrl.CurrentEq.Name == "AI-Tuned");

    var (handled, reply, offlineEvs) = tools.TryHandleOffline("桌面听歌有点闷，帮我调清爽");
    Check("offline fallback routes '去闷清爽'", handled && offlineEvs.Count == 1 && ctrl.CurrentEq.Name == "clear-desk", reply);

    var (_, evTime) = tools.Execute("get_time_and_date", "{}");
    Check("tool get_time_and_date returns formatted date", evTime.Success && evTime.ResultSummary.Contains("星期"));

    Check("transcript cleaner strips wake prefix",
        PixelBar.Assistant.Voice.SherpaVoiceEngine.CleanTranscript("你好小再，下一首歌") == "下一首歌");
    Check("TTS cleaner removes markdown formatting",
        PixelBar.Assistant.Voice.OfflineNeuralTts.CleanForSpeech("**已切换** `FPS` ✅") == "已切换 FPS");
    using (var testTts = new PixelBar.Assistant.Voice.OfflineNeuralTts())
    {
        Check("voice alias '磁性男声' -> kokoro:zm_deep",
            testTts.ResolveProfile("磁性男声").Id == "kokoro:zm_deep" || !testTts.KokoroAvailable);
        Check("voice alias '温柔女声' -> kokoro:zf_warm",
            testTts.ResolveProfile("温柔女声").Id == "kokoro:zf_warm" || !testTts.KokoroAvailable);
    }
}
finally
{
    try { Directory.Delete(tmpCfg, recursive: true); } catch { }
}

Console.WriteLine();
Console.WriteLine("5. Text truncation & enums");
Check("ascii truncated to 46 bytes", PixelBarText.TruncateUtf8(new string('A', 60)).Length == 46);
Check("cjk truncates on rune boundary", PixelBarText.TruncateUtf8(string.Concat(Enumerable.Repeat("汉", 20))).Length == 45);
Check("hex colour #00E5FF", PixelBarEnums.TryParseHexColor("#00E5FF", out var rgb) && rgb == ((byte)0x00, (byte)0xE5, (byte)0xFF));

Console.WriteLine();
Console.WriteLine("6. 256x32 pixel bitmap encoder (0x17, calibrated +10px odd-band & 5px seam @ x=113)");
var testPixels = new byte[PixelBitmapEncoder.Width * PixelBitmapEncoder.Height];
testPixels[0 * 256 + 0] = 1;       // Even: phys 0 -> buf 0 (unit 0, page 0, col 0, bit 0)
testPixels[0 * 256 + 112] = 1;     // Even: phys 112 -> buf 112 (unit 0, page 0, col 112, bit 0)
testPixels[0 * 256 + 113] = 1;     // Even: phys 113 -> buf 118 (unit 0, page 0, col 118, bit 0 — skips 113..117!)
testPixels[7 * 256 + 123] = 1;     // Even: phys 123 -> buf 128 (unit 0, page 1, col 0, bit 7)
testPixels[8 * 256 + 0] = 1;       // Odd:  phys 0 -> buf 10 (unit 0, page 2, col 10, bit 0)
testPixels[8 * 256 + 112] = 1;     // Odd:  phys 112 -> buf 122 (unit 0, page 2, col 122, bit 0)
testPixels[8 * 256 + 113] = 1;     // Odd:  phys 113 -> buf 128 (unit 0, page 3, col 0, bit 0 — skips 123..127!)
testPixels[15 * 256 + 240] = 1;    // Odd:  phys 240 -> buf 255 (unit 0, page 3, col 127, bit 7)
testPixels[16 * 256 + 0] = 1;      // Unit 1 Even: phys 0 -> buf 0
testPixels[31 * 256 + 240] = 1;    // Unit 1 Odd:  phys 240 -> buf 255
var encodedBmp = PixelBitmapEncoder.Encode(testPixels);
Check("encoded 256x32 bitmap is 1064 bytes", encodedBmp.Length == PixelBitmapEncoder.EncodedLength);
Check("unit 0 header [02 00 00 FF FF]", encodedBmp[0] == 0x02 && encodedBmp[2] == 0x00 && encodedBmp[3] == 0xFF && encodedBmp[4] == 0xFF);
Check("unit 1 header [02 00 04 FF FF]", encodedBmp[532] == 0x02 && encodedBmp[534] == 0x04 && encodedBmp[535] == 0xFF && encodedBmp[536] == 0xFF);
Check("even phys (0,0) -> page 0 col 0", encodedBmp[20 + 0] == 0x01);
Check("even phys (112,0) -> page 0 col 112", encodedBmp[20 + 112] == 0x01);
Check("even seam cols 113..117 stay zero", encodedBmp[20 + 113] == 0 && encodedBmp[20 + 117] == 0);
Check("even phys (113,0) -> page 0 col 118 (+5 seam skip)", encodedBmp[20 + 118] == 0x01);
Check("even phys (123,7) -> page 1 col 0", encodedBmp[20 + 128] == 0x80);
Check("odd phys (0,8) -> page 2 col 10 (+10 odd align)", encodedBmp[20 + 256 + 10] == 0x01);
Check("odd phys (112,8) -> page 2 col 122", encodedBmp[20 + 256 + 122] == 0x01);
Check("odd seam cols 123..127 stay zero", encodedBmp[20 + 256 + 123] == 0 && encodedBmp[20 + 256 + 127] == 0);
Check("odd phys (113,8) -> page 3 col 0 (+15 align)", encodedBmp[20 + 384 + 0] == 0x01);
Check("odd phys (240,15) -> page 3 col 127", encodedBmp[20 + 511] == 0x80);
Check("unit 1 even phys (0,16) -> page 0 col 0", encodedBmp[532 + 20] == 0x01);
Check("unit 1 odd phys (240,31) -> page 3 col 127", encodedBmp[532 + 20 + 511] == 0x80);

if (args.Contains("--live-bitmap"))
{
    Console.WriteLine();
    Console.WriteLine("7. LIVE 0x17 hardware bitmap push");
    // Draw clean border + cross calibration pattern
    var livePx = new byte[PixelBitmapEncoder.Width * PixelBitmapEncoder.Height];
    for (int x = 0; x < 256; x++) { livePx[0 * 256 + x] = 1; livePx[31 * 256 + x] = 1; }
    for (int y = 0; y < 32; y++) { livePx[y * 256 + 0] = 1; livePx[y * 256 + 255] = 1; }
    for (int x = 64; x < 192; x++) { livePx[15 * 256 + x] = 1; livePx[16 * 256 + x] = 1; }
    var liveEncoded = PixelBitmapEncoder.Encode(livePx);
    using var dev = PixelBarDevice.Open();
    var sw = System.Diagnostics.Stopwatch.StartNew();
    bool ok = dev.PushPixelBitmap(liveEncoded, 0x00, 0xA8, 0xFF);
    sw.Stop();
    Check($"live 0x17 push succeeded ({sw.ElapsedMilliseconds} ms)", ok);
    // Restore clock right after
    dev.SetScene(PixelBarScene.Clock, PixelBarTextColor.Blue);
}

Console.WriteLine();
Console.WriteLine($"passed {passed}, failed {failed}");
return failed == 0 ? 0 : 1;
