using BetterGenshinImpact.GameTask.AutoPathing;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>真实文件持久化验证：恢复、重复提交、账号/内容隔离和损坏拒绝。</summary>
public class RouteCheckpointTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bgi-checkpoint-").FullName;
    private RouteCheckpointStore Open(string json = "route-a", string scope = "611767492") => new(_root, "a.json", json, scope);

    [Fact]
    public void ResumeKeepsNextIncompletePointAndNeverMovesBackwards()
    {
        var first = Open(); first.Advance(0, 3);
        var resumed = Open(); Assert.Equal(3, resumed.Current.Point);
        resumed.Advance(0, 1); Assert.Equal(3, Open().Current.Point);
        resumed.Advance(1, 0); Assert.Equal(1, Open().Current.Segment);
        Assert.False(Open().Current.Completed);
    }

    [Fact]
    public void CrashAfterCompletionReplaysOnlyCommitUntilAcknowledged()
    {
        var first = Open(); first.Advance(2, 0); first.Complete();
        var pendingCommit = Open(); pendingCommit.BeginRun(); Assert.True(pendingCommit.Current.Completed);
        pendingCommit.Acknowledge(); Open().Acknowledge(); // Idempotent acknowledgement.
        var nextCycle = Open(); Assert.True(nextCycle.Current.Acknowledged);
        nextCycle.BeginRun(); Assert.False(nextCycle.Current.Completed); Assert.Equal(0, nextCycle.Current.Segment);
    }

    [Fact]
    public void DifferentAccountOrEditedRouteCannotReuseEarlierPoints()
    {
        Open().Advance(1, 6);
        Assert.Equal(0, Open("route-edited").Current.Point);
        Assert.Equal(0, Open(scope: "600000001").Current.Point);
        Assert.Throws<ArgumentException>(() => Open(scope: "../escape"));
    }

    [Fact]
    public void CorruptCheckpointIsNotSilentlyResetOrAcknowledged()
    {
        var store = Open(); Assert.Throws<InvalidOperationException>(() => store.Acknowledge());
        store.Advance(0, 1); File.WriteAllText(store.FilePath, "broken");
        Assert.ThrowsAny<Exception>(() => Open());
    }

    public void Dispose()
    {
        var path = Path.GetFullPath(_root);
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), path, StringComparison.OrdinalIgnoreCase);
        Directory.Delete(path, true);
    }
}
