using System.Text.RegularExpressions;
using PixelBar.Driver.Audio;

namespace PixelBar.App.Services;

public enum MusicGenreKind
{
    Pop,
    PopBallad,
    Rock,
    Electronic,
    HipHop,
    Folk,
    Classical,
    Jazz,
    RnB,
    Acg,
    ChineseStyle,
    Soundtrack
}

public sealed record GenreEqSpec(
    MusicGenreKind Kind,
    string DisplayName,
    string ShortTag,
    string AcousticNote,
    EqProfile Profile);

public sealed record SongGenreClassification(
    MusicGenreKind Genre,
    string DisplayName,
    string RawApiGenre,
    string Reason,
    EqProfile EqProfile);

/// <summary>
/// 12 Halo PixelBar acoustic EQ curves tailored per music genre + multi-signal classifier
/// consuming official QQ Music song detail metadata (genre, genreId, language, intro, album, title, artist).
/// </summary>
public static class MusicGenreCatalog
{
    private static readonly Regex CjkRegex = new(@"[\u4E00-\u9FFF]", RegexOptions.Compiled);

    private static readonly Dictionary<MusicGenreKind, GenreEqSpec> Specs = new()
    {
        [MusicGenreKind.Pop] = Make(
            MusicGenreKind.Pop, "现代流行", "流行",
            "均衡弹性低频 + 清澈主唱 + 细腻高频光泽",
            1.5f, 2.5f, 0.5f, -1.5f, 0.0f, 1.0f, 1.8f, 2.2f, 2.0f, 1.5f, -2.5f),

        [MusicGenreKind.PopBallad] = Make(
            MusicGenreKind.PopBallad, "抒情人声", "抒情",
            "削减桌面 250Hz 浑浊，突出人声情感与唇齿气息",
            0.5f, 1.5f, -1.0f, -1.8f, 0.5f, 2.2f, 2.8f, 2.0f, 1.5f, 1.0f, -2.8f),

        [MusicGenreKind.Rock] = Make(
            MusicGenreKind.Rock, "摇滚金属", "摇滚",
            "紧实底鼓冲击 + 电吉他中高频撕裂感 + 清晰镲片",
            2.5f, 3.5f, 1.5f, -2.0f, -1.0f, 1.0f, 2.8f, 3.5f, 2.8f, 1.5f, -3.5f),

        [MusicGenreKind.Electronic] = Make(
            MusicGenreKind.Electronic, "电子舞曲", "电音",
            "深潜超低频 + 澎湃节拍 + 通透合成器高频空气感",
            4.5f, 5.0f, 2.5f, -1.0f, -1.5f, 0.0f, 1.5f, 2.5f, 3.5f, 3.0f, -5.0f),

        [MusicGenreKind.HipHop] = Make(
            MusicGenreKind.HipHop, "说唱嘻哈", "说唱",
            "强劲 808 重低音下潜 + 干脆说唱吐字清晰度",
            5.0f, 5.5f, 2.5f, -1.5f, -0.5f, 1.5f, 2.5f, 2.0f, 1.5f, 1.0f, -5.5f),

        [MusicGenreKind.Folk] = Make(
            MusicGenreKind.Folk, "民谣原声", "民谣",
            "温润木吉他箱体共鸣 + 自然贴耳人声 + 清脆拨弦",
            -0.5f, 0.5f, 0.5f, -1.0f, 0.5f, 1.8f, 2.2f, 2.5f, 2.0f, 1.0f, -2.5f),

        [MusicGenreKind.Classical] = Make(
            MusicGenreKind.Classical, "古典器乐", "古典",
            "宽广自然声场 + 饱满弦乐钢琴基频 + 音乐厅空气感",
            1.5f, 2.0f, 0.5f, -0.5f, 0.0f, 0.5f, 1.0f, 2.0f, 3.0f, 3.5f, -3.5f),

        [MusicGenreKind.Jazz] = Make(
            MusicGenreKind.Jazz, "爵士蓝调", "爵士",
            "醇厚贝斯律动 + 丝滑萨克斯中频 + 柔和细腻镲声",
            1.5f, 2.5f, 1.5f, 0.5f, 0.5f, 1.2f, 1.8f, 1.5f, 2.0f, 1.0f, -2.5f),

        [MusicGenreKind.RnB] = Make(
            MusicGenreKind.RnB, "R&B 律动", "R&B",
            "深沉顺滑低音线条 + 丝滑假音转音 + 通透光泽",
            3.0f, 3.8f, 1.5f, -1.0f, 0.0f, 1.5f, 2.2f, 2.0f, 2.5f, 2.0f, -3.8f),

        [MusicGenreKind.Acg] = Make(
            MusicGenreKind.Acg, "ACG 动漫", "ACG",
            "明快通透女声/燃曲张力 + 紧实快瞬态低频",
            1.5f, 2.5f, 0.5f, -1.5f, 0.0f, 1.5f, 3.0f, 3.2f, 2.8f, 2.0f, -3.2f),

        [MusicGenreKind.ChineseStyle] = Make(
            MusicGenreKind.ChineseStyle, "国风古韵", "国风",
            "清亮古筝琵琶泛音 + 温润竹笛人声 + 轻盈低频",
            0.5f, 1.5f, -0.5f, -1.5f, 0.5f, 2.0f, 2.8f, 3.0f, 2.5f, 2.0f, -3.0f),

        [MusicGenreKind.Soundtrack] = Make(
            MusicGenreKind.Soundtrack, "影视 / Live", "现场",
            "宏大低频氛围 + 立体空间临场感 + 清晰人声定位",
            3.0f, 3.5f, 1.5f, -1.0f, 0.5f, 1.5f, 2.0f, 2.0f, 2.8f, 2.5f, -3.5f),
    };

    public static GenreEqSpec GetSpec(MusicGenreKind kind) => Specs[kind];

    /// <summary>
    /// Classifies a QQ Music track using official QQ Music metadata (genre text, numeric genreId, language, intro)
    /// plus title/artist/album edition cues (Live, DJ/Remix, Piano, Chinese Style, Ballad, etc.).
    /// </summary>
    public static SongGenreClassification Classify(
        string title,
        string artist,
        string album,
        string rawGenre,
        int genreId,
        string language,
        string intro)
    {
        string g = (rawGenre ?? "").Trim();
        string gl = g.ToLowerInvariant();
        string lan = (language ?? "").Trim();
        string titleLow = (title ?? "").ToLowerInvariant();
        string artistLow = (artist ?? "").ToLowerInvariant();
        string albumLow = (album ?? "").ToLowerInvariant();
        string introText = (intro ?? "").Trim();
        string introLow = introText.ToLowerInvariant();
        string combined = $"{titleLow} {artistLow} {albumLow}";

        // 1. Explicit edition overrides in title (DJ/Remix -> Electronic, Live -> Soundtrack/Live, Piano/纯音乐 -> Classical)
        if (ContainsAny(titleLow, "dj版", "dj ", " dj", "(dj", "remix", "edm", "club mix", "电音版", "phonk"))
            return Result(MusicGenreKind.Electronic, g, "电音/Remix 编曲特征");

        if (ContainsAny(titleLow, "纯音乐", "钢琴版", "钢琴曲", "piano ver", "instrumental", "交响", "奏鸣曲", "协奏曲", "小提琴", "大提琴") ||
            lan.Contains("纯音乐", StringComparison.OrdinalIgnoreCase))
            return Result(MusicGenreKind.Classical, g, "纯音乐/器乐特征");

        // 2. Direct authoritative QQ Music official genre string mapping
        if (ContainsAny(gl, "rap", "hip hop", "hip-hop", "hiphop", "trap", "说唱", "嘻哈"))
            return Result(MusicGenreKind.HipHop, g, $"QQ音乐流派：{g}");

        if (ContainsAny(gl, "dance", "electron", "edm", "house", "techno", "trance", "dubstep", "电音", "电子", "舞曲"))
            return Result(MusicGenreKind.Electronic, g, $"QQ音乐流派：{g}");

        if (ContainsAny(gl, "rock", "metal", "punk", "alternative", "grunge", "indie rock", "摇滚", "金属", "朋克", "另类"))
            return Result(MusicGenreKind.Rock, g, $"QQ音乐流派：{g}");

        if (ContainsAny(gl, "folk", "country", "acoustic", "singer/songwriter", "民谣", "乡村", "原声"))
            return Result(MusicGenreKind.Folk, g, $"QQ音乐流派：{g}");

        if (ContainsAny(gl, "classical", "new age", "light music", "easy listening", "instrumental", "world", "古典", "轻音乐", "器乐", "新世纪"))
            return Result(MusicGenreKind.Classical, g, $"QQ音乐流派：{g}");

        if (ContainsAny(gl, "jazz", "blues", "bossanova", "bossa nova", "爵士", "蓝调"))
            return Result(MusicGenreKind.Jazz, g, $"QQ音乐流派：{g}");

        if (ContainsAny(gl, "r&b", "rnb", "soul", "funk", "节奏布鲁斯", "灵魂"))
            return Result(MusicGenreKind.RnB, g, $"QQ音乐流派：{g}");

        if (ContainsAny(gl, "anim", "acg", "anime", "vocaloid", "game", "动漫", "二次元", "游戏"))
            return Result(MusicGenreKind.Acg, g, $"QQ音乐流派：{g}");

        if (ContainsAny(gl, "chinese", "guofeng", "国风", "古风", "中国风", "戏曲", "民乐"))
            return Result(MusicGenreKind.ChineseStyle, g, $"QQ音乐流派：{g}");

        if (ContainsAny(gl, "soundtrack", "ost", "movie", "stage", "影视", "原声", "配乐"))
            return Result(MusicGenreKind.Soundtrack, g, $"QQ音乐流派：{g}");

        // 3. Official QQ Music numeric genreId fallback when genre string is empty
        if (string.IsNullOrEmpty(g))
        {
            MusicGenreKind? fromId = genreId switch
            {
                2 => MusicGenreKind.Classical,
                3 => MusicGenreKind.Jazz,
                4 or 50 => MusicGenreKind.Rock,
                20 or 21 => MusicGenreKind.Electronic,
                23 => MusicGenreKind.Folk,
                34 => MusicGenreKind.HipHop,
                51 => MusicGenreKind.Acg,
                _ => null
            };
            if (fromId.HasValue)
                return Result(fromId.Value, $"ID:{genreId}", "QQ音乐官方分类ID");
        }

        // 4. Smart sub-genre refinement when QQ Music classifies a track broadly as "Pop" (or empty)
        //    Inspect QQ Music's own editorial `intro` + title/artist cues!
        if (ContainsAny(introLow, "pop rock", "摇滚", "英伦摇滚", "硬摇滚", "重金属", "朋克", "乐队", "电吉他"))
            return Result(MusicGenreKind.Rock, g, "流行摇滚 · 乐队编曲");

        if (ContainsAny(introLow, "电音", "电子舞曲", "合成器", "edm", "synth", "future bass", "电子节奏"))
            return Result(MusicGenreKind.Electronic, g, "流行电音融合");

        if (ContainsAny(introLow, "说唱", "嘻哈", "rap", "hip-hop", "hip hop", "trap"))
            return Result(MusicGenreKind.HipHop, g, "流行说唱融合");

        if (ContainsAny(introLow, "中国风", "古风", "国风", "戏腔", "古筝", "琵琶", "二胡", "笛子", "青花", "东风破", "发如雪"))
            return Result(MusicGenreKind.ChineseStyle, g, "国风古韵编曲");

        if (ContainsAny(introLow, "r&b", "节奏布鲁斯", "蓝调", "灵魂乐", "soul", "funk"))
            return Result(MusicGenreKind.RnB, g, "R&B 节奏律动");

        if (ContainsAny(introLow, "民谣", "木吉他", "原声吉他", "弹唱", "乡村音乐"))
            return Result(MusicGenreKind.Folk, g, "原声民谣编曲");

        if (ContainsAny(introLow, "爵士", "jazz", "萨克斯", "bossa"))
            return Result(MusicGenreKind.Jazz, g, "爵士慵懒氛围");

        if (ContainsAny(introLow, "动漫", "动画", "主题曲", "片头曲", "片尾曲", "二次元", "番剧") &&
            (lan.Contains("日", StringComparison.OrdinalIgnoreCase) || ContainsAny(introLow, "动漫", "二次元", "番剧")))
            return Result(MusicGenreKind.Acg, g, "动漫主题曲");

        if (ContainsAny(titleLow, "(live", "（live", "live)", "现场版", "演唱会") ||
            ContainsAny(introLow, "电影主题曲", "影视原声", "插曲", "片尾曲", "原声带"))
            return Result(MusicGenreKind.Soundtrack, g, ContainsAny(titleLow, "live", "现场") ? "Live 现场临场感" : "影视原声氛围");

        if (ContainsAny(introLow, "抒情", "情歌", "慢歌", "钢琴伴奏", "深情", "治愈", "伤感", "ballad") ||
            ContainsAny(combined, "情歌", "抒情", "慢歌", "acoustic", "unplugged"))
            return Result(MusicGenreKind.PopBallad, g, "抒情人声风格");

        // 5. Well-known artist/style cues when intro is empty
        if (ContainsAny(artistLow, "beyond", "五月天", "linkin park", "coldplay", "imagine dragons", "one ok rock", "逃跑计划", "痛仰", "万能青年旅店", "草东没有派对", "黑豹", "许巍", "汪峰"))
            return Result(MusicGenreKind.Rock, g, "摇滚乐队风格");

        if (ContainsAny(artistLow, "赵雷", "陈粒", "房东的猫", "宋冬野", "马頔", "好妹妹", "朴树", "李健", "毛不易", "老狼"))
            return Result(MusicGenreKind.Folk, g, "民谣人声风格");

        if (ContainsAny(artistLow, "周深", "林俊杰", "陈奕迅", "薛之谦", "邓紫棋", "张学友", "王菲", "孙燕姿", "梁静茹", "田馥甄", "林宥嘉", "莫文蔚", "单依纯", "张碧晨"))
            return Result(MusicGenreKind.PopBallad, g, "华语人声流行");

        if (ContainsAny(artistLow, "陶喆", "方大同", "王力宏", "the weeknd", "bruno mars", "frank ocean", "sza", "单依纯", "袁娅维"))
            return Result(MusicGenreKind.RnB, g, "R&B 灵动人声");

        if (ContainsAny(artistLow, "eminem", "kendrick", "drake", "travis scott", "kanye", "gai", "马思唯", "法老", "艾热", "热狗", "顽童"))
            return Result(MusicGenreKind.HipHop, g, "说唱嘻哈风格");

        if (ContainsAny(artistLow, "alan walker", "avicii", "marshmello", "martin garrix", "calvin harris", "daft punk", "kygo", "illenium", "the chainsmokers"))
            return Result(MusicGenreKind.Electronic, g, "电子舞曲风格");

        if (ContainsAny(artistLow, "久石让", "坂本龙一", "理查德", "贝多芬", "莫扎特", "肖邦", "柴可夫斯基", "hans zimmer", "ludovico", "max richter", "郎朗"))
            return Result(MusicGenreKind.Classical, g, "古典/器乐演奏");

        if (ContainsAny(artistLow, "lisa", "yoasobi", "米津玄师", "aimer", "radwimps", "ado", "泽野弘之", "初音未来", "洛天依"))
            return Result(MusicGenreKind.Acg, g, "日系 / ACG 风格");

        if (ContainsAny(artistLow, "许嵩", "银临", "河图", "双笙", "等什么君", "霍尊", "李玉刚"))
            return Result(MusicGenreKind.ChineseStyle, g, "国风古韵风格");

        // Default: CJK Pop -> PopBallad or Pop; Western Pop -> Pop
        if (CjkRegex.IsMatch(title ?? "") && gl.Contains("pop"))
            return Result(MusicGenreKind.Pop, g, $"QQ音乐流派：{g}");

        return Result(MusicGenreKind.Pop, string.IsNullOrEmpty(g) ? "Pop" : g,
            string.IsNullOrEmpty(g) ? "通用流行均衡" : $"QQ音乐流派：{g}");
    }

    private static SongGenreClassification Result(MusicGenreKind kind, string rawGenre, string reason)
    {
        var spec = Specs[kind];
        return new SongGenreClassification(kind, spec.DisplayName, rawGenre, reason, spec.Profile.Clone());
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        if (string.IsNullOrEmpty(haystack)) return false;
        foreach (string n in needles)
            if (haystack.Contains(n, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static GenreEqSpec Make(MusicGenreKind kind, string displayName, string shortTag, string note,
        float b32, float b64, float b125, float b250, float b500,
        float b1k, float b2k, float b4k, float b8k, float b16k, float preamp)
    {
        var profile = new EqProfile
        {
            Name = $"auto-{kind.ToString().ToLowerInvariant()}",
            Description = $"智适应 · {displayName} — {note}",
            Enabled = true,
            LimiterEnabled = true,
            PreampDb = preamp,
            SyncHardwareEq = false,
            Bands = EqProfile.CreateDefaultBands(b32, b64, b125, b250, b500, b1k, b2k, b4k, b8k, b16k)
        };
        return new GenreEqSpec(kind, displayName, shortTag, note, profile);
    }
}
