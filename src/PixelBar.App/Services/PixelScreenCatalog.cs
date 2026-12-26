using System.Globalization;
using PixelBar.Driver.Protocol;

namespace PixelBar.App.Services;

public enum PixelPresetCategory
{
    Clock,
    Game,
    Work,
    Study,
    Cat,
    Dog,
    Meme,
    Custom
}

public sealed record PixelScreenPreset(
    string Id,
    PixelPresetCategory Category,
    string Title,
    string Subtitle,
    bool IsNativeHardwareClock = false,
    bool HasLiveClock = false);

/// <summary>
/// TempoHub-grade personalized pixel-screen catalog (70 WYSIWYG 256x32 designs across 7 visual categories + Custom).
/// Every single bitmap preset renders to a real 256x32 1-bit framebuffer that is BOTH displayed 1:1 on the preview card
/// AND uploaded pixel-for-pixel via HID 0x17 to the physical Halo PixelBar speaker — zero preview/hardware mismatch!
/// </summary>
public static class PixelScreenCatalog
{
    public static readonly (PixelPresetCategory Category, string Label, string Icon)[] Categories =
    {
        (PixelPresetCategory.Clock, "时钟类", "🕒"),
        (PixelPresetCategory.Game,  "游戏类", "🎮"),
        (PixelPresetCategory.Work,  "打工类", "💼"),
        (PixelPresetCategory.Study, "读书类", "📖"),
        (PixelPresetCategory.Cat,   "猫咪类", "🐱"),
        (PixelPresetCategory.Dog,   "狗狗类", "🐶"),
        (PixelPresetCategory.Meme,  "热梗类", "🔥"),
        (PixelPresetCategory.Custom,"自定义", "✨"),
    };

    public static readonly IReadOnlyList<PixelScreenPreset> All = new List<PixelScreenPreset>
    {
        // ==================== 1. 时钟类 (10 款) ====================
        new("clk-native",   PixelPresetCategory.Clock, "原生走秒时钟",   "音箱硬件实时走秒", IsNativeHardwareClock: true, HasLiveClock: true),
        new("clk-bracket",  PixelPresetCategory.Clock, "方括号日历",     "动态日期 + 星期", HasLiveClock: true),
        new("clk-chevron",  PixelPresetCategory.Clock, "双箭头潮流时钟", "每分钟自动刷新", HasLiveClock: true),
        new("clk-jishi",    PixelPresetCategory.Clock, "吉时已到",       "镂空大字 + 实时时钟", HasLiveClock: true),
        new("clk-coord",    PixelPresetCategory.Clock, "当前时空坐标",   "信号条 + 框选时钟", HasLiveClock: true),
        new("clk-look",     PixelPresetCategory.Clock, "看看几点",       "斜杠箭头 + 实时时钟", HasLiveClock: true),
        new("clk-early",    PixelPresetCategory.Clock, "早点完成工作",   "时钟 + 督促标语", HasLiveClock: true),
        new("clk-nothing",  PixelPresetCategory.Clock, "啥都没干就已经", "灵魂拷问大时钟", HasLiveClock: true),
        new("clk-moyu",     PixelPresetCategory.Clock, "摸鱼吉时已到",   "时钟 + HAPPY ALL THE TIME", HasLiveClock: true),
        new("clk-drag",     PixelPresetCategory.Clock, "还拖？收你来了", "拖延症克星时钟", HasLiveClock: true),

        // ==================== 2. 游戏类 (12 款) ====================
        new("game-start",     PixelPresetCategory.Game, "GAME START",      "经典街机双层边框"),
        new("game-firstblood",PixelPresetCategory.Game, "FIRST BLOOD",     "超宽镂空电竞大字"),
        new("game-loading",   PixelPresetCategory.Game, "掌机 LOADING",    "GAME START + 复古掌机"),
        new("game-levelup",   PixelPresetCategory.Game, "LEVEL UP!",       "星光闪烁升级灯牌"),
        new("game-tower",     PixelPresetCategory.Game, "点塔！点塔！",    "拍桌催促像素小人"),
        new("game-404lag",    PixelPresetCategory.Game, "不是我菜是真卡",  "404 哭泣像素小人"),
        new("game-5lose",     PixelPresetCategory.Game, "5连跪",           "连败跪地像素小人"),
        new("game-5v5",       PixelPresetCategory.Game, "上号！上号！",    "5V5 摇人开黑"),
        new("game-party",     PixelPresetCategory.Game, "今晚开黑",        "拍桌召唤队友"),
        new("game-duo",       PixelPresetCategory.Game, "甜蜜双排",        "双人比心像素颜文字"),
        new("game-bear",      PixelPresetCategory.Game, "人菜瘾还大",      "戴耳机小熊"),
        new("game-460ms",     PixelPresetCategory.Game, "460ms 延迟警告",  "三重 460ms 信号框"),

        // ==================== 3. 打工类 (8 款) ====================
        new("work-early",    PixelPresetCategory.Work, "早点完成工作",     "每分钟实时时钟", HasLiveClock: true),
        new("work-drag",     PixelPresetCategory.Work, "还拖？收你来了",   "每分钟实时时钟", HasLiveClock: true),
        new("work-moyu",     PixelPresetCategory.Work, "摸鱼吉时已到",     "每分钟实时时钟", HasLiveClock: true),
        new("work-nothing",  PixelPresetCategory.Work, "啥都没干就已经",   "每分钟实时时钟", HasLiveClock: true),
        new("work-tomorrow", PixelPresetCategory.Work, "明天的事明天再说", "佛系打工座右铭", HasLiveClock: true),
        new("work-missyou",  PixelPresetCategory.Work, "我在工位很想你",   "高反差路牌灯箱"),
        new("work-boss",     PixelPresetCategory.Work, "专坑老板",         "坏笑猫咪打工牌"),
        new("work-offduty",  PixelPresetCategory.Work, "准点下班",         "斜杠进度条 + 实时时钟", HasLiveClock: true),

        // ==================== 4. 读书类 (12 款) ====================
        new("study-learning", PixelPresetCategory.Study, "在学了 在学了",   "趴睡 zZ 小猫"),
        new("study-brain",    PixelPresetCategory.Study, "死脑子 快记啊",   "抓狂冒汗像素脑瓜"),
        new("study-duty",     PixelPresetCategory.Study, "读书是我的本分",  "双拳加油像素小人"),
        new("study-voluntary",PixelPresetCategory.Study, "自愿学习",        "斜杠进度条"),
        new("study-hobby",    PixelPresetCategory.Study, "爱好：学习学习",  "三重反色方块徽章"),
        new("study-princess", PixelPresetCategory.Study, "公主请学习",      "镂空像素艺术字"),
        new("study-prince",   PixelPresetCategory.Study, "少爷请学习",      "镂空像素艺术字"),
        new("study-trash",    PixelPresetCategory.Study, "学术垃圾制造中",  "环保回收像素标志"),
        new("study-shangan",  PixelPresetCategory.Study, "上岸 上岸",       "敲电脑小猫祈福"),
        new("study-nopass",   PixelPresetCategory.Study, "我可以挂 科不能挂","考前保佑宣言"),
        new("study-rest",     PixelPresetCategory.Study, "休 息 中",        "三重反色方格 + 双猫"),
        new("study-master",   PixelPresetCategory.Study, "你终硕",          "学士帽上岸祝福"),

        // ==================== 5. 猫咪类 (10 款) ====================
        new("cat-peek",    PixelPresetCategory.Cat, "暗中观察",         "左侧探头偷看小猫"),
        new("cat-5heads",  PixelPresetCategory.Cat, "五连萌猫头像",     "5 只不同表情猫头"),
        new("cat-pie",     PixelPresetCategory.Cat, "有猫饼",           "左右双圆球猫"),
        new("cat-stretch", PixelPresetCategory.Cat, "五连伸懒腰猫",     "整排伸懒腰像素猫"),
        new("cat-paws",    PixelPresetCategory.Cat, "五连肉垫猫爪",     "整排可爱小猫爪"),
        new("cat-merit",   PixelPresetCategory.Cat, "功德+1",           "敲木鱼像素小猫"),
        new("cat-moto",    PixelPresetCategory.Cat, "猫托车",           "骑摩托飙车小猫"),
        new("cat-loveme",  PixelPresetCategory.Cat, "人 DO YOU LOVE 咪","经典人猫互动梗"),
        new("cat-morning", PixelPresetCategory.Cat, "古德猫宁",         "举爪早安小猫"),
        new("cat-warning", PixelPresetCategory.Cat, "注意坏猫",         "双三角警示牌小猫"),

        // ==================== 6. 狗狗类 (8 款) ====================
        new("dog-lineup",  PixelPresetCategory.Dog, "六连小狗排队",   "6 只像素小狗巡游"),
        new("dog-paws",    PixelPresetCategory.Dog, "梅花狗爪印",     "整排可爱小狗脚印"),
        new("dog-hearts",  PixelPresetCategory.Dog, "爱心探头小狗",   "爱心环绕探头小狗"),
        new("dog-bones",   PixelPresetCategory.Dog, "啃骨头小狗",     "骨头环绕萌犬"),
        new("dog-shiba6",  PixelPresetCategory.Dog, "六连柴犬方框",   "6 格柴犬头像墙"),
        new("dog-silly",   PixelPresetCategory.Dog, "笨蛋小狗",       "大字 + 呆萌狗头"),
        new("dog-happy",   PixelPresetCategory.Dog, "快乐小狗",       "大字 + 吐舌笑脸狗"),
        new("dog-smile",   PixelPresetCategory.Dog, "伸手不打笑脸狗", "大字 + 眯眼笑脸狗"),

        // ==================== 7. 热梗类 (10 款) ====================
        new("meme-rich",     PixelPresetCategory.Meme, "暴富+1",             "敲木鱼招财猫"),
        new("meme-koi",      PixelPresetCategory.Meme, "锦鲤附体",           "左右双锦鲤护体"),
        new("meme-cotton",   PixelPresetCategory.Meme, "惹到我算是踢到棉花", "举手投降小熊"),
        new("meme-strong",   PixelPresetCategory.Meme, "素质不详 遇强则强",  "硬核墨镜小熊"),
        new("meme-nobar",    PixelPresetCategory.Meme, "禁止抬杠",           "双禁止图标警示"),
        new("meme-speechless",PixelPresetCategory.Meme,"我的母语是无语",     "无语像素小鸟"),
        new("meme-chicken",  PixelPresetCategory.Meme, "肚子享受 心里想瘦",  "像素大鸡腿"),
        new("meme-noanxiety",PixelPresetCategory.Meme, "拒绝焦虑",           "醒目大字反焦虑"),
        new("meme-vme50",    PixelPresetCategory.Meme, "V我50",              "疯狂星期四伸爪猫"),
        new("meme-garlic",   PixelPresetCategory.Meme, "蒜鸟 蒜鸟",          "可爱武汉蒜鸟"),
    };

    public static IEnumerable<PixelScreenPreset> ByCategory(PixelPresetCategory category)
        => All.Where(p => p.Category == category);
}
