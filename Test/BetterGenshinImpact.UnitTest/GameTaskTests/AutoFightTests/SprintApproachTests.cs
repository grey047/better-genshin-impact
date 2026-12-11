using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class SprintApproachTests
{
    private static Rect Far => new(910, 340, 100, 8);

    [Fact]
    public void ThickDistantBarRequiresConfirmationThenSprint()
    {
        var t = new SprintApproachTracker();
        Assert.Equal(SprintApproachAction.Observe, t.Next([Far], 1920, 1080).Action);
        Assert.Equal(SprintApproachAction.Sprint, t.Next([Far], 1920, 1080).Action);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)]
    public void NearHeuristicStopsOnlyAfterConfirmation(int scale)
    {
        var t = new SprintApproachTracker();
        var bar = new Rect(910 * scale, 620 * scale, 100 * scale, 8 * scale);
        Assert.Equal(SprintApproachAction.Observe, t.Next([bar],1920*scale,1080*scale).Action);
        Assert.Equal("NearHeuristic",t.Next([bar],1920*scale,1080*scale).Reason);
    }

    [Fact]
    public void OffCenterTargetTurnsBeforeMovement()
    {
        var t = new SprintApproachTracker();
        var bar = new Rect(1250,340,100,8);
        var step = t.Next([bar],1920,1080);
        Assert.Equal(SprintApproachAction.Turn,step.Action);
        Assert.True(step.Turn>0);
    }

    [Fact]
    public void FixedBossBarNeverGuidesSprint()
    {
        var t = new SprintApproachTracker();
        for(var i=0;i<20;i++) Assert.NotEqual(SprintApproachAction.Sprint,t.Next([new Rect(600,60,700,8)],1920,1080).Action);
    }

    [Fact]
    public void LossHasGraceButDoesNotChargeBlindly()
    {
        var t=new SprintApproachTracker();t.Next([Far],1920,1080);
        Assert.Equal(SprintApproachAction.Observe,t.Next([],1920,1080).Action);
        t.Next([],1920,1080);
        Assert.Equal("TargetLost",t.Next([],1920,1080).Reason);
    }

    [Fact]
    public void EachPulseRequiresNewConfirmationAndCapsAtTwo()
    {
        var t=new SprintApproachTracker(); t.Next([Far],1920,1080);
        Assert.Equal(SprintApproachAction.Sprint,t.Next([Far],1920,1080).Action);
        t.PulseCompleted(Far);
        var next=new Rect(910,370,100,8);
        Assert.Equal(SprintApproachAction.Observe,t.Next([next],1920,1080).Action);
        Assert.Equal(SprintApproachAction.Sprint,t.Next([next],1920,1080).Action);
        t.PulseCompleted(next);
        var last=new Rect(910,400,100,8);t.Next([last],1920,1080);
        Assert.Equal("PulseLimit",t.Next([last],1920,1080).Reason);
    }

    [Fact]
    public void NoProgressAndDifferentTargetStopFurtherSprint()
    {
        var t=new SprintApproachTracker();t.PulseCompleted(Far);t.Next([Far],1920,1080);
        Assert.Equal("NoVisualProgress",t.Next([Far],1920,1080).Reason);
        t=new SprintApproachTracker();t.PulseCompleted(Far);
        Assert.Equal("TargetChanged",t.Next([new Rect(1300,340,100,8)],1920,1080).Reason);
    }

    [Theory]
    [InlineData("approach(2.5,sprint)")] [InlineData("接近(2.5,sprint)")] [InlineData("approach(1.5)")]
    public void ParserAcceptsBothModes(string cmd)
    {
        var s=CombatScriptParser.ParseContext("薇斯纳 "+cmd+", e, charge(1.2)");
        Assert.Equal(Method.Approach,s.CombatCommands[0].Method);
        Assert.All(s.CombatCommands,c=>Assert.Equal("薇斯纳",c.Name));
    }

    [Theory]
    [InlineData("stick(1.5)")] [InlineData("贴身(3)")]
    public void ParserAcceptsStick(string cmd)
    {
        var s=CombatScriptParser.ParseContext("钟离 "+cmd+", attack(0.6)");
        Assert.Equal(Method.Stick,s.CombatCommands[0].Method);
        Assert.Equal(Method.Attack,s.CombatCommands[1].Method);
    }

    [Theory]
    [InlineData("stick")] [InlineData("stick(0)")] [InlineData("stick(3.5)")] [InlineData("stick(1,sprint)")]
    public void ParserRejectsBadStick(string cmd) => Assert.ThrowsAny<Exception>(()=>new CombatCommand("钟离",cmd));

    [Theory]
    [InlineData("approach(2,spring)")] [InlineData("approach(4,sprint)")]
    [InlineData("approach(2,sprint,extra)")] [InlineData("approach(NaN,sprint)")]
    public void ParserRejectsBadOptions(string cmd) => Assert.ThrowsAny<Exception>(()=>new CombatCommand("薇斯纳",cmd));

    [Fact]
    public void PulseReleasesBeforeObservingAndUsesMappedActions()
    {
        var events=new List<(GIActions,KeyType)>();var elapsed=0;
        Assert.True(SprintApproachInput.Pulse((a,k)=>events.Add((a,k)),(ms,ct)=>elapsed+=ms,()=>1000-elapsed,()=>true,default));
        Assert.Equal(250,elapsed);
        Assert.Equal(new[]{(GIActions.MoveForward,KeyType.KeyDown),(GIActions.SprintKeyboard,KeyType.KeyDown),
            (GIActions.SprintKeyboard,KeyType.KeyUp),(GIActions.MoveForward,KeyType.KeyUp)},events);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void CancellationAndInputErrorReleaseBothKeys(bool cancellation)
    {
        using var cts=new CancellationTokenSource();var events=new List<(GIActions,KeyType)>();var elapsed=0;
        Assert.ThrowsAny<Exception>(()=>SprintApproachInput.Pulse((a,k)=>{
            events.Add((a,k));if(a==GIActions.SprintKeyboard && k==KeyType.KeyDown){
                if(cancellation)cts.Cancel();else throw new InvalidOperationException("input failure");}
        },(ms,ct)=>elapsed+=ms,()=>1000-elapsed,()=>true,cts.Token));
        Assert.Equal((GIActions.SprintKeyboard,KeyType.KeyUp),events[^2]);
        Assert.Equal((GIActions.MoveForward,KeyType.KeyUp),events[^1]);
    }

    [Fact]
    public void FocusLossStopsAndShortBudgetNeverPressesKeys()
    {
        var events=new List<(GIActions,KeyType)>();var elapsed=0;
        Assert.False(SprintApproachInput.Pulse((a,k)=>events.Add((a,k)),(ms,ct)=>elapsed+=ms,()=>1000-elapsed,()=>elapsed<70,default));
        Assert.Equal(70,elapsed);
        Assert.Equal((GIActions.MoveForward,KeyType.KeyUp),events[^1]);
        events.Clear();
        Assert.False(SprintApproachInput.Pulse((a,k)=>events.Add((a,k)),(ms,ct)=>{},()=>100,()=>true,default));
        Assert.Empty(events);
    }
}
