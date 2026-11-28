using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 提升指南角色页在 1920×1080 画面下的坐标。数值取自 2026-11-26 的实测截图
/// （E:\DevCaches\BetterGI\guide-captures-20261126）。
/// </summary>
public static class CultivationGuideLayout
{
    /// <summary>右侧材料列表可见区域的上边界（页签下方）。</summary>
    public const int ListTop = 295;

    /// <summary>右侧材料列表可见区域的下边界。</summary>
    public const int ListBottom = 1035;

    /// <summary>
    /// 判断材料图标用的探测列左边界：只看材料图标最右边几像素的底色。
    /// 物品图案很少画到这里（离线实测：空羽蛾翅膀、深渊法师水晶等明亮图案会让更宽的探测列漏行），
    /// 天赋圆形图标和武器图标也到不了这里。
    /// </summary>
    public const int IconProbeLeft = 783;

    /// <summary>判断材料图标用的探测列右边界。</summary>
    public const int IconProbeRight = 788;

    /// <summary>材料图标左边界。</summary>
    public const int IconLeft = 706;

    /// <summary>材料图标右边界（不含）。</summary>
    public const int IconRight = 791;

    /// <summary>完整图标的最小高度，矮于它的是被列表边缘截断的行。</summary>
    public const int IconMinHeight = 76;

    /// <summary>完整图标的最大高度。</summary>
    public const int IconMaxHeight = 98;

    /// <summary>图标底部数字条的高度。</summary>
    public const int BadgeHeight = 22;

    /// <summary>行内文字区域左边界（获取途径和消耗行从约 816 开始）。</summary>
    public const int TextLeft = 800;

    /// <summary>行内文字区域右边界（右侧是定位按钮）。</summary>
    public const int TextRight = 1740;

    /// <summary>小节标题（天赋名、武器名）左边界附近的范围下限。</summary>
    public const int SectionLeftMin = 770;

    /// <summary>小节标题左边界附近的范围上限。</summary>
    public const int SectionLeftMax = 800;

    /// <summary>右侧面板的 OCR 区域。</summary>
    public static readonly Rect Panel = new(640, 290, 1220, 750);

    /// <summary>标题区域：角色名与「培养中 / 加入培养计划」。</summary>
    public static readonly Rect Title = new(760, 100, 1100, 70);

    /// <summary>左侧头像格区域。</summary>
    public static readonly Rect Grid = new(40, 90, 560, 900);

    /// <summary>秘境提升指南页右下角「提升指南」按钮所在区域。</summary>
    public static readonly Rect GuideButton = new(1340, 800, 400, 110);

    /// <summary>冒险之证左侧栏，用于点击「秘境」。</summary>
    public static readonly Rect HandbookTabs = new(190, 200, 190, 650);

    /// <summary>秘境页左侧列表，用于点击「提升指南」。</summary>
    public static readonly Rect DomainList = new(380, 180, 380, 160);

    /// <summary>滚动材料列表时鼠标停放的位置。</summary>
    public static readonly Point ListScrollPoint = new(1250, 700);

    /// <summary>滚动之后鼠标挪开的位置：列表下方的空白处，不会让任何一行处于悬停高亮。</summary>
    public static readonly Point MouseRestPoint = new(1000, 1062);

    /// <summary>滚动头像格时鼠标停放的位置。</summary>
    public static readonly Point GridScrollPoint = new(320, 600);

    /// <summary>从培养计划小图标模板左上角到头像中心的偏移：图标在头像右下角，点击时往左上回到头像中心。</summary>
    public static readonly Point MarkToCardCenter = new(-34, -17);

    /// <summary>
    /// 页签的点击位置。
    /// </summary>
    /// <param name="tab">页签。</param>
    /// <returns>1080P 坐标。</returns>
    public static Point TabCenter(CultivationTab tab) => tab switch
    {
        CultivationTab.Level => new Point(815, 263),
        CultivationTab.Weapon => new Point(1110, 263),
        _ => new Point(1705, 263)
    };

    /// <summary>
    /// 页签左侧状态图标的采样位置：红色表示有缺，绿色对勾表示已完成。
    /// </summary>
    /// <param name="tab">页签。</param>
    /// <returns>1080P 坐标。</returns>
    public static Point TabIcon(CultivationTab tab) => tab switch
    {
        CultivationTab.Level => new Point(745, 263),
        CultivationTab.Weapon => new Point(1068, 263),
        _ => new Point(1638, 263)
    };
}
