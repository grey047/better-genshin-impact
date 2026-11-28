namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 材料的获取途径类型，由提升指南材料行的获取途径文字分类得到。
/// </summary>
public enum CultivationSourceKind
{
    /// <summary>无法分类，列入手动处理。</summary>
    Other,

    /// <summary>世界首领掉落，例如「30级以上守望者·堕天掉落」。</summary>
    Boss,

    /// <summary>普通怪物或精英怪掉落，例如「60级以上愚人众特辖队掉落」。</summary>
    Enemy,

    /// <summary>区域特产采集，文字为「前往采集」。</summary>
    Gather,

    /// <summary>宝石，文字为「冒险之证讨伐页签查看」；第一版不处理。</summary>
    Gem,

    /// <summary>精通秘境或炼武秘境。</summary>
    Domain,

    /// <summary>地脉衍出·启示之花（经验书）。</summary>
    LeyLineExp,

    /// <summary>地脉衍出·藏金之花（摩拉）。</summary>
    LeyLineMora,

    /// <summary>周本挑战奖励，例如「70级以上「博士」挑战奖励」；只提示手动。</summary>
    Weekly
}
