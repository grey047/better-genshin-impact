using System;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using OpenCvSharp;
using Xunit;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

/// <summary>真实地图候选选择器回归；候选为已识别输入，不替代OCR或实际传送验证。</summary>
public class TeleportCandidateMatchingTests
{
    /// <summary>不创建主程序或截图环境，直接调用无副作用的候选决策。</summary>
    private static object? Choose(string name, string type, params (string Text, string Type)[] rows)
    {
        var candidateType = typeof(TpTask).GetNestedType("MapChooseCandidate", BindingFlags.NonPublic)!;
        var list = (IList)Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(candidateType))!;
        for (var i = 0; i < rows.Length; i++)
        {
            var item = Activator.CreateInstance(candidateType, nonPublic: true)!;
            candidateType.GetProperty("Text")!.SetValue(item, rows[i].Text);
            candidateType.GetProperty("IconType")!.SetValue(item, rows[i].Type);
            candidateType.GetProperty("IconRect")!.SetValue(item, new Rect(0, i * 50, 30, 30));
            list.Add(item);
        }
        return typeof(TpTask).GetMethod("ChooseMapCandidate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(RuntimeHelpers.GetUninitializedObject(typeof(TpTask)), [list, new GiTpPosition { Id="test", Name=name, Type=type }]);
    }

    [Fact]
    public void MissingDomainMustNotSelectUndergroundWaypoint()
        => Assert.Null(Choose("碑碣的记录", "TrounceDomain", ("传送锚点", "TeleportWaypoint")));

    [Fact]
    public void ExactTextWithWrongIconIsRejected()
        => Assert.Null(Choose("碑碣的记录", "TrounceDomain", ("碑碣的记录", "TeleportWaypoint")));

    [Fact]
    public void CorrectDomainAfterWaypointIsSelected()
    {
        var result=Choose("碑碣的记录", "TrounceDomain", ("传送锚点", "TeleportWaypoint"), ("碑碣的记录", "Domain"));
        Assert.NotNull(result);
        Assert.Equal("碑碣的记录", result.GetType().GetProperty("Text")!.GetValue(result));
    }

    [Fact]
    public void SingleSharedCharacterIsNotEnough()
        => Assert.Null(Choose("碑碣的记录", "TrounceDomain", ("别的秘境", "Domain")));

    [Fact]
    public void AmbiguousWaypointsDoNotFallBackToFirst()
        => Assert.Null(Choose("传送锚点", "TeleportWaypoint", ("传送锚点", "TeleportWaypoint"), ("传送锚点", "TeleportWaypoint")));

    [Fact]
    public void UniqueWaypointStillWorks()
        => Assert.NotNull(Choose("传送锚点", "TeleportWaypoint", ("传送锚点", "TeleportWaypoint")));

    [Fact]
    public void StatueWithoutElementSuffixStillWorks()
        => Assert.NotNull(Choose("七天神像-火", "Goddess", ("传送锚点", "TeleportWaypoint"), ("七天神像", "Goddess")));
}
