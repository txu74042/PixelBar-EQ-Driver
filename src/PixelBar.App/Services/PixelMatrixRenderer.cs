using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using PixelBar.Driver.Protocol;

namespace PixelBar.App.Services;

/// <summary>
/// True 1:1 WYSIWYG 256x32 retro pixel-art renderer for EDIFIER Halo PixelBar.
///
/// Design rules for physical LED accuracy:
///   1. Every horizontal/vertical line, border, bracket, arrow, and outline is AT LEAST 2 LED pixels thick
///      (never fragile 1-row/1-column hairlines that disappear behind the physical LED diffuser).
///   2. All pixel-art sprites render in chunky 2x2 LED pixel blocks (authentic retro pixel-art look!).
///   3. Both the WPF preview card AND the HID 0x17 hardware uploader consume the EXACT same
///      <c>byte[256 * 32]</c> framebuffer — 100% pixel-identical WYSIWYG.
/// </summary>
public static class PixelMatrixRenderer
{
    public const int W = PixelBitmapEncoder.Width;        // 256 buffer width
    public const int UsableW = PixelBitmapEncoder.UsableWidth; // 246 physical aligned width
    public const int H = PixelBitmapEncoder.Height;       // 32

    public static byte[] RenderPreset(string presetId, DateTime now)
    {
        var c = new PixelCanvas();
        string hhmm = now.ToString("HH:mm");
        string hhmmss = now.ToString("HH:mm:ss");
        string dateSlash = now.ToString("MM/dd");
        string dateDot = now.ToString("M.dd");
        string fullDate = now.ToString("yyyy-MM-dd");
        string day = now.ToString("ddd", CultureInfo.InvariantCulture).ToUpperInvariant();

        switch (presetId)
        {
            // ==================== 1. 时钟类 ====================
            case "clk-native":
                c.DrawText(hhmmss, 10, 4, 22, bold: true, fontName: "Consolas");
                c.DrawSmall5x7(day, 152, 5, boldX: true);
                c.DrawSlashBar(180, 5, 48, 7);
                c.DrawSmall5x7(fullDate, 152, 18, boldX: true);
                break;

            case "clk-bracket":
                c.DrawCornerBrackets(20, 2, 216, 28, 9);
                c.DrawSmall5x7(day, 54, 5, boldX: true);
                c.DrawHBar(48, 15, 38, 2);
                c.DrawSmall5x7(now.ToString("yyyy"), 50, 19, boldX: true);
                c.DrawText(dateSlash, 108, 3, 24, bold: true, fontName: "Consolas");
                break;

            case "clk-chevron":
                c.DrawChevron(14, 16, right: false);
                c.DrawChevron(28, 16, right: false);
                c.DrawText(hhmm, 58, 3, 24, bold: true, fontName: "Consolas");
                c.DrawSmall5x7(day, 154, 18, boldX: true);
                c.DrawChevron(214, 16, right: true);
                c.DrawChevron(228, 16, right: true);
                break;

            case "clk-jishi":
                c.DrawHollowText("吉时", 12, 3, 22, bold: true);
                c.DrawText(hhmm, 96, 2, 16, bold: true, fontName: "Consolas");
                c.DrawSmall5x7($"{dateDot} {day}", 92, 21, boldX: true);
                c.DrawHollowText("已到", 184, 3, 22, bold: true);
                break;

            case "clk-coord":
                for (int y = 3; y <= 25; y += 5)
                    c.FillRect(10, y, (y % 10 == 3) ? 12 : 7, 3);
                c.DrawText("当前时空坐标", 28, 6, 17, bold: true);
                c.DrawCornerBrackets(164, 2, 82, 28, 7);
                c.DrawText(hhmm, 174, 4, 15, bold: true, fontName: "Consolas");
                c.DrawSmall5x7($"{dateDot} {day}", 174, 21, boldX: true);
                break;

            case "clk-look":
                c.DrawSlashBar(12, 3, 40, 6);
                c.DrawText("看看几点", 12, 11, 17, bold: true);
                c.DrawArrowRight(106, 20, 20);
                c.DrawSmall5x7($"{dateDot} {day}", 148, 3, boldX: true);
                c.DrawText(hhmm, 148, 11, 19, bold: true, fontName: "Consolas");
                break;

            case "clk-early":
            case "work-early":
                c.DrawText(hhmm, 8, 2, 17, bold: true, fontName: "Consolas");
                c.DrawSmall5x7($"{dateDot} {day}", 8, 21, boldX: true);
                c.DrawText("早点完成工作", 94, 2, 18, bold: true);
                c.DrawSlashBar(96, 23, 144, 6);
                break;

            case "clk-nothing":
            case "work-nothing":
                c.DrawText("啥都没干就已经", 8, 3, 16, bold: true);
                c.DrawSmall5x7($"{dateDot} {day}", 10, 22, boldX: true);
                c.DrawText(hhmm, 152, 4, 22, bold: true, fontName: "Consolas");
                break;

            case "clk-moyu":
            case "work-moyu":
                c.DrawText(hhmm, 8, 2, 17, bold: true, fontName: "Consolas");
                c.DrawSmall5x7($"{dateDot} {day}", 8, 21, boldX: true);
                c.DrawText("摸鱼吉时已到", 96, 2, 18, bold: true);
                c.DrawSmall5x7("HAPPY TIME", 116, 22, boldX: false);
                break;

            case "clk-drag":
            case "work-drag":
                c.DrawText("还拖?收你来了", 6, 6, 16, bold: true);
                c.DrawArrowRight(144, 16, 18);
                c.DrawText(hhmm, 168, 2, 16, bold: true, fontName: "Consolas");
                c.DrawSmall5x7($"{dateDot} {day}", 168, 21, boldX: true);
                break;

            // ==================== 2. 游戏类 ====================
            case "game-start":
                c.DrawRoundedFrame(20, 2, 216, 26, 2);
                c.DrawHBar(26, 29, 204, 2);
                c.DrawTextCentered("GAME   START", 6, 17, bold: true, fontName: "Consolas");
                break;

            case "game-firstblood":
                c.DrawHollowTextCentered("FIRST BLOOD", 2, 25, bold: true, fontName: "Consolas");
                break;

            case "game-loading":
                c.DrawSmall5x7("START", 8, 12, boldX: true);
                // Bold 2px-thick retro Switch handheld frame
                c.DrawRoundedFrame(62, 2, 132, 28, 2);
                c.DrawVBar(84, 3, 26, 2);
                c.DrawVBar(170, 3, 26, 2);
                c.FillRect(70, 8, 6, 6);     // Left stick
                c.DrawPlusBold(73, 21);      // Left D-pad
                c.DrawPlusBold(181, 11);     // Right buttons
                c.FillRect(178, 19, 6, 6);   // Right stick
                c.DrawSmall5x7("LOADING", 96, 12, boldX: true);
                c.DrawSmall5x7("GO!", 204, 12, boldX: true);
                break;

            case "game-levelup":
                c.DrawSpeedLinesBold(14, 16, left: true);
                c.DrawSprite2x(Sprites.Star, 44, 8);
                c.DrawTextCentered("LEVEL UP!", 7, 17, bold: true, fontName: "Consolas");
                c.DrawSprite2x(Sprites.Star, 194, 8);
                c.DrawSpeedLinesBold(224, 16, left: false);
                break;

            case "game-tower":
                c.DrawSprite2x(Sprites.TableSlam, 28, 4);
                c.DrawText("点塔! 点塔!", 80, 5, 19, bold: true);
                break;

            case "game-404lag":
                c.DrawSmall5x7("404", 8, 5, boldX: true);
                c.DrawSmall5x7("404", 8, 18, boldX: true);
                c.DrawSprite2x(Sprites.CryFace, 40, 5);
                c.DrawText("不是我菜是真卡", 78, 6, 18, bold: true);
                break;

            case "game-5lose":
                c.DrawSprite2x(Sprites.KneelGuy, 56, 4);
                c.DrawText("5连跪", 104, 4, 21, bold: true);
                break;

            case "game-5v5":
                c.DrawRoundedFrame(28, 3, 44, 26, 2);
                c.DrawSmall5x7("5V5", 37, 8, boldX: true);
                c.FillRect(38, 19, 4, 4);
                c.FillRect(58, 19, 4, 4);
                c.DrawHBar(45, 22, 10, 2);
                c.DrawText("上号! 上号!", 86, 5, 19, bold: true);
                break;

            case "game-party":
                c.DrawSprite2x(Sprites.TableSlam, 36, 4);
                c.DrawText("今晚开黑", 92, 5, 20, bold: true);
                break;

            case "game-duo":
                c.DrawSprite2x(Sprites.Heart, 20, 7);
                c.DrawSprite2x(Sprites.Heart, 56, 7);
                c.DrawText("甜蜜双排", 104, 5, 20, bold: true);
                c.DrawSprite2x(Sprites.Heart, 212, 7);
                break;

            case "game-bear":
                c.DrawSprite2x(Sprites.HeadsetBear, 28, 4);
                c.DrawText("人菜瘾还大", 80, 5, 20, bold: true);
                break;

            case "game-460ms":
                c.DrawRoundedFrame(18, 9, 64, 20, 2);
                c.DrawSmall5x7("460MS", 29, 15, boldX: true);
                c.DrawRoundedFrame(94, 6, 64, 20, 2);
                c.DrawSmall5x7("460MS", 105, 12, boldX: true);
                c.DrawRoundedFrame(170, 3, 68, 20, 2);
                c.DrawSmall5x7("460MS", 183, 9, boldX: true);
                break;

            // ==================== 3. 打工类 ====================
            case "work-tomorrow":
                c.DrawTextCentered("明天的事 明天再说", 1, 17, bold: true);
                c.DrawSmall5x7($"{hhmm}  {fullDate}  {day}", 38, 23, boldX: false);
                break;

            case "work-missyou":
                c.DrawBadgeBox(18, 3, 220, 26, "我在工位很想你", 17);
                break;

            case "work-boss":
                c.DrawSprite2x(Sprites.SmugCat, 44, 4);
                c.DrawText("专坑老板", 98, 5, 20, bold: true);
                break;

            case "work-offduty":
                c.DrawText(hhmm, 8, 2, 17, bold: true, fontName: "Consolas");
                c.DrawSmall5x7($"{dateDot} {day}", 8, 21, boldX: true);
                c.DrawText("准点下班 拒绝内卷", 90, 2, 16, bold: true);
                c.DrawSlashBar(92, 23, 150, 6);
                break;

            // ==================== 4. 读书类 ====================
            case "study-learning":
                c.DrawSprite2x(Sprites.SleepCat, 12, 4);
                c.DrawText("在学了 在学了", 86, 5, 19, bold: true);
                break;

            case "study-brain":
                c.DrawSprite2x(Sprites.SweatBrain, 24, 4);
                c.DrawText("死脑子 快记啊", 76, 5, 19, bold: true);
                break;

            case "study-duty":
                c.DrawSprite2x(Sprites.CheerGuy, 16, 6);
                c.DrawText("读书是我的本分", 64, 5, 19, bold: true);
                break;

            case "study-voluntary":
                c.DrawSprite2x(Sprites.CryFace, 10, 5);
                c.DrawText("自愿学习", 46, 5, 19, bold: true);
                c.DrawSlashBar(148, 7, 94, 18);
                break;

            case "study-hobby":
                c.DrawText("爱好:", 10, 7, 16, bold: true);
                c.DrawBadgeBox(64, 4, 56, 24, "学习", 15);
                c.DrawRoundedFrame(126, 4, 56, 24, 2);
                c.DrawText("学习", 136, 7, 15, bold: true);
                c.DrawRoundedFrame(188, 4, 56, 24, 2);
                c.DrawText("学习", 198, 7, 15, bold: true);
                break;

            case "study-princess":
                c.DrawHollowTextCentered("公主请学习", 2, 23, bold: true);
                break;

            case "study-prince":
                c.DrawHollowTextCentered("少爷请学习", 2, 23, bold: true);
                break;

            case "study-trash":
                c.DrawText("学术垃圾制造中", 24, 5, 19, bold: true);
                c.DrawSprite2x(Sprites.Recycle, 202, 5);
                break;

            case "study-shangan":
                c.DrawText("上岸", 34, 5, 19, bold: true);
                c.DrawSprite2x(Sprites.LaptopCat, 106, 4);
                c.DrawText("上岸", 162, 5, 19, bold: true);
                break;

            case "study-nopass":
                c.DrawTextCentered("我可以挂 科不能挂", 5, 19, bold: true);
                break;

            case "study-rest":
                c.DrawSprite2x(Sprites.PeekCat, 22, 4);
                c.DrawBadgeBox(72, 4, 34, 24, "休", 16);
                c.DrawBadgeBox(112, 4, 34, 24, "息", 16);
                c.DrawBadgeBox(152, 4, 34, 24, "中", 16);
                c.DrawSprite2x(Sprites.PeekCat, 198, 4);
                break;

            case "study-master":
                c.DrawText("你终硕", 68, 4, 20, bold: true);
                c.DrawSprite2x(Sprites.GradCap, 150, 4);
                c.DrawHBar(22, 28, 212, 2);
                break;

            // ==================== 5. 猫咪类 ====================
            case "cat-peek":
                c.DrawSprite2x(Sprites.PeekCat, 12, 4);
                c.DrawTextCentered("暗中观察", 4, 21, bold: true);
                break;

            case "cat-5heads":
                c.DrawSprite2x(Sprites.CatHead1, 14, 5);
                c.DrawSprite2x(Sprites.CatHead2, 62, 5);
                c.DrawSprite2x(Sprites.CatHead3, 110, 5);
                c.DrawSprite2x(Sprites.CatHead4, 158, 5);
                c.DrawSprite2x(Sprites.CatHead1, 206, 5);
                break;

            case "cat-pie":
                c.DrawSprite2x(Sprites.CatBall, 20, 5);
                c.DrawTextCentered("有猫饼", 4, 21, bold: true);
                c.DrawSprite2x(Sprites.CatBall, 200, 5);
                break;

            case "cat-stretch":
                for (int i = 0; i < 5; i++)
                    c.DrawSprite2x(Sprites.StretchCat, 8 + i * 48, 7);
                break;

            case "cat-paws":
                for (int i = 0; i < 5; i++)
                    c.DrawSprite2x(Sprites.CatPaw, 12 + i * 45, 5);
                c.DrawHBar(8, 28, 228, 2);
                break;

            case "cat-merit":
                c.DrawSprite2x(Sprites.MuyuCat, 40, 4);
                c.DrawText("功德+1", 100, 4, 21, bold: true);
                break;

            case "cat-moto":
                c.DrawSprite2x(Sprites.MotoCat, 28, 5);
                c.DrawText("猫托车", 104, 4, 21, bold: true);
                break;

            case "cat-loveme":
                c.DrawTextCentered("人 DO YOU LOVE 咪", 6, 17, bold: true);
                break;

            case "cat-morning":
                c.DrawSprite2x(Sprites.WaveCat, 34, 5);
                c.DrawText("古德猫宁", 100, 5, 20, bold: true);
                break;

            case "cat-warning":
                c.DrawSprite2x(Sprites.WarnTri, 18, 5);
                c.DrawTextCentered("注意坏猫", 4, 21, bold: true);
                c.DrawSprite2x(Sprites.WarnTri, 206, 5);
                break;

            // ==================== 6. 狗狗类 ====================
            case "dog-lineup":
                for (int i = 0; i < 6; i++)
                    c.DrawSprite2x(i % 2 == 0 ? Sprites.DogSit : Sprites.DogWalk, 10 + i * 40, 5);
                break;

            case "dog-paws":
                for (int i = 0; i < 8; i++)
                    c.DrawSprite2x(Sprites.DogPaw, 6 + i * 29, (i % 2 == 0) ? 4 : 13);
                break;

            case "dog-hearts":
                c.DrawSprite2x(Sprites.Heart, 16, 8);
                c.DrawSprite2x(Sprites.Heart, 56, 12);
                c.DrawSprite2x(Sprites.PeekDog, 108, 4);
                c.DrawSprite2x(Sprites.Heart, 176, 12);
                c.DrawSprite2x(Sprites.Heart, 216, 8);
                c.DrawHBar(14, 28, 228, 2);
                break;

            case "dog-bones":
                c.DrawSprite2x(Sprites.Bone, 14, 10);
                c.DrawSprite2x(Sprites.Bone, 60, 12);
                c.DrawSprite2x(Sprites.PeekDog, 110, 4);
                c.DrawSprite2x(Sprites.Bone, 170, 10);
                c.DrawSprite2x(Sprites.Bone, 214, 12);
                break;

            case "dog-shiba6":
                for (int i = 0; i < 6; i++)
                {
                    int bx = 8 + i * 38;
                    c.DrawRoundedFrame(bx, 3, 34, 26, 2);
                    c.DrawSprite2x(Sprites.DogFace, bx + 5, 7);
                }
                break;

            case "dog-silly":
                c.DrawText("笨蛋小狗", 44, 5, 20, bold: true);
                c.DrawSprite2x(Sprites.DogFace, 168, 5);
                break;

            case "dog-happy":
                c.DrawText("快乐小狗", 44, 5, 20, bold: true);
                c.DrawSprite2x(Sprites.HappyDog, 168, 5);
                break;

            case "dog-smile":
                c.DrawText("伸手不打笑脸狗", 14, 5, 19, bold: true);
                c.DrawSprite2x(Sprites.SmileDog, 198, 6);
                break;

            // ==================== 7. 热梗类 ====================
            case "meme-rich":
                c.DrawSprite2x(Sprites.MuyuCat, 40, 4);
                c.DrawText("暴富+1", 100, 4, 21, bold: true);
                break;

            case "meme-koi":
                c.DrawSprite2x(Sprites.KoiFish, 12, 6);
                c.DrawTextCentered("锦鲤附体", 4, 21, bold: true);
                c.DrawSprite2x(Sprites.KoiFish, 206, 6);
                break;

            case "meme-cotton":
                c.DrawSprite2x(Sprites.HeadsetBear, 6, 4);
                c.DrawText("惹到我算是踢到棉花", 50, 6, 16, bold: true);
                break;

            case "meme-strong":
                c.DrawSprite2x(Sprites.HeadsetBear, 10, 4);
                c.DrawText("素质不详 遇强则强", 56, 5, 18, bold: true);
                break;

            case "meme-nobar":
                c.DrawBanCircleBold(38, 16, 11);
                c.DrawTextCentered("禁止抬杠", 4, 21, bold: true);
                c.DrawBanCircleBold(218, 16, 11);
                break;

            case "meme-speechless":
                c.DrawSmall5x7("...", 10, 18, boldX: true);
                c.DrawSprite2x(Sprites.GarlicBird, 34, 6);
                c.DrawText("我的母语是无语", 74, 5, 19, bold: true);
                break;

            case "meme-chicken":
                c.DrawSprite2x(Sprites.Drumstick, 14, 4);
                c.DrawText("肚子享受 心里想瘦", 54, 5, 18, bold: true);
                break;

            case "meme-noanxiety":
                c.DrawTextCentered("拒 绝 焦 虑", 3, 22, bold: true);
                break;

            case "meme-vme50":
                c.DrawText("V我50", 20, 4, 21, bold: true);
                c.DrawHBar(102, 15, 78, 2);
                c.DrawHBar(102, 20, 78, 2);
                c.DrawSprite2x(Sprites.PeekCat, 188, 4);
                break;

            case "meme-garlic":
                c.DrawText("蒜鸟 蒜鸟", 42, 5, 20, bold: true);
                c.DrawSprite2x(Sprites.GarlicBird, 180, 6);
                break;

            default:
                c.DrawTextCentered(presetId, 5, 19, bold: true);
                break;
        }

        return c.Pixels;
    }

    /// <summary>Renders custom user text cleanly onto a real 256x32 pixel-art banner (2px-thick frame if enabled).</summary>
    public static byte[] RenderCustomText(string text, bool framed = false)
    {
        var c = new PixelCanvas();
        string t = string.IsNullOrWhiteSpace(text) ? "HALO PIXELBAR" : text.Trim();
        if (framed) c.DrawCornerBrackets(8, 2, UsableW - 16, 28, 8);

        int fontSize = t.Length switch
        {
            <= 8 => 21,
            <= 12 => 18,
            <= 16 => 15,
            _ => 13
        };
        int yOff = Math.Max(1, (H - fontSize - 4) / 2);
        c.DrawTextCentered(t, yOff, fontSize, bold: true);
        return c.Pixels;
    }

    // ==================== Bold 2px-Minimum 256x32 Pixel Drawing Engine ====================

    private sealed class PixelCanvas
    {
        public readonly byte[] Pixels = new byte[W * H];

        public void SetPixel(int x, int y, bool on = true)
        {
            if ((uint)x < W && (uint)y < H)
                Pixels[y * W + x] = on ? (byte)1 : (byte)0;
        }

        public void FillRect(int x, int y, int w, int h, bool on = true)
        {
            for (int yy = y; yy < y + h; yy++)
                for (int xx = x; xx < x + w; xx++)
                    SetPixel(xx, yy, on);
        }

        public void DrawHBar(int x, int y, int len, int thickness = 2, bool on = true)
            => FillRect(x, y, len, Math.Max(2, thickness), on);

        public void DrawVBar(int x, int y, int len, int thickness = 2, bool on = true)
            => FillRect(x, y, Math.Max(2, thickness), len, on);

        public void DrawRoundedFrame(int x, int y, int w, int h, int t = 2)
        {
            t = Math.Max(2, t);
            // Outer rounded corner cutout (2px chamfer) + bold 2px-thick walls
            DrawHBar(x + 2, y, w - 4, t);
            DrawHBar(x + 2, y + h - t, w - 4, t);
            DrawVBar(x, y + 2, h - 4, t);
            DrawVBar(x + w - t, y + 2, h - 4, t);
            // Corner pixels
            FillRect(x + 1, y + 1, 2, 2);
            FillRect(x + w - 3, y + 1, 2, 2);
            FillRect(x + 1, y + h - 3, 2, 2);
            FillRect(x + w - 3, y + h - 3, 2, 2);
        }

        public void DrawCornerBrackets(int x, int y, int w, int h, int len)
        {
            DrawHBar(x, y, len, 2); DrawVBar(x, y, len, 2);
            DrawHBar(x + w - len, y, len, 2); DrawVBar(x + w - 2, y, len, 2);
            DrawHBar(x, y + h - 2, len, 2); DrawVBar(x, y + h - len, len, 2);
            DrawHBar(x + w - len, y + h - 2, len, 2); DrawVBar(x + w - 2, y + h - len, len, 2);
        }

        public void DrawSlashBar(int x, int y, int w, int h)
        {
            for (int xx = 0; xx < w; xx++)
                for (int yy = 0; yy < h; yy++)
                    if (((xx + yy) % 7) < 4) SetPixel(x + xx, y + yy);
        }

        public void DrawChevron(int cx, int cy, bool right)
        {
            int dir = right ? -1 : 1;
            for (int i = 0; i <= 8; i++)
            {
                int x = cx + dir * i;
                FillRect(x, cy - i - 1, 3, 2);
                FillRect(x, cy + i, 3, 2);
            }
        }

        public void DrawArrowRight(int x, int cy, int len)
        {
            FillRect(x, cy - 1, len - 5, 3);
            for (int i = 0; i <= 5; i++)
            {
                FillRect(x + len - 7 + i, cy - (5 - i), 2, 2);
                FillRect(x + len - 7 + i, cy + (4 - i), 2, 2);
            }
        }

        public void DrawPlusBold(int cx, int cy)
        {
            FillRect(cx - 3, cy - 1, 7, 2);
            FillRect(cx - 1, cy - 3, 2, 7);
        }

        public void DrawSpeedLinesBold(int x, int cy, bool left)
        {
            int d = left ? 1 : -1;
            for (int i = 0; i < 16; i += 2)
            {
                FillRect(x + d * i, cy - 8 + i / 3, 2, 2);
                FillRect(x + d * i, cy + 7 - i / 3, 2, 2);
            }
        }

        public void DrawBanCircleBold(int cx, int cy, int r)
        {
            for (int y = -r; y <= r; y++)
            {
                for (int x = -r; x <= r; x++)
                {
                    double d = Math.Sqrt(x * x + y * y);
                    if (d >= r - 2.3 && d <= r + 0.4) SetPixel(cx + x, cy + y);
                }
            }
            for (int i = -r + 3; i <= r - 3; i++)
                FillRect(cx + i, cy + i, 2, 2);
        }

        /// <summary>Draws a pixel-art sprite in chunky 2x2 LED pixel blocks so every stroke is >= 2 LEDs wide!</summary>
        public void DrawSprite2x(string[] rows, int ox, int oy)
        {
            for (int r = 0; r < rows.Length; r++)
            {
                string line = rows[r];
                for (int col = 0; col < line.Length; col++)
                {
                    if (line[col] == '#' || line[col] == 'X')
                        FillRect(ox + col * 2, oy + r * 2, 2, 2);
                }
            }
        }

        public void DrawBadgeBox(int x, int y, int w, int h, string text, int fontSize)
        {
            FillRect(x + 2, y, w - 4, h, true);
            FillRect(x, y + 2, w, h - 4, true);
            FillRect(x + 1, y + 1, w - 2, h - 2, true);

            var mask = RasterizeGdiText(text, fontSize, bold: true, "Microsoft YaHei UI", out int tw, out int th);
            int tx = x + Math.Max(2, (w - tw) / 2);
            int ty = y + Math.Max(1, (h - th) / 2);
            for (int py = 0; py < H; py++)
                for (int px = 0; px < W; px++)
                    if (mask[py * W + px] != 0)
                        SetPixel(tx + px, ty + py, on: false);
        }

        public void DrawText(string text, int x, int y, int fontSize, bool bold = true, string fontName = "Microsoft YaHei UI")
        {
            var mask = RasterizeGdiText(text, fontSize, bold, fontName, out _, out _);
            for (int py = 0; py < H; py++)
                for (int px = 0; px < W; px++)
                    if (mask[py * W + px] != 0)
                        SetPixel(x + px, y + py, on: true);
        }

        public void DrawTextCentered(string text, int y, int fontSize, bool bold = true, string fontName = "Microsoft YaHei UI")
        {
            var mask = RasterizeGdiText(text, fontSize, bold, fontName, out int tw, out _);
            int x = Math.Max(2, (UsableW - tw) / 2);
            for (int py = 0; py < H; py++)
                for (int px = 0; px < W; px++)
                    if (mask[py * W + px] != 0)
                        SetPixel(x + px, y + py, on: true);
        }

        public void DrawHollowText(string text, int x, int y, int fontSize, bool bold = true, string fontName = "Microsoft YaHei UI")
        {
            var mask = RasterizeGdiText(text, fontSize, bold, fontName, out _, out _);
            BlitOutlineBold(mask, x, y);
        }

        public void DrawHollowTextCentered(string text, int y, int fontSize, bool bold = true, string fontName = "Microsoft YaHei UI")
        {
            var mask = RasterizeGdiText(text, fontSize, bold, fontName, out int tw, out _);
            int x = Math.Max(2, (UsableW - tw) / 2);
            BlitOutlineBold(mask, x, y);
        }

        private void BlitOutlineBold(byte[] mask, int ox, int oy)
        {
            for (int py = 0; py < H; py++)
            {
                for (int px = 0; px < W; px++)
                {
                    if (mask[py * W + px] != 0) continue;
                    // Bold outer pixel outline (distance <= 1 in Chebyshev neighborhood) so hollow LED glyphs shine vividly
                    bool near = false;
                    for (int dy = -1; dy <= 1 && !near; dy++)
                    {
                        int ny = py + dy;
                        if ((uint)ny >= H) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = px + dx;
                            if ((uint)nx < W && mask[ny * W + nx] != 0) { near = true; break; }
                        }
                    }
                    if (near) SetPixel(ox + px, oy + py, on: true);
                }
            }
        }

        /// <summary>Draws crisp 5x7 LED font with optional 2px horizontal thickening so small dates stay bright on hardware.</summary>
        public void DrawSmall5x7(string text, int x, int y, bool boldX = true)
        {
            foreach (char ch in text.ToUpperInvariant())
            {
                if (!Font5x7.TryGetValue(ch, out var glyph)) glyph = Font5x7[' '];
                for (int r = 0; r < glyph.Length; r++)
                {
                    for (int col = 0; col < glyph[r].Length; col++)
                    {
                        if (glyph[r][col] == '1')
                        {
                            SetPixel(x + col, y + r);
                            if (boldX) SetPixel(x + col + 1, y + r);
                        }
                    }
                }
                x += glyph[0].Length + (boldX ? 2 : 1);
            }
        }
    }

    private static byte[] RasterizeGdiText(string text, int fontSizePx, bool bold, string fontName, out int tightWidth, out int tightHeight)
    {
        // Use AntiAliasGridFit + luminance threshold instead of SingleBitPerPixelGridFit so Chinese glyphs
        // NEVER drop thin strokes or break radicals on the 256x32 pixel matrix!
        using var bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Black);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var font = new Font(fontName, fontSizePx, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
            using var sf = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(text, font, Brushes.White, 0, 0, sf);
        }

        var rect = new Rectangle(0, 0, W, H);
        var bd = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var raw = new byte[W * H * 4];
        Marshal.Copy(bd.Scan0, raw, 0, raw.Length);
        bmp.UnlockBits(bd);

        const byte threshold = 102;
        int minX = W, maxX = -1, minY = H, maxY = -1;
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                if (raw[(y * W + x) * 4 + 2] >= threshold)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        var mask = new byte[W * H];
        if (maxX < minX || maxY < minY)
        {
            tightWidth = 0;
            tightHeight = 0;
            return mask;
        }

        tightWidth = maxX - minX + 1;
        tightHeight = maxY - minY + 1;
        for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
                if (raw[(y * W + x) * 4 + 2] >= threshold)
                    mask[(y - minY) * W + (x - minX)] = 1;

        return mask;
    }

    // ==================== Crisp 5x7 Pixel Font ====================

    private static readonly Dictionary<char, string[]> Font5x7 = new()
    {
        [' '] = ["000", "000", "000", "000", "000", "000", "000"],
        ['!'] = ["11", "11", "11", "11", "00", "11", "11"],
        ['-'] = ["0000", "0000", "0000", "1111", "0000", "0000", "0000"],
        ['.'] = ["00", "00", "00", "00", "00", "11", "11"],
        [':'] = ["00", "11", "11", "00", "11", "11", "00"],
        ['/'] = ["0001", "0001", "0010", "0100", "0100", "1000", "1000"],
        ['0'] = ["01110", "10001", "10011", "10101", "11001", "10001", "01110"],
        ['1'] = ["0010", "0110", "0010", "0010", "0010", "0010", "0111"],
        ['2'] = ["01110", "10001", "00001", "00110", "01000", "10000", "11111"],
        ['3'] = ["11110", "00001", "00001", "01110", "00001", "00001", "11110"],
        ['4'] = ["00010", "00110", "01010", "10010", "11111", "00010", "00010"],
        ['5'] = ["11111", "10000", "11110", "00001", "00001", "10001", "01110"],
        ['6'] = ["01110", "10000", "11110", "10001", "10001", "10001", "01110"],
        ['7'] = ["11111", "00001", "00010", "00100", "01000", "01000", "01000"],
        ['8'] = ["01110", "10001", "10001", "01110", "10001", "10001", "01110"],
        ['9'] = ["01110", "10001", "10001", "01111", "00001", "00010", "11100"],
        ['A'] = ["01110", "10001", "10001", "11111", "10001", "10001", "10001"],
        ['B'] = ["11110", "10001", "10001", "11110", "10001", "10001", "11110"],
        ['C'] = ["01111", "10000", "10000", "10000", "10000", "10000", "01111"],
        ['D'] = ["11110", "10001", "10001", "10001", "10001", "10001", "11110"],
        ['E'] = ["11111", "10000", "10000", "11110", "10000", "10000", "11111"],
        ['F'] = ["11111", "10000", "10000", "11110", "10000", "10000", "10000"],
        ['G'] = ["01111", "10000", "10000", "10011", "10001", "10001", "01111"],
        ['H'] = ["10001", "10001", "10001", "11111", "10001", "10001", "10001"],
        ['I'] = ["111", "010", "010", "010", "010", "010", "111"],
        ['L'] = ["10000", "10000", "10000", "10000", "10000", "10000", "11111"],
        ['M'] = ["10001", "11011", "10101", "10101", "10001", "10001", "10001"],
        ['N'] = ["10001", "11001", "10101", "10011", "10001", "10001", "10001"],
        ['O'] = ["01110", "10001", "10001", "10001", "10001", "10001", "01110"],
        ['P'] = ["11110", "10001", "10001", "11110", "10000", "10000", "10000"],
        ['R'] = ["11110", "10001", "10001", "11110", "10100", "10010", "10001"],
        ['S'] = ["01111", "10000", "10000", "01110", "00001", "00001", "11110"],
        ['T'] = ["11111", "00100", "00100", "00100", "00100", "00100", "00100"],
        ['U'] = ["10001", "10001", "10001", "10001", "10001", "10001", "01110"],
        ['V'] = ["10001", "10001", "10001", "10001", "10001", "01010", "00100"],
        ['W'] = ["10001", "10001", "10001", "10101", "10101", "10101", "01010"],
        ['Y'] = ["10001", "10001", "01010", "00100", "00100", "00100", "00100"],
    };

    // ==================== Chunky 2x-Scaled Retro Pixel-Art Sprites (Every '#' = 2x2 LEDs!) ====================

    private static class Sprites
    {
        public static readonly string[] Star =
        {
            "...#...",
            "...#...",
            "..###..",
            "#######",
            ".#####.",
            "..###..",
            ".##.##.",
            ".#...#."
        };

        public static readonly string[] TableSlam =
        {
            ".....###.....",
            "....#...#....",
            "....#.###....",
            ".....###.....",
            "...##...##...",
            "..#..#.#..#..",
            ".#....#....#.",
            "..#.......#..",
            ".#..#...#..#.",
            "#############",
            ".#.........#.",
            ".#.........#."
        };

        public static readonly string[] CryFace =
        {
            "...#####...",
            ".##.....##.",
            "#.........#",
            "#.##...##.#",
            "#.#.....#.#",
            "#.#.###.#.#",
            "#.#.....#.#",
            ".##.....##.",
            "...#####..."
        };

        public static readonly string[] KneelGuy =
        {
            "....####....",
            "...#.##.#...",
            "....####....",
            "..##....##..",
            ".#........#.",
            ".#..####..#.",
            "....#..#....",
            "...#....#...",
            ".###....###.",
            "#..........#"
        };

        public static readonly string[] HeadsetBear =
        {
            "...########...",
            ".##........##.",
            "#.##########.#",
            "##.#......#.##",
            "##.#.#..#.#.##",
            "##.#......#.##",
            "##.#..##..#.##",
            ".#.#.#..#.#.#.",
            "..##......##..",
            "....######...."
        };

        public static readonly string[] SleepCat =
        {
            ".........................###...",
            "..........................#....",
            ".........................###...",
            "........######......##.........",
            ".....###......###....#.........",
            "...##............##.##.........",
            "..#................#...........",
            ".#...##......##.....#..........",
            ".#...................#.........",
            ".#.......##..........##........",
            "..#.....................###....",
            "...####................#...#...",
            ".......################.....#.."
        };

        public static readonly string[] SweatBrain =
        {
            "...######...",
            ".##......##.",
            "#..#....#..#",
            "#...####...#",
            "#.##....##.#",
            "#..........#",
            "#..#.##.#..#",
            ".##......##.",
            "...######...",
            "..#......#.."
        };

        public static readonly string[] CheerGuy =
        {
            "##........##",
            "##..####..##",
            ".#.#....#.#.",
            ".#.#.##.#.#.",
            "..##....##..",
            "...######...",
            "....#..#....",
            "...#....#..."
        };

        public static readonly string[] Recycle =
        {
            "....####....",
            "...#....#...",
            "..##....##..",
            "............",
            ".#........#.",
            "#..........#",
            "###......###",
            "...######..."
        };

        public static readonly string[] LaptopCat =
        {
            "...#....#...",
            "..##....##..",
            "..########..",
            ".#.#....#.#.",
            ".#...##...#.",
            "############",
            "#..........#",
            "#...####...#",
            "#..........#",
            "############"
        };

        public static readonly string[] GradCap =
        {
            "......##......",
            "....######....",
            "..##########..",
            "##############",
            "..##########.#",
            "....#....#...#",
            "....#....#...#",
            "....######..##"
        };

        public static readonly string[] PeekCat =
        {
            ".##......##.",
            ".###....###.",
            ".##########.",
            ".#........#.",
            ".#.##..##.#.",
            ".#.##..##.#.",
            ".#........#.",
            ".#...##...#.",
            ".#..#..#..#.",
            "############"
        };

        public static readonly string[] CatHead1 =
        {
            ".#........#.",
            "###......###",
            "############",
            "#..........#",
            "#.##....##.#",
            "#.##....##.#",
            "#....##....#",
            ".#..#..#..#.",
            "..########.."
        };

        public static readonly string[] CatHead2 =
        {
            ".#........#.",
            "###......###",
            "############",
            "#..........#",
            "#.###..###.#",
            "#.#.#..#.#.#",
            "#....##....#",
            ".#..####..#.",
            "..########.."
        };

        public static readonly string[] CatHead3 =
        {
            ".#........#.",
            "###......###",
            "############",
            "#..........#",
            "#..#....#..#",
            "#.#.#..#.#.#",
            "#..........#",
            ".#..####..#.",
            "..########.."
        };

        public static readonly string[] CatHead4 =
        {
            ".#........#.",
            "###......###",
            "############",
            "############",
            "##..####..##",
            "##..####..##",
            "####....####",
            ".###.##.###.",
            "..########.."
        };

        public static readonly string[] CatBall =
        {
            "...######...",
            ".##......##.",
            "#..#....#..#",
            "#..........#",
            "#.##....##.#",
            "#....##....#",
            ".#........#.",
            "..########.."
        };

        public static readonly string[] StretchCat =
        {
            "............#.#..",
            "...........#####.",
            ".#........#.##.#.",
            "#.........#....#.",
            "#...#######....#.",
            ".###...........#.",
            "...#...###...###.",
            "..#...#..#..#....",
            ".##..##..####...."
        };

        public static readonly string[] CatPaw =
        {
            "....##.##...",
            "...#.##.#...",
            ".##......##.",
            "#.#......#.#",
            "#..######..#",
            ".#.######.#.",
            ".#........#.",
            ".#........#."
        };

        public static readonly string[] MuyuCat =
        {
            "..#....#....",
            ".###..###...",
            ".########...",
            "#.#....#.#..",
            "#...##...#..",
            ".########...",
            "#...##...###",
            "#..#..#..###",
            "############"
        };

        public static readonly string[] MotoCat =
        {
            "......#.#.....",
            ".....#####....",
            "....#.##.#....",
            "..########....",
            ".#........#...",
            "#.###..###.#..",
            "#.#.#..#.#.#..",
            "###.####.###..",
            "..###..###...."
        };

        public static readonly string[] WaveCat =
        {
            "#...#....#...#",
            "##.###..###.##",
            ".#.########.#.",
            "..#.#....#.#..",
            "..#.##..##.#..",
            "..#........#..",
            "..#...##...#..",
            "...########..."
        };

        public static readonly string[] WarnTri =
        {
            ".....##.....",
            "....#..#....",
            "...#....#...",
            "..#..##..#..",
            "..#..##..#..",
            ".#........#.",
            ".#...##...#.",
            "#..........#",
            "############"
        };

        public static readonly string[] SmugCat =
        {
            ".##......##.",
            "####....####",
            "############",
            "#..........#",
            "#.####.####.",
            "#.####.####.",
            "#..........#",
            "#...####...#",
            ".#..####..#.",
            "..########.."
        };

        public static readonly string[] DogSit =
        {
            ".##..##...",
            "########..",
            "##.##.##..",
            ".######...",
            "..####....",
            ".######...",
            "########..",
            "##.##.##..",
            "###..###.."
        };

        public static readonly string[] DogWalk =
        {
            ".....##..##",
            "....#######",
            "....##.##.#",
            ".##########",
            "###########",
            ".#########.",
            ".##.....##.",
            "##.......##"
        };

        public static readonly string[] DogPaw =
        {
            ".##...##.",
            ".##...##.",
            ".........",
            "#..###..#",
            "#.#####.#",
            "..#####..",
            "...###..."
        };

        public static readonly string[] Heart =
        {
            ".###..###.",
            "##########",
            "##########",
            ".########.",
            "..######..",
            "...####...",
            "....##...."
        };

        public static readonly string[] Bone =
        {
            ".##....##.",
            "####..####",
            ".########.",
            "####..####",
            ".##....##."
        };

        public static readonly string[] PeekDog =
        {
            "...######...",
            ".##......##.",
            "###......###",
            "##.#.##.#.##",
            "##.#....#.##",
            ".#.#.##.#.#.",
            "..#.#..#.#..",
            "############"
        };

        public static readonly string[] DogFace =
        {
            ".##....##.",
            "##########",
            "##......##",
            "#.#....#.#",
            "#........#",
            ".#..##..#.",
            ".#.#..#.#.",
            "..######.."
        };

        public static readonly string[] HappyDog =
        {
            ".##....##.",
            "##########",
            "#........#",
            "#.##..##.#",
            "#........#",
            "#..####..#",
            ".#.#..#.#.",
            "..#.##.#..",
            "...####..."
        };

        public static readonly string[] SmileDog =
        {
            "..########..",
            ".#........#.",
            "#.##....##.#",
            "##..#..#..##",
            "#..........#",
            "#....##....#",
            ".#..#..#..#.",
            "..########.."
        };

        public static readonly string[] KoiFish =
        {
            "...#####.....",
            ".##.....##.#.",
            "#.#.......##.",
            "#.........##.",
            ".#........##.",
            ".##.....##.#.",
            "...#####....."
        };

        public static readonly string[] Drumstick =
        {
            "...#####...",
            ".##.....##.",
            "#.........#",
            "#.........#",
            ".##.....##.",
            "...##.##...",
            ".....##....",
            "......##...",
            ".......###.",
            "........##."
        };

        public static readonly string[] GarlicBird =
        {
            "....##....",
            "...#..#...",
            "..#....#..",
            ".#......#.",
            ".#.#..#.#.",
            ".#.......#",
            ".#......#.",
            "..######..",
            "...#..#..."
        };
    }
}
