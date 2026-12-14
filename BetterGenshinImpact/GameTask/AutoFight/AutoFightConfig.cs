using CommunityToolkit.Mvvm.ComponentModel;
using System;

namespace BetterGenshinImpact.GameTask.AutoFight;





/// <summary>
/// 自动战斗配置
/// </summary>
[Serializable]
public partial class AutoFightConfig : ObservableObject
{
    [ObservableProperty] private string _strategyName = "根据队伍自动选择";

    /// <summary>
    /// 英文逗号分割 强制指定队伍角色
    /// </summary>
    [ObservableProperty] private string _teamNames = "";

    /// <summary>
    /// 检测战斗结束
    /// </summary>
    [ObservableProperty]
    private bool _fightFinishDetectEnabled = true;
    /// <summary>
    /// 根据技能CD优化出招人员
    /// 根据填入人或人和cd，来决定当此人元素战技cd未结束时，跳过此人出招，来优化战斗流程，可填入人名或人名数字（用逗号分隔），
    /// 多种用分号分隔，例如:白术;钟离,12;，如果人名，则用内置cd检查，如果是人名和数字，则把数字当做出招cd(秒)。
    /// </summary>
    [ObservableProperty] private string _actionSchedulerByCd = "";
    /// <summary>
    /// 只拾取精英掉落
    /// Closed ：关闭功能
    /// AllowAutoPickupForNonElite: 非精英允许自动拾取：战斗过程中掉落脚下的可以自动拾取，但不会执行万叶拾取和拾取配置逻辑。
    /// DisableAutoPickupForNonElite: 非精英关闭拾取：战斗过程中掉落到脚下的也不会自动拾取。
    /// </summary>
    [ObservableProperty] private string _onlyPickEliteDropsMode = "Closed";
    [Serializable]
    public partial class FightFinishDetectConfig : ObservableObject
    {
        /// <summary>
        /// 快速检查战斗结束（默认关闭）：完成一轮动作后，如果满足条件，则触发一次战斗结束检查。
        /// </summary>
        [ObservableProperty]
        private bool _fastCheckEnabled = false;
        
        /// <summary>
        /// 旋转寻找敌人位置
        /// </summary>
        [ObservableProperty]
        private bool _rotateFindEnemyEnabled = false;
        
        /// <summary>
        /// 快速检查战斗结束的参数，填写数字（秒）时距离上次检查超过该时间则触发检查，填写人名时对应角色动作后触发检查。多项时使用分号分隔，格式如5或5;白术;
        /// </summary>
        [ObservableProperty]
        private string _fastCheckParams = "";
        
        /// <summary>
        /// 切人后再执行战斗结束检查：将触发战斗结束检查的时机调整为切人后，无需等待上一个动作后摇。目前仅 JSON 策略下生效。
        /// </summary>
        [ObservableProperty]
        private bool _checkAfterSwitchAvatar = false;
        
        /// <summary>
        /// 触发战斗结束检查时，先等待该延时以确保角色动作后摇结束。也可为角色单独指定延时，格式如0.4或0.4;钟离,1.5
        /// </summary>
        [ObservableProperty]
        private string _checkEndDelay = "0.4;钟离,1.4;";

        /// <summary>
        /// 按下切换队伍后去检查屏幕色块的延时，默认为0.45秒。若出现无法结束战斗可以适当提高这个值，比如0.75。但不要太大，确保这个延时不会真的把队伍配置界面切出来。
        /// </summary>
        [ObservableProperty]
        private string _beforeDetectDelay = "0.4";
        
        /// <summary>
        /// 旋转寻找敌人位置的旋转因子，默认为12（范围1-13），越大越快。
        /// </summary>
        [ObservableProperty]
        private int _rotaryFactor = 12;
        
        /// <summary>
        /// 是否是第一次检查和面敌。
        /// </summary>
        [ObservableProperty]
        private bool _isFirstCheck = false;
        
        /// <summary>
        /// 是有元素爆发前检查战斗结束
        /// </summary>
        [ObservableProperty]
        private bool _checkBeforeBurst = false;

        /// <summary>
        /// 敌人可见时跳过战斗结束检查：检测到敌人血条时跳过战斗结束检查。与旋转寻找敌人位置互斥。
        /// </summary>
        [ObservableProperty]
        private bool _skipFightEndCheckWhenEnemyVisible = false;

        /// <summary>
        /// 开战后一段时间阻断战斗结束检查（秒）：默认0不阻断；大于0时，开战后该时间内的战斗结束检查直接视为战斗未结束。
        /// </summary>
        [ObservableProperty]
        private double _blockCheckBeforeBattleSeconds = 0;

        /// <summary>
        /// 派蒙辅助检测：按L后当派蒙头像可见时提前跳出战斗结束检测
        /// </summary>
        [ObservableProperty]
        private bool _paimonEndCheckEnabled = false;

        /// <summary>
        /// 派蒙辅助检测延时（秒），默认为0.2秒
        /// </summary>
        [ObservableProperty]
        private double _paimonEndCheckDelay = 0.2;

        /// <summary>
        /// 与"敌人可见时跳过战斗结束检查"互斥：开启旋转寻找敌人时关闭跳过检查，
        /// 避免跳过分支不清零旋转计数导致战斗被误判结束。
        /// </summary>
        partial void OnRotateFindEnemyEnabledChanged(bool value)
        {
            if (value) SkipFightEndCheckWhenEnemyVisible = false;
        }

        /// <summary>
        /// 与"旋转寻找敌人位置"互斥：开启跳过战斗结束检查时关闭旋转寻找敌人。
        /// </summary>
        partial void OnSkipFightEndCheckWhenEnemyVisibleChanged(bool value)
        {
            if (value) RotateFindEnemyEnabled = false;
        }
    }
    /// <summary>
    /// 战斗结束相关配置
    /// </summary>   
    [ObservableProperty]
    private FightFinishDetectConfig _finishDetectConfig = new();
    
    /// <summary>
    /// 战斗结束后光柱扫描掉落物
    /// </summary>
    [ObservableProperty]
    private bool _pickDropsAfterFightEnabled = true;

    /// <summary>
    /// 战斗结束后光柱扫描掉落物的持续秒数
    /// </summary>
    [ObservableProperty]
    private int _pickDropsAfterFightSeconds = 15;

    /// <summary>战后扫描是否包含矿物；默认保留历史行为，材料采集可关闭。</summary>
    [ObservableProperty] private bool _pickOreAfterFightEnabled = true;

    /// <summary>光柱扫描的候选过滤（屏蔽 HUD 图标、drops 光柱形状、连续帧确认优先）；关闭后回到只按类别过滤的旧行为。</summary>
    [ObservableProperty] private bool _pickupTargetFilterEnabled = true;

    /// <summary>
    /// 光柱扫描使用新接近逻辑（跟踪同一目标、对准正中跑过去、F 提示停步、局部找回、转一圈无目标提前结束）。
    /// 2026-12-11 起默认开启：实测明显好于旧扫描控制（旧控制同时按左右和前后斜着走，路线呈 Z 字形）；关闭后回到旧扫描控制。
    /// </summary>
    [ObservableProperty] private bool _pickupApproachV2Enabled = true;

    /// <summary>
    /// 路上顺手捡（2026-12-13，默认开启）：打过怪以后走路线时，看到 10 米以内有掉落物就停下捡了再回到路线上，单次最多 6 秒。
    /// 只在配了掉落物模型（<see cref="PickupDropModelPath"/>）、开了战后扫描时有效；采集、挖矿等没打过怪的路线不受影响
    /// </summary>
    [ObservableProperty] private bool _pickupOnTheWayEnabled = true;

    /// <summary>
    /// 战后拾取用的掉落物模型（实验，ONNX 文件路径，类别与自带的世界物体检测模型相同）。留空表示用自带模型；相对路径按程序目录解析。
    /// 只在不追踪矿物的战后拾取里用：采矿、开箱和战斗中的识别照旧用自带模型（新模型的矿物和宝箱还没验证过）。
    /// 配了以后，新接近逻辑在整张画面没有目标时还会切块再看一遍（见 PickupZoom），自带模型不切块（2026-12-12）
    /// </summary>
    [ObservableProperty] private string _pickupDropModelPath = "";

    /// <summary>
    /// 拾取战斗人次阈值,当战斗人次小于一定次数，就结束战斗情况下，不触发拾取掉落物和万叶拾取后拾取，只有不小于2时才生效。
    /// </summary>
    [ObservableProperty]
    private int? _battleThresholdForLoot;

    /// <summary>
    /// 战斗结束后，如果存在枫原万叶，则使用该角色捡材料
    /// </summary>
    [ObservableProperty]
    private bool _kazuhaPickupEnabled = true;
    
    [ObservableProperty]
    private bool _qinDoublePickUp = false;
    
    [ObservableProperty]
    private string _guardianAvatar = string.Empty;
    
    [ObservableProperty]
    private bool _guardianCombatSkip = false;
    
    [ObservableProperty]
    private bool _guardianAvatarHold = false;
    
    [ObservableProperty]
    private bool _burstEnabled = false;
    
    /// <summary>
    /// 战斗结束后，如果不存在万叶，则切换至存在万叶的队伍（基于开启万叶拾取情况下）
    /// </summary>
    [ObservableProperty]
    private string _kazuhaPartyName = "";
    
    [ObservableProperty]
    private bool _swimmingEnabled = true;

    /// <summary>
    /// 基于经验值判断是否执行战后拾取（检测到精英怪经验值图标时才拾取）
    /// </summary>
    [ObservableProperty]
    private bool _expBasedPickupEnabled = false;

    /// <summary>
    /// 战斗超时，单位秒
    /// </summary>
    [ObservableProperty]
    private int _timeout = 120;

    /// <summary>
    /// 战斗中持续索敌：战斗过程中情况允许时持续尝试面朝敌人。新战斗方式的镜头由它负责，和下面几项一起用（2026-12-12 起默认开启：用户实测比老的好太多，定为默认）
    /// </summary>
    [ObservableProperty]
    private bool _enableCombatTargeting = true;

    /// <summary>
    /// 接敌辅助：每条攻击类命令前按画面判断，怪打完了提前检查战斗结束，
    /// 怪在远处够不着时转向并冲刺过去（见 Docs/design/auto-fight-engagement.md 步骤 3）。2026-12-12 起默认开启：用户实测比老的好太多，定为默认
    /// </summary>
    [ObservableProperty]
    private bool _engagementAssistEnabled = true;

    /// <summary>
    /// 接敌辅助里负责冲刺接近的角色，逗号分隔，例如"薇斯纳,钟离"。只有这些角色在场时才冲刺接近够不着的怪，
    /// 不一定是主C（如钟离冲刺带着召唤物走）；留空表示都不冲刺，approach 指令照旧（2026-11-29 用户决定）
    /// </summary>
    [ObservableProperty]
    private string _engagementSprintAvatars = "";

    /// <summary>
    /// 怪物/玩家身体框检测模型（实验，ONNX 文件路径，类别 enemy / player）。留空表示不用；相对路径按程序目录解析。
    /// 战斗诊断开着时接敌监视每帧多跑一次，把框写进诊断记录（影子记录，2026-12-08 用户决定先这样接入）；
    /// 是否参与接敌判断由 <see cref="EnemyBodyAssistEnabled"/> 决定
    /// </summary>
    [ObservableProperty]
    private string _enemyBodyModelPath = "";

    /// <summary>
    /// 怪物模型参与接敌判断（要配了 <see cref="EnemyBodyModelPath"/> 才生效）：既没有可用血条也没有箭头时，
    /// 持续索敌按模型看到的怪转向（精英怪靠近时血条在画面顶部被滤掉的情况）。模型框分不出远近，不冲过去，也不拦"已结束"。
    /// 关掉即回到只做影子记录（2026-12-08 用户同意，在至冬实测）。2026-12-12 起默认开启：用户实测比老的好太多，定为默认
    /// </summary>
    [ObservableProperty]
    private bool _enemyBodyAssistEnabled = true;

    /// <summary>
    /// 按战斗状态确认结束（要开了接敌诊断或接敌辅助才生效，只对 JSON 策略生效）：
    /// 不再按"快速检查参数"的间隔按 L，改由敌人表判断——已仇恨的怪都没了、安静 1 秒才按一次 L 确认；开打 3 秒什么都没看到也按一次；
    /// 游戏说还在战斗就隔 3、6、12 秒再问。接敌辅助的"提前检查结束"同时停用（v5 设计第 2 步，2026-12-11）。2026-12-12 起默认开启：用户实测比老的好太多，定为默认
    /// </summary>
    [ObservableProperty]
    private bool _combatStateFinishEnabled = true;

    /// <summary>
    /// 边走边打（要开了接敌辅助或接敌诊断才生效，目前只对 JSON 策略生效）：和策略命令同时跑，
    /// 朝盯住的怪按住前进走，画面里有已仇恨的怪够得着就站住打；冲刺接近的角色在怪明显很远时冲一下。法器、弓角色先不走近。
    /// 打开后接敌辅助不再冲刺接近和贴身，approach、stick 指令不再移动（v5 设计第 3 步，2026-12-11）。关着时只把判断写进 combat-debug。
    /// 2026-12-12 起默认开启：用户实测比老的好太多，定为默认
    /// </summary>
    [ObservableProperty]
    private bool _combatMoveEnabled = true;

    /// <summary>
    /// 接敌辅助里小怪血条长到多少（像素，按 1080P）算够得着，默认 60：2026-11-29 按贴脸的蕈兽定的下限。
    /// 远程人形怪站在远处时血条也有 60～89，会被当成够得着、不去接近（2026-12-08 至冬锄地），这类路线可按计划分组调到 90；
    /// 调大后贴脸的蕈兽也会被当成够不着，冲刺角色会往前多冲 1～3 秒
    /// </summary>
    [ObservableProperty]
    private int _engagementNormalReachLength = 60;

    /// <summary>
    /// 战斗中连续多少秒看不到自己的角色（多半是镜头被墙、横梁挡住）就按中键回正镜头，默认 6 秒，最小 1 秒。
    /// 放大招等独占操作、不在主界面的时间不计入。要怪物/玩家模型在跑才生效（开了接敌诊断或"怪物模型参与接敌判断"）。
    /// 2026-12-09 由 3 秒改为 6 秒：日常里重特效、大体型怪挡住角色一般 4～5 秒就过去，回正也没用
    /// </summary>
    [ObservableProperty]
    private double _cameraResetMissingSeconds = 6;

    /// <summary>
    /// 脱锁等待时间（秒）：敌人不可见时等待一定时间后开始旋转索敌
    /// </summary>
    [ObservableProperty]
    private double _lockLostWaitTime = 0.5;

    /// <summary>
    /// 索敌识别间隔（毫秒）
    /// </summary>
    [ObservableProperty]
    private int _targetingDetectionInterval = 50;

    /// <summary>
    /// 伤害数字识别模式
    /// </summary>
    [ObservableProperty]
    private DamageNumberRecognitionMode _damageNumberRecognitionMode = DamageNumberRecognitionMode.Color;

    /// <summary>
    /// 绘制识别结果位置：在遮罩窗口上显示血条、伤害数字等识别结果的边框
    /// </summary>
    [ObservableProperty]
    private bool _drawRecognitionResults = true;

}

/// <summary>
/// 伤害数字识别模式
/// </summary>
public enum DamageNumberRecognitionMode
{
    Disabled,
    Ocr,
    Color
}
