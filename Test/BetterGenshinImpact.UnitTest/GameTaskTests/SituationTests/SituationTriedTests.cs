using BetterGenshinImpact.GameTask.Common.Situation;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SituationTests;

/// <summary>接手时发给 4b 的"已经做过什么"：连着一样的合成一条，最近 3 条，旧的在前</summary>
public class SituationTriedTests
{
    /// <summary>定义里的例子：stuck w back 做了 4 秒，再 stuck jump 1 秒，共 6 秒（接手前后还有转镜头、等回话）</summary>
    [Fact]
    public void SameInARow_MergedWithSeconds()
    {
        var tried = new SituationTried(10);
        tried.Begin("stuck w back", 10.4);
        tried.Begin("stuck w back", 11.2);
        tried.Begin("stuck w back", 12.0);
        tried.Begin("stuck jump", 14.4);
        var steps = tried.Steps(15.3);
        Assert.Equal([new SituationTriedStep("stuck w back", 4), new SituationTriedStep("stuck jump", 1)], steps);
        Assert.Equal(5, tried.TakenSeconds(15.3));
        Assert.Equal(6, tried.TakenSeconds(15.6));
    }

    [Fact]
    public void OnlyLastThree_OldFirst()
    {
        var tried = new SituationTried(0);
        var t = 0.0;
        foreach (var say in new[] { "stuck w 5", "stuck jump", "stuck w 3", "stuck a", "stuck w+jump 7" })
        {
            tried.Begin(say, t);
            t += 2;
        }

        Assert.Equal(["stuck w 3", "stuck a", "stuck w+jump 7"], tried.Steps(t).Select(s => s.Say));
    }

    /// <summary>刚开始照做、还不到 1 秒的也算 1 秒</summary>
    [Fact]
    public void Short_CountsAsOneSecond()
    {
        var tried = new SituationTried(0);
        tried.Begin("stuck f", 0.1);
        Assert.Equal(1, tried.Steps(0.3).Single().Seconds);
    }

    /// <summary>接手时发 tried / taken_s，字段名照定义；没接手时这两项不出现</summary>
    [Fact]
    public void Request_SendsOnlyWhenTakingOver()
    {
        var plain = JObject.Parse(JsonConvert.SerializeObject(new SituationRequest { Task = "farm", Phase = "travel" }));
        Assert.False(plain.ContainsKey("tried"));
        Assert.False(plain.ContainsKey("taken_s"));

        var tried = new SituationTried(0);
        tried.Begin("stuck w back", 0.2);
        var request = new SituationRequest { Task = "farm", Phase = "travel", Tried = tried.Steps(4.4), TakenSeconds = tried.TakenSeconds(4.4) };
        var json = JObject.Parse(JsonConvert.SerializeObject(request));
        Assert.Equal("""[{"say":"stuck w back","s":4}]""", json["tried"]!.ToString(Formatting.None));
        Assert.Equal(4, (int)json["taken_s"]!);
    }
}
