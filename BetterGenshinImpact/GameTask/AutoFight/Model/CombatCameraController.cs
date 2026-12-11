using System;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 战斗中镜头要做的调整
/// </summary>
public enum CombatCameraAction
{
    /// <summary>不动</summary>
    None,

    /// <summary>抬高镜头（鼠标往下移）：镜头沉到低处、贴近角色了</summary>
    Raise,

    /// <summary>按中键回正镜头：连续几秒看不到角色，多半是镜头被墙、横梁挡住了</summary>
    Reset,
}

/// <summary>
/// 一次镜头调整
/// </summary>
/// <param name="Action">动作</param>
/// <param name="Counts">抬高镜头时鼠标往下移的计数（乘 DPI 前），其余为 0</param>
/// <param name="Reason">原因，写日志用</param>
public readonly record struct CombatCameraDecision(CombatCameraAction Action, int Counts, string Reason);

/// <summary>
/// 战斗中镜头控制的参数。玩家框高度的分布来自 2026-12-08 的统计（v7 玩家框，1080P）：
/// 用户自己玩时中位 290、p90 393；BGI 锄地时中位 400、p90 753，三成以上的帧镜头很近
/// </summary>
public sealed record CombatCameraOptions
{
    /// <summary>玩家框高于此值（像素）算镜头太近，要抬高（用户自己玩时 p90 为 393）</summary>
    public int TooCloseHeight { get; init; } = 420;

    /// <summary>玩家框下沿不低于此值（像素）也算太近：角色脚已经出了画面</summary>
    public int BottomEdge { get; init; } = 1070;

    /// <summary>抬高镜头的目标玩家框高度（像素），每次按和它的差算步长</summary>
    public int TargetHeight { get; init; } = 320;

    /// <summary>每差 1 像素往下移多少鼠标计数。没有标定过，取小值，靠闭环一步步收</summary>
    public double CountsPerPixel { get; init; } = 0.8;

    /// <summary>每次抬高最少移多少计数</summary>
    public int MinStep { get; init; } = 40;

    /// <summary>每次抬高最多移多少计数</summary>
    public int MaxStep { get; init; } = 160;

    /// <summary>
    /// 一段"镜头太近"里累计最多往下移多少计数；到了还是很近，多半是身后有墙把镜头挤近了，抬高也没用，不再动。
    /// 拾取把镜头抬到看脚边用 600，这里留得少一些，不让视野变成俯视
    /// </summary>
    public int MaxPush { get; init; } = 480;

    /// <summary>抬高以后至少等这么久（秒）再看效果：监视器一帧约 0.4 秒，截图早于判断结果</summary>
    public double SettleSeconds { get; init; } = 0.6;

    /// <summary>
    /// 连续这么多秒看不到角色（模型在跑却没框到玩家），就按中键回正镜头；放大招等索敌暂停的时间不计入（见 <see cref="CombatCameraController.Hold"/>）。
    /// 实际取自战斗配置的"看不到角色多久回正镜头"，默认 6 秒：2026-12-09 日常里重特效、大体型怪挡住角色一般 4～5 秒就过去，回正也没用；
    /// 真正要回正的是镜头卡在横梁后面那种（至冬，约 20 秒）
    /// </summary>
    public double MissingResetSeconds { get; init; } = 6;

    /// <summary>两次回正之间至少隔多少秒；回正后还看不到角色，交给找怪去挪位置</summary>
    public double ResetCooldownSeconds { get; init; } = 8;

    /// <summary>识别结果比当前时间旧这么多秒以上就不用</summary>
    public double MaxStateAge { get; init; } = 1.0;

    /// <summary>
    /// 离开大招动画等非主界面画面后，再等这么多秒才按玩家框判断：动画结束时镜头还在拉回原位。
    /// 2026-12-08 23:39 至冬实跑：钟离大招动画里玩家框 667 触发了抬高，神子大招动画 3 秒看不到角色触发了回正
    /// </summary>
    public double CutsceneSettleSeconds { get; init; } = 1.0;
}

/// <summary>
/// 战斗中的镜头控制（纯逻辑，不动键鼠），由持续索敌循环调用并执行：
/// <list type="number">
/// <item>镜头太近（玩家框太高或脚出了画面）：抬高镜头，按玩家框高度闭环，每次等画面跟上再看，一段里累计有上限；</item>
/// <item>连续几秒看不到角色：按中键回正，两次之间有冷却；放大招等索敌暂停的时间不计入。</item>
/// </list>
/// 镜头往上仰时会沉到低处、贴近角色，画面大半是天，看得到血条的帧从 56% 降到 29%（2026-12-08 统计）；
/// 原来持续索敌把血条和伤害数字往画面 y=480 拉，它们都在怪头顶，等于一直把镜头往上拉，2026-12-08 起索敌只转水平方向。
/// 怪物/玩家模型没跑时（没配模型，或没开诊断也没开"怪物模型参与接敌判断"）不做任何调整。
/// 一场战斗一个实例，只在持续索敌线程上调用
/// </summary>
public sealed class CombatCameraController
{
    /// <summary>参数</summary>
    public CombatCameraOptions Options { get; }

    /// <summary>已经处理过的最后一帧的时间（监视器时钟），同一帧不重复处理</summary>
    private double _lastFrame = double.NegativeInfinity;

    /// <summary>最近一次抬高镜头的时间（监视器时钟）</summary>
    private double _lastRaise = double.NegativeInfinity;

    /// <summary>这一段"镜头太近"里已经往下移的计数；镜头回到正常时清零</summary>
    private int _pushed;

    /// <summary>最近一次看到角色的时间（监视器时钟）；模型第一次跑出结果时记为那一帧</summary>
    private double? _playerSeen;

    /// <summary>最近一次回正镜头的时间（监视器时钟）</summary>
    private double _lastReset = double.NegativeInfinity;

    /// <summary>最近一帧不在主界面（大招动画等）的时间（监视器时钟）</summary>
    private double _lastCutscene = double.NegativeInfinity;

    public CombatCameraController(CombatCameraOptions? options = null)
    {
        Options = options ?? new CombatCameraOptions();
    }

    /// <summary>
    /// 按监视器的最新一帧决定镜头要不要调整
    /// </summary>
    /// <param name="state">监视器最近一帧的判断，没有时为 null</param>
    /// <param name="now">当前时间（秒，监视器时钟）</param>
    public CombatCameraDecision Decide(EngagementState? state, double now)
    {
        if (state == null || !state.BodyRan || now - state.Time > Options.MaxStateAge || state.Time <= _lastFrame)
        {
            return default;
        }

        _lastFrame = state.Time;

        // 这一帧截图的时刻：识别要花时间，"是不是动镜头之后截的"要按截图时刻算
        var shot = state.CaptureTime ?? state.Time;

        // 0. 大招动画等非主界面画面、以及刚离开后的一小段：角色是动画镜头拍的，既不算太近、也不算看不到
        if (!state.MainUi)
        {
            _lastCutscene = state.Time;
        }

        if (!state.MainUi || shot - _lastCutscene < Options.CutsceneSettleSeconds)
        {
            _playerSeen = state.Time;
            return default;
        }

        // 1. 看得到角色：太近就抬高镜头，正常就清掉累计
        if (state.Player is { } box)
        {
            _playerSeen = state.Time;
            var tooClose = box.Height > Options.TooCloseHeight || box.Bottom >= Options.BottomEdge;
            if (!tooClose)
            {
                _pushed = 0;
                return default;
            }

            // 上一次抬高的效果还没出现在画面里
            if (shot - _lastRaise < Options.SettleSeconds || _pushed >= Options.MaxPush)
            {
                return default;
            }

            var step = (int)Math.Clamp((box.Height - Options.TargetHeight) * Options.CountsPerPixel, Options.MinStep, Options.MaxStep);
            step = Math.Min(step, Options.MaxPush - _pushed);
            _pushed += step;
            _lastRaise = now;
            return new CombatCameraDecision(CombatCameraAction.Raise, step,
                $"玩家框高 {box.Height}、下沿 {box.Bottom}，镜头太近，往下移 {step}（这一段累计 {_pushed}）");
        }

        // 2. 看不到角色：从模型第一次跑出结果（或上一次索敌暂停结束，见 Hold）算起，连续一段时间都看不到就回正
        _playerSeen ??= state.Time;
        var missing = state.Time - _playerSeen.Value;
        if (missing < Options.MissingResetSeconds || now - _lastReset < Options.ResetCooldownSeconds)
        {
            return default;
        }

        _lastReset = now;
        _pushed = 0;
        _playerSeen = state.Time;
        return new CombatCameraDecision(CombatCameraAction.Reset, 0, $"连续 {missing:F1} 秒看不到角色，镜头多半被挡住了，回正");
    }

    /// <summary>
    /// 持续索敌暂停时调用（放大招等独占视角操作、不在主界面）：暂停期间不计"看不到角色"的时间，暂停结束后从这一刻重新计时。
    /// 暂停时循环不取识别结果，这段时间里看得到角色的帧也收不到，接着算会把看不到的时间算长：
    /// 2026-12-09 日常 4 次回正里有 2 次是这样，实际只有 1.3 秒、1.5 秒看不到角色
    /// </summary>
    /// <param name="now">当前时间（秒，监视器时钟）</param>
    public void Hold(double now)
    {
        if (_playerSeen is not { } seen || seen < now)
        {
            _playerSeen = now;
        }
    }
}
