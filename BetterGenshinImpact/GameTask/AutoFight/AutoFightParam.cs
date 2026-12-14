using BetterGenshinImpact.GameTask.AutoFight.Strategy;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Model;
using BetterGenshinImpact.Service;

namespace BetterGenshinImpact.GameTask.AutoFight;






public class AutoFightParam : BaseTaskParam
{
    /// <summary>
    /// 配置根。参数类可以被脚本和界面直接 new，没有创建方可以传配置，暂时读配置根（见 task-context-removal.md 第 5 节）
    /// </summary>
    private static AllConfig Config => ConfigService.Config!;

    /// <summary>
    /// 自动连招（LLM 行为树）策略的固定名称；该名称不对应任何策略文件，
    /// 命中时由 ComboCombatTaskFactory 路由到 AutoComboRunTask，并复用此名称作为 CombatStrategyPath
    /// </summary>
    public const string ComboStrategyName = "自动连招（实验）";

    public class FightFinishDetectConfig
    {
        public bool FastCheckEnabled = false;
        public string FastCheckParams = "";
        public bool CheckAfterSwitchAvatar = false;
        public string CheckEndDelay = "";
        public string BeforeDetectDelay = "";
        public bool RotateFindEnemyEnabled = false;
        public bool SkipFightEndCheckWhenEnemyVisible = false;
        public double BlockCheckBeforeBattleSeconds = 0;
        public bool PaimonEndCheckEnabled = true;
        public double PaimonEndCheckDelay = 0.075;
    }

    public AutoFightParam(string path, AutoFightConfig autoFightConfig) : base(null)
    {
        CombatStrategyPath = path;
        ApplyConfig(autoFightConfig);
    }

    public FightFinishDetectConfig FinishDetectConfig { get; set; } = new();

    public string CombatStrategyPath { get; set; }

    /// <summary>原生调用方持有的连续挑战队伍会话，不进入用户配置或脚本参数序列化。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    internal Model.CombatTeamSession? TeamSession { get; set; }

    public bool FightFinishDetectEnabled { get; set; } = false;
    public bool PickDropsAfterFightEnabled { get; set; } = true;
    public int PickDropsAfterFightSeconds { get; set; } = 15;
    public bool PickOreAfterFightEnabled { get; set; } = true;
    /// <summary>本任务的拾取接近控制；空值沿用全局配置，显式值来自配置组。</summary>
    public bool? PickupApproachV2Enabled { get; set; }
    /// <summary>本任务的拾取目标过滤；空值沿用全局配置。</summary>
    public bool? PickupTargetFilterEnabled { get; set; }

    /// <summary>
    /// 寻路当前路径点的地图名，战斗中和战后拾取用它做小地图定位、建掉落物地图；不是从寻路进的战斗为空，不建地图
    /// </summary>
    public string? MapName { get; set; }

    /// <summary>寻路当前路径点的地图匹配方法，和 <see cref="MapName"/> 一起使用</summary>
    public string? MapMatchMethod { get; set; }

    /// <summary>寻路这一段路线共用的掉落物地图；为 null 时每场战斗各用各的（仍要有 <see cref="MapName"/>）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    internal DropMap? DropMap { get; set; }
    public int BattleThresholdForLoot { get; set; } = -1;
    public int Timeout { get; set; } = 120;

    public bool KazuhaPickupEnabled = true;
    public string ActionSchedulerByCd = "";
    public string KazuhaPartyName;
    public string OnlyPickEliteDropsMode = "";
    public string GuardianAvatar { get; set; } = string.Empty;
    public bool GuardianCombatSkip { get; set; } = false;
    public bool GuardianAvatarHold = false;
    
    public bool CheckBeforeBurst { get; set; } = false;
    public bool IsFirstCheck { get; set; } = true;    
    public int RotaryFactor { get; set; } = 10;
    public bool BurstEnabled { get; set; } = false;
    
    public bool QinDoublePickUp { get; set; } = false;
    public static bool SwimmingEnabled  { get; set; } = false;
    public bool EnableCombatTargeting { get; set; } = false;
    /// <summary>接敌辅助：命令前提前检查结束、冲刺接近够不着的怪</summary>
    public bool EngagementAssistEnabled { get; set; } = false;
    /// <summary>接敌辅助里负责冲刺接近的角色，逗号分隔；留空表示都不冲刺</summary>
    public string EngagementSprintAvatars { get; set; } = "";
    /// <summary>怪物模型参与接敌判断：没有血条也没有箭头时按模型看到的怪转向（要配了全局的怪物模型路径才生效）</summary>
    public bool EnemyBodyAssistEnabled { get; set; } = false;
    /// <summary>按战斗状态确认结束：由敌人表决定什么时候按 L（只对 JSON 策略生效，要接敌监视在跑）</summary>
    public bool CombatStateFinishEnabled { get; set; } = false;
    /// <summary>边走边打：朝盯住的怪走，够得着就站住打（只对 JSON 策略生效，要接敌监视在跑）</summary>
    public bool CombatMoveEnabled { get; set; } = false;
    /// <summary>接敌辅助里小怪血条长到多少（像素，1080P）算够得着</summary>
    public int EngagementNormalReachLength { get; set; } = 60;
    /// <summary>战斗中连续多少秒看不到自己的角色就回正镜头（秒）</summary>
    public double CameraResetMissingSeconds { get; set; } = 6;
    /// <summary>
    /// 战后拾取中又看到敌人（箭头、血条）时停下拾取，战斗任务以 <see cref="FightPickupHelper.EnemyAfterPickupReason"/> 结束，由调用方再打一轮。
    /// 只有寻路的战斗点会打开（它会回到战斗），其余调用方保持原样拾取到底
    /// </summary>
    public bool StopPickupOnEnemy { get; set; } = false;
    public int TargetingDetectionInterval { get; set; } = 50;
    public bool DrawRecognitionResults { get; set; } = true;
    public double LockLostWaitTime { get; set; } = 0.5;
    public DamageNumberRecognitionMode DamageNumberRecognitionMode { get; set; } = DamageNumberRecognitionMode.Color;

    /// <summary>
    /// 基于经验值判断是否执行战后拾取
    /// </summary>
    public bool ExpBasedPickupEnabled { get; set; } = false;

    /// <summary>
    /// 公共无参构造：使用全局自动战斗配置中的策略和设置，行为与 <c>AutoFightParam((string?)null)</c> 完全一致。
    /// 供参数 JSON 反序列化、独立任务合同的 new() 约束，以及脚本和 C# 中的 <c>new AutoFightParam()</c> / 对象初始化器使用。
    /// </summary>
    public AutoFightParam() : this((string?)null)
    {
    }

    public AutoFightParam(string? strategyName = null) : base(null)
    {
        SetCombatStrategyPath(strategyName);
        SetDefault();
    }

    /// <summary>  
    /// 设置战斗策略路径
    /// </summary>  
    /// <param name="strategyName">策略名称</param>  
    public void SetCombatStrategyPath(string? strategyName = null)
    {
        if (string.IsNullOrEmpty(strategyName))
        {
            strategyName = Config.AutoFightConfig.StrategyName;
        }

        CombatStrategyPath = CombatStrategyResolver.Parse(strategyName).Path;
    }

    /// <summary>
    /// 解析策略文件路径，优先检测 .json，未命中则回退 .txt；同时支持自动选择、连招和键鼠录制。
    /// </summary>
    /// <param name="strategyName">策略名称、规范引用值或绝对路径。</param>
    /// <returns>完整路径及类型标识（json / txt / combo / keymouse）。</returns>
    public static (string path, string type) ResolveStrategyPath(string strategyName)
    {
        var strategy = CombatStrategyResolver.Parse(strategyName);
        return (strategy.Path, strategy.Kind switch
        {
            CombatStrategyKind.Json => "json",
            CombatStrategyKind.Combo => "combo",
            CombatStrategyKind.KeyMouse => "keymouse",
            _ => "txt",
        });
    }

    public void SetDefault()
    {
        ApplyConfig(Config.AutoFightConfig);
    }

    private void ApplyConfig(AutoFightConfig autoFightConfig)
    {
        Timeout = autoFightConfig.Timeout;
        FightFinishDetectEnabled = autoFightConfig.FightFinishDetectEnabled;
        PickDropsAfterFightEnabled = autoFightConfig.PickDropsAfterFightEnabled;
        PickDropsAfterFightSeconds = autoFightConfig.PickDropsAfterFightSeconds;
        PickOreAfterFightEnabled = autoFightConfig.PickOreAfterFightEnabled;
        PickupApproachV2Enabled = autoFightConfig.PickupApproachV2Enabled;
        PickupTargetFilterEnabled = autoFightConfig.PickupTargetFilterEnabled;
        KazuhaPickupEnabled = autoFightConfig.KazuhaPickupEnabled;
        ActionSchedulerByCd = autoFightConfig.ActionSchedulerByCd;

        FinishDetectConfig.FastCheckEnabled = autoFightConfig.FinishDetectConfig.FastCheckEnabled;
        FinishDetectConfig.FastCheckParams = autoFightConfig.FinishDetectConfig.FastCheckParams;
        FinishDetectConfig.CheckAfterSwitchAvatar = autoFightConfig.FinishDetectConfig.CheckAfterSwitchAvatar;
        FinishDetectConfig.CheckEndDelay = autoFightConfig.FinishDetectConfig.CheckEndDelay;
        FinishDetectConfig.BeforeDetectDelay = autoFightConfig.FinishDetectConfig.BeforeDetectDelay;
        FinishDetectConfig.RotateFindEnemyEnabled = autoFightConfig.FinishDetectConfig.RotateFindEnemyEnabled;
        FinishDetectConfig.SkipFightEndCheckWhenEnemyVisible = autoFightConfig.FinishDetectConfig.SkipFightEndCheckWhenEnemyVisible;
        FinishDetectConfig.BlockCheckBeforeBattleSeconds = autoFightConfig.FinishDetectConfig.BlockCheckBeforeBattleSeconds;
        FinishDetectConfig.PaimonEndCheckEnabled = autoFightConfig.FinishDetectConfig.PaimonEndCheckEnabled;
        FinishDetectConfig.PaimonEndCheckDelay = autoFightConfig.FinishDetectConfig.PaimonEndCheckDelay;

        KazuhaPartyName = autoFightConfig.KazuhaPartyName;
        OnlyPickEliteDropsMode = autoFightConfig.OnlyPickEliteDropsMode;
        BattleThresholdForLoot = autoFightConfig.BattleThresholdForLoot ?? BattleThresholdForLoot;

        GuardianAvatar = autoFightConfig.GuardianAvatar;
        GuardianCombatSkip = autoFightConfig.GuardianCombatSkip;
        GuardianAvatarHold = autoFightConfig.GuardianAvatarHold;
        BurstEnabled = autoFightConfig.BurstEnabled;
        CheckBeforeBurst = autoFightConfig.FinishDetectConfig.CheckBeforeBurst;
        IsFirstCheck = autoFightConfig.FinishDetectConfig.IsFirstCheck;
        RotaryFactor = autoFightConfig.FinishDetectConfig.RotaryFactor;
        SwimmingEnabled = autoFightConfig.SwimmingEnabled;
        QinDoublePickUp = autoFightConfig.QinDoublePickUp;
        EnableCombatTargeting = autoFightConfig.EnableCombatTargeting;
        EngagementAssistEnabled = autoFightConfig.EngagementAssistEnabled;
        EngagementSprintAvatars = autoFightConfig.EngagementSprintAvatars ?? "";
        EnemyBodyAssistEnabled = autoFightConfig.EnemyBodyAssistEnabled;
        CombatStateFinishEnabled = autoFightConfig.CombatStateFinishEnabled;
        CombatMoveEnabled = autoFightConfig.CombatMoveEnabled;
        EngagementNormalReachLength = autoFightConfig.EngagementNormalReachLength;
        CameraResetMissingSeconds = autoFightConfig.CameraResetMissingSeconds;
        TargetingDetectionInterval = autoFightConfig.TargetingDetectionInterval;
        DrawRecognitionResults = autoFightConfig.DrawRecognitionResults;
        LockLostWaitTime = autoFightConfig.LockLostWaitTime;
        DamageNumberRecognitionMode = autoFightConfig.DamageNumberRecognitionMode;
        ExpBasedPickupEnabled = autoFightConfig.ExpBasedPickupEnabled;
    }
}
