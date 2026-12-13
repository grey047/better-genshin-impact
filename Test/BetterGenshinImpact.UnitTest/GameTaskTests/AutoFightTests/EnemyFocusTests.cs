using BetterGenshinImpact.GameTask.AutoFight.Model;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>
/// 盯怪（EnemyFocus）的规则测试。用户 2026-12-11："一次找一个，用最小的行动（比如原地转向）先搜索一个，搜索不到了再去找下一个。
/// 方位都按照小地图的绝对方位"
/// </summary>
public class EnemyFocusTests
{
    /// <summary>敌人表里的一条记录：世界方位、在不在画面里、仇恨与否、状态、在不在高处</summary>
    private static EnemyTrackView Track(int id, double world, bool onScreen = false, bool engaged = true,
        EnemyTrackState state = EnemyTrackState.Live, bool elevated = false, double age = 0) =>
        new(id, state, engaged, world, onScreen ? new Rect(900, 400, 120, 200) : null, null, false, elevated, age, null, null);

    /// <summary>一帧敌人表</summary>
    private static EnemyTableSnapshot Snap(double t, params EnemyTrackView[] tracks) => new(t, tracks, 0, 0, 0, 0, false, true, t, null);

    [Fact]
    public void Focus_PicksSmallestTurn_ThenStaysOnItWhileCameraMoves()
    {
        var focus = new EnemyFocus();

        // 两个箭头：90°（右转 90）和 250°（左转 110），镜头朝 0°：先盯转得少的 90°
        Assert.Equal(1, focus.Update(Snap(0, Track(1, 90), Track(2, 250)), 0, true)!.TrackId);

        // 镜头转到 180°（这时 250° 反而更近）、记录顺序也换了：还盯着 1 号，不在两个箭头之间来回换
        Assert.Equal(1, focus.Update(Snap(0.25, Track(2, 250), Track(1, 90)), 180, true)!.TrackId);
        var target = focus.Update(Snap(0.5, Track(2, 252), Track(1, 88)), 200, true)!;
        Assert.Equal(1, target.TrackId);
        Assert.Equal(88, target.WorldBearing);
        Assert.Equal(EnemyFocusKind.Arrow, target.Kind);
    }

    [Fact]
    public void Focus_FacingItWithoutSeeingIt_MarksSearchedAndMovesToNext()
    {
        var focus = new EnemyFocus();

        // 已经朝着 1 号（90°）、画面里一直看不到它：在主界面里累计 1.5 秒才换
        double t = 0;
        Assert.Equal(1, focus.Update(Snap(t, Track(1, 90), Track(2, 250)), 92, true)!.TrackId);
        for (t = 0.25; t < 1.3; t += 0.25)
        {
            Assert.Equal(1, focus.Update(Snap(t, Track(1, 90, state: EnemyTrackState.Lost), Track(2, 250)), 92, true)!.TrackId);
        }

        // 不在主界面（大招动画）的时间不算
        Assert.Equal(1, focus.Update(Snap(1.4, Track(1, 90, state: EnemyTrackState.Lost), Track(2, 250)), 92, false)!.TrackId);
        Assert.Equal(1, focus.Update(Snap(1.6, Track(1, 90, state: EnemyTrackState.Lost), Track(2, 250)), 92, false)!.TrackId);

        var next = focus.Update(Snap(1.9, Track(1, 90, state: EnemyTrackState.Lost), Track(2, 250)), 92, true)!;
        Assert.Equal(2, next.TrackId);
        Assert.Equal(1, next.Searched);

        // 2 号也没了：找过的 1 号，以及敌人表在它附近新建的记录（箭头丢了又看到），都不再选
        Assert.Null(focus.Update(Snap(2.1, Track(1, 90, state: EnemyTrackState.Lost), Track(5, 100)), 120, true));
    }

    [Fact]
    public void Focus_NotFacingYet_KeepsWaiting()
    {
        // 还没转过去（差 60°）：多久都不算"找过了"，持续索敌会先转过去
        var focus = new EnemyFocus();
        for (var t = 0.0; t < 5; t += 0.25)
        {
            Assert.Equal(1, focus.Update(Snap(t, Track(1, 90), Track(2, 250)), 30, true)!.TrackId);
        }
    }

    [Fact]
    public void Focus_OnScreenEnemyPreemptsOffscreen_AndSearchedIsClearedWhenSeen()
    {
        var focus = new EnemyFocus();
        Assert.Equal(1, focus.Update(Snap(0, Track(1, 90), Track(2, 250)), 0, true)!.TrackId);

        // 画面里出现了已仇恨的怪：马上换过去（看得见的怪比画面外的优先）
        var onScreen = focus.Update(Snap(0.25, Track(1, 90), Track(3, 10, onScreen: true)), 0, true)!;
        Assert.Equal(3, onScreen.TrackId);
        Assert.Equal(EnemyFocusKind.OnScreen, onScreen.Kind);

        // 画面里只有模型看到、没仇恨的怪，不抢画面外已仇恨的怪
        var other = new EnemyFocus();
        Assert.Equal(1, other.Update(Snap(0, Track(1, 90)), 0, true)!.TrackId);
        Assert.Equal(1, other.Update(Snap(0.25, Track(1, 90), Track(4, 5, onScreen: true, engaged: false)), 0, true)!.TrackId);

        // 找过了的怪又出现在画面里：取消"找过了"，照常盯
        var seen = new EnemyFocus();
        for (var t = 0.0; t <= 1.5; t += 0.25)
        {
            seen.Update(Snap(t, Track(1, 90, state: EnemyTrackState.Lost)), 90, true);
        }

        Assert.Null(seen.Update(Snap(1.75, Track(1, 90, state: EnemyTrackState.Lost)), 90, true));
        var back = seen.Update(Snap(2.0, Track(1, 95, onScreen: true)), 90, true)!;
        Assert.Equal(1, back.TrackId);
        Assert.Equal(0, back.Searched);
    }

    [Fact]
    public void Focus_SkipsElevatedAndUnengagedOffscreen_AndForgetsSearchedLater()
    {
        var focus = new EnemyFocus();

        // 箭头在环顶部（怪在高处）、只被模型看到过又离开画面的：都不盯
        Assert.Null(focus.Update(Snap(0, Track(1, 0, elevated: true), Track(2, 120, engaged: false, state: EnemyTrackState.Lost)), 0, true));

        // 刚丢的已仇恨怪：按记住的方位盯；找过了没找到，10 秒后可以再找
        for (var t = 0.0; t <= 1.5; t += 0.25)
        {
            focus.Update(Snap(t, Track(3, 200, state: EnemyTrackState.Lost, age: 2)), 200, true);
        }

        Assert.Null(focus.Update(Snap(2, Track(3, 200, state: EnemyTrackState.Lost, age: 3)), 200, true));
        var again = focus.Update(Snap(12, Track(3, 200, state: EnemyTrackState.Lost, age: 7)), 0, true)!;
        Assert.Equal(3, again.TrackId);
        Assert.Equal(EnemyFocusKind.Remembered, again.Kind);
    }
}
