using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.Common.Job;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>
/// 战斗重新设计第 1 步（2026-12-08，Docs/design/auto-fight-engagement-v4.md）：
/// 战斗中的镜头控制（CombatCameraController）和拾取中的敌人监视（PickupEnemyWatch）
/// </summary>
public class CombatStateAndCameraTests
{
    /// <summary>只带玩家框的一帧判断结果</summary>
    /// <param name="time">时间（秒）</param>
    /// <param name="player">玩家框，看不到角色时为 null</param>
    /// <param name="bodyRan">这一帧模型有没有跑</param>
    private static EngagementState Frame(double time, Rect? player, bool bodyRan = true)
        => new(time, EngagementDirectionSource.None, null, null, false, false, false, null, null, false, null,
            Player: player, BodyRan: bodyRan);

    /// <summary>以 (cx, bottom) 为脚点、给定高度的玩家框</summary>
    private static Rect Player(int height, int bottom = 800, int cx = 960) => new(cx - height / 4, bottom - height, height / 2, height);

    [Fact]
    public void Camera_RaisesWhenPlayerBoxIsTooTall_AndWaitsForTheFrameToCatchUp()
    {
        var camera = new CombatCameraController();

        // 正常远近（用户自己玩时中位 290）：不动
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(1, Player(300)), 1.1).Action);

        // 镜头沉到低处、贴近角色（玩家框 600）：往下移，步长有上限
        var raise = camera.Decide(Frame(2, Player(600)), 2.1);
        Assert.Equal(CombatCameraAction.Raise, raise.Action);
        Assert.Equal(160, raise.Counts);

        // 同一帧不重复处理；抬高后 0.6 秒内的帧可能还是抬高前截的图，不再动
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(2, Player(600)), 2.2).Action);
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(2.4, Player(580)), 2.5).Action);

        // 识别花了很久（识别完是 2.9 秒，截图却是 2.3 秒）：按截图时刻算，还是抬高前后截的图，不动
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(2.75, Player(600)) with { CaptureTime = 2.3 }, 2.8).Action);

        // 看到效果以后还是太近：接着往下移，步长按差值算
        var again = camera.Decide(Frame(2.8, Player(400, bottom: 1075)), 2.9);
        Assert.Equal(CombatCameraAction.Raise, again.Action);
        Assert.Equal(64, again.Counts);
    }

    [Fact]
    public void Camera_StopsPushingAfterTheCap_AndResetsTheCapWhenNormal()
    {
        var camera = new CombatCameraController();
        var pushed = 0;
        for (var t = 1.0; t < 10; t += 1)
        {
            var d = camera.Decide(Frame(t, Player(700)), t + 0.1);
            pushed += d.Counts;
        }

        // 身后有墙把镜头挤近了：累计到上限就不再动
        Assert.Equal(480, pushed);
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(11, Player(700)), 11.1).Action);

        // 镜头回到正常后清零，下一段太近又可以抬
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(12, Player(300)), 12.1).Action);
        Assert.Equal(CombatCameraAction.Raise, camera.Decide(Frame(13, Player(700)), 13.1).Action);
    }

    [Fact]
    public void Camera_ResetsWhenThePlayerIsMissingForSeconds()
    {
        var camera = new CombatCameraController();
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(1, Player(300)), 1.1).Action);

        // 至冬第 7 场：镜头卡在横梁后面，看不到角色。默认 6 秒以内不动，满 6 秒回正
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(2, null), 2.1).Action);
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(6.9, null), 7.0).Action);
        Assert.Equal(CombatCameraAction.Reset, camera.Decide(Frame(7.1, null), 7.2).Action);

        // 回正后 8 秒内不再回正
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(13.5, null), 13.6).Action);
        Assert.Equal(CombatCameraAction.Reset, camera.Decide(Frame(15.5, null), 15.6).Action);
    }

    [Fact]
    public void Camera_MissingSecondsComeFromOptions()
    {
        var camera = new CombatCameraController(new CombatCameraOptions { MissingResetSeconds = 3 });
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(1, Player(300)), 1.1).Action);
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(3.9, null), 4.0).Action);
        Assert.Equal(CombatCameraAction.Reset, camera.Decide(Frame(4.1, null), 4.2).Action);
    }

    [Fact]
    public void Camera_DoesNotCountTheTimeTheTargetingLoopIsPaused()
    {
        var camera = new CombatCameraController();
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(1, Player(300)), 1.1).Action);
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(2, null), 2.1).Action);

        // 2026-12-09 日常：放大招时索敌循环暂停，这段时间看得到角色的帧收不到。暂停期间不计时
        for (var t = 2.5; t <= 8; t += 0.5)
        {
            camera.Hold(t);
        }

        // 暂停结束：还是暂停前截的图不算；看不到角色从暂停结束（8 秒）重新算 6 秒
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(7.8, null), 8.1).Action);
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(13.9, null), 14.0).Action);
        Assert.Equal(CombatCameraAction.Reset, camera.Decide(Frame(14.1, null), 14.2).Action);
    }

    [Fact]
    public void Camera_IgnoresBurstAnimationsAndTheSecondAfter()
    {
        var camera = new CombatCameraController();
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(1, Player(300)), 1.1).Action);

        // 2026-12-08 23:39 至冬：钟离大招动画里玩家框 667、神子大招动画里 3 秒多看不到角色。都不动
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(2, Player(667)) with { MainUi = false }, 2.1).Action);
        for (var t = 2.3; t < 6; t += 0.3)
        {
            Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(t, null) with { MainUi = false }, t + 0.1).Action);
        }

        // 动画刚结束，镜头还在拉回原位：1 秒内不按玩家框判断，也不算看不到角色
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(6.5, Player(690)), 6.6).Action);

        // 过了 1 秒还是太近：抬高；看不到角色要从最后一次看到（7.2 秒）重新算 6 秒
        Assert.Equal(CombatCameraAction.Raise, camera.Decide(Frame(7.2, Player(560)), 7.3).Action);
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(13, null), 13.1).Action);
        Assert.Equal(CombatCameraAction.Reset, camera.Decide(Frame(13.4, null), 13.5).Action);
    }

    [Fact]
    public void Camera_DoesNothingWithoutTheBodyModelOrFreshFrames()
    {
        var camera = new CombatCameraController();

        // 模型没跑：看不到玩家框不代表角色被挡住
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(1, null, bodyRan: false), 1.1).Action);
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(10, null, bodyRan: false), 10.1).Action);

        // 识别结果过期、还没有识别结果：不动
        Assert.Equal(CombatCameraAction.None, camera.Decide(Frame(11, Player(700)), 13).Action);
        Assert.Equal(CombatCameraAction.None, camera.Decide(null, 14).Action);
    }

    /// <summary>拾取的一次检测：给定的框都按"类别不在扫描范围内"过滤掉</summary>
    /// <param name="yaw">视野朝向（度）</param>
    /// <param name="boxes">检测框（类别、外接框）</param>
    private static ScanPickObservation Pickup(double yaw, params (string Name, Rect Rect)[] boxes)
    {
        var candidates = boxes.Select(b => new PickupCandidate(new BgiYoloDetection(b.Name, 0.9f, b.Rect), PickupRejectReason.Category, 1, false)).ToList();
        return new ScanPickObservation(new ScanPickFrame(candidates, []), 1920, 1080, false, yaw, 0);
    }

    /// <summary>环上左方（相对镜头约 -97°）的箭头，至冬第 7 场拾取时的位置</summary>
    private static (string, Rect) LeftArrow() => ("enemy identify", new Rect(445, 584, 32, 27));

    /// <summary>环顶部（怪在高处）的箭头</summary>
    private static (string, Rect) TopArrow() => ("enemy identify", new Rect(956, 88, 20, 20));

    [Fact]
    public void PickupWatch_StopsAfterThreeOfFiveDetectionsSeeEnemies()
    {
        var watch = new PickupEnemyWatch();

        // 至冬第 7 场收工后的拾取：箭头一直在左边
        Assert.Null(watch.Check(Pickup(326, LeftArrow())));
        Assert.Null(watch.Check(Pickup(326, ("drops", new Rect(900, 600, 20, 80)))));
        Assert.Null(watch.Check(Pickup(326, LeftArrow())));
        var alert = watch.Check(Pickup(326, LeftArrow()));
        Assert.NotNull(alert);
        Assert.Contains("箭头", alert);
        Assert.Contains("世界方位约 2", alert);
        Assert.Equal(alert, watch.Alert);
    }

    [Fact]
    public void PickupWatch_CountsBarsButIgnoresTopArrowsAndBossBars()
    {
        // 顶部的箭头（怪在高处，回去也打不到）、画面顶部首领血条区的血条：不算
        var high = new PickupEnemyWatch();
        for (var i = 0; i < 5; i++)
        {
            Assert.Null(high.Check(Pickup(0, TopArrow(), ("health bar", new Rect(700, 80, 500, 10)))));
        }

        // 画面里的普通血条（怪站在面前）：算
        var bar = new PickupEnemyWatch();
        Assert.Null(bar.Check(Pickup(200, ("health bar", new Rect(590, 136, 69, 7)))));
        Assert.Null(bar.Check(Pickup(200, ("health bar", new Rect(1194, 140, 59, 6)))));
        Assert.Contains("血条", bar.Check(Pickup(200, ("health bar", new Rect(1318, 135, 74, 7)))));

        // 一两次误报、最近 5 次里不够 3 次：不叫停
        var flicker = new PickupEnemyWatch();
        foreach (var seen in new[] { true, false, false, true, false, false, true, false })
        {
            Assert.Null(flicker.Check(seen ? Pickup(0, LeftArrow()) : Pickup(0)));
        }
    }
}
