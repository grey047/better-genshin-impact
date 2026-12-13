using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 挣脱：人物被冻结、被泡泡困住时，游戏在画面右侧固定位置弹出"挣脱"提示（断开的锁链图标，下面一个白底的跳跃键名），
/// 要连按跳跃键才能早点脱身，这期间放技能、普攻、切人都没有反应。
/// 和策略命令同时跑：看到提示就连按跳跃，提示没了就停；策略在放下一条命令前用 <see cref="WaitFreeAsync"/> 等脱身。
/// 2026-12-12 稻妻雨天：两只冰箭丘丘人把钟离冻了 12 秒，BGI 一次都没挣脱，长按 E 补盾白按了 5 次。
/// 目前只接了 JSON 策略。一场战斗一个实例
/// </summary>
public sealed class CombatBreakFree : IDisposable
{
    /// <summary>没被困住时多久看一次画面（毫秒）</summary>
    private const int IdleTickMs = 150;

    /// <summary>被困住时多久按一次跳跃、再看一次画面（毫秒）</summary>
    private const int PressTickMs = 80;

    /// <summary>提示在 1080p 画面里的范围：图标和下面的键名</summary>
    public static readonly Rect PromptRect = new(1374, 500, 80, 112);

    /// <summary>断链图标在 <see cref="PromptRect"/> 里的范围</summary>
    private static readonly Rect IconRect = new(10, 10, 60, 60);

    /// <summary>白底键名在 <see cref="PromptRect"/> 里的范围（去掉圆角和边）</summary>
    private static readonly Rect KeyRect = new(8, 83, 64, 22);

    /// <summary>截图所用的运行环境</summary>
    private readonly GameRuntime _runtime;

    /// <summary>停止循环</summary>
    private readonly CancellationTokenSource _cts;

    /// <summary>循环</summary>
    private readonly Task _loop;

    /// <summary>现在是不是被困住（循环写，命令线程读）</summary>
    private volatile bool _trapped;

    /// <summary>本场被困住的次数</summary>
    private int _count;

    /// <summary>本场被困住的总时长（秒）</summary>
    private double _seconds;

    private CombatBreakFree(GameRuntime runtime, CancellationToken ct)
    {
        _runtime = runtime;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>开始一场战斗的挣脱监视</summary>
    /// <param name="runtime">运行环境</param>
    /// <param name="ct">战斗的取消令牌</param>
    public static CombatBreakFree Start(GameRuntime runtime, CancellationToken ct) => new(runtime, ct);

    /// <summary>等到脱身再返回，没被困住时马上返回</summary>
    /// <param name="ct">战斗的取消令牌</param>
    /// <param name="timeoutMs">最多等多久（毫秒），超时照常往下走</param>
    public async Task WaitFreeAsync(CancellationToken ct, int timeoutMs = 5000)
    {
        for (var waited = 0; _trapped && waited < timeoutMs; waited += 30)
        {
            await Task.Delay(30, ct);
        }
    }

    /// <summary>
    /// 画面里有没有"挣脱"提示：白底键名上有黑字，并且上面的图标里有一片红色。
    /// 12-07 到 12-12 留存的 16367 张战斗截图里认出 49 张，没有认错的；按键那一下图标会闪成白色、橙色，
    /// 所以已经在挣脱时只看键名，免得按一下就以为脱身了
    /// </summary>
    /// <param name="screen">1080p 的整张游戏画面（BGR）</param>
    /// <param name="trapped">上一次看时是不是已经被困住</param>
    public static bool IsPromptVisible(Mat screen, bool trapped = false)
    {
        if (screen.Width < PromptRect.Right || screen.Height < PromptRect.Bottom)
        {
            return false;
        }

        using var prompt = new Mat(screen, PromptRect);
        using var key = new Mat(prompt, KeyRect);
        using var icon = new Mat(prompt, IconRect);
        using var white = new Mat();
        using var dark = new Mat();
        using var red = new Mat();
        Cv2.InRange(key, new Scalar(225, 225, 225), new Scalar(255, 255, 255), white);
        Cv2.InRange(key, new Scalar(0, 0, 0), new Scalar(110, 110, 110), dark);
        Cv2.InRange(icon, new Scalar(0, 0, 200), new Scalar(140, 150, 255), red);
        double keyArea = KeyRect.Width * KeyRect.Height;
        double iconArea = IconRect.Width * IconRect.Height;
        return Cv2.CountNonZero(white) / keyArea > 0.45
               && Cv2.CountNonZero(dark) / keyArea > 0.08
               && (trapped || Cv2.CountNonZero(red) / iconArea > 0.10);
    }

    /// <summary>循环：看到提示就连按跳跃，直到提示消失</summary>
    private async Task LoopAsync()
    {
        var since = DateTime.UtcNow;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                bool visible;
                using (var region = _runtime.CaptureToRectArea())
                {
                    visible = IsPromptVisible(region.SrcMat, _trapped);
                }

                if (visible)
                {
                    if (!_trapped)
                    {
                        _trapped = true;
                        _count++;
                        since = DateTime.UtcNow;
                        EngagementMonitor.Current?.Event("trapped", new { count = _count });
                    }

                    InputHub.Foreground.SimulateAction(GIActions.Jump);
                }
                else if (_trapped)
                {
                    _trapped = false;
                    var seconds = (DateTime.UtcNow - since).TotalSeconds;
                    _seconds += seconds;
                    Logger.LogInformation("[挣脱] 被困住 {Seconds:F1} 秒后脱身", seconds);
                    EngagementMonitor.Current?.Event("freed", new { seconds });
                }

                await Task.Delay(visible ? PressTickMs : IdleTickMs, _cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "[挣脱] 监视出错，本场不再自动挣脱");
        }
        finally
        {
            _trapped = false;
        }
    }

    /// <summary>停止监视，被困过就写一行本场小结</summary>
    public void Dispose()
    {
        _cts.Cancel();
        _loop.Wait(1000);
        _cts.Dispose();
        if (_count > 0)
        {
            Logger.LogInformation("[挣脱] 本场被困 {Count} 次，共 {Seconds:F1} 秒", _count, _seconds);
        }
    }
}
