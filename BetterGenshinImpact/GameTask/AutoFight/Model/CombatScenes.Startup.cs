using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>共用战斗初始化：识别有效性、加载等待及连续挑战队伍复用。</summary>
public partial class CombatScenes
{
    /// <summary>必须取得预期数量的有效名字，未知角色占位和空队伍都需继续重读。</summary>
    public bool CheckTeamInitialized()
        => CombatStartupPolicy.HasRecognizedTeam(Avatars.Select(avatar => avatar.Name), ExpectedTeamAvatarNum);

    /// <summary>保留原同步调用合同；每次无效结果间隔2秒，最多5次。</summary>
    public static CombatScenes GetCombatScenesWithRetry(GameRuntime runtime, AllConfig config)
        => GetCombatScenesWithRetryAsync(runtime, config, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>可取消的通用识别重试；失败场景及时释放，避免加载暗图被当成完整队伍。</summary>
    public static Task<CombatScenes> GetCombatScenesWithRetryAsync(GameRuntime runtime, AllConfig config,
        CancellationToken ct, int? expectedCount = null)
        => CombatStartupPolicy.RecognizeAsync(() =>
        {
            using var image = runtime.CaptureToRectArea();
            var scenes = new CombatScenes(runtime, config);
            try { return scenes.InitializeTeam(image); }
            catch { scenes.Dispose(); throw; }
        }, scenes => scenes.CheckTeamInitialized() &&
                     (expectedCount == null || scenes.AvatarCount == expectedCount), scenes => scenes.Dispose(),
            (milliseconds, token) => Task.Delay(milliseconds, token), ct);

    /// <summary>连续挑战只缓存队伍身份；每轮重新创建Avatar，不带入上轮CD、出战编号或取消令牌。</summary>
    internal static async Task<CombatScenes> CreateForBattleAsync(GameRuntime runtime, AllConfig config,
        CancellationToken ct, CombatTeamSession? session = null, int? expectedCount = null)
    {
        ct.ThrowIfCancellationRequested();
        if (session != null && session.TryGet(runtime, out var snapshot))
        {
            var scenes = new CombatScenes(runtime, config)
            {
                ExpectedTeamAvatarNum = snapshot!.Names.Count,
                CurrentMultiGameStatus = new MultiGameStatus
                {
                    IsInMultiGame = snapshot.IsInMultiGame,
                    IsHost = snapshot.IsHost,
                    PlayerCount = snapshot.PlayerCount
                }
            };
            scenes.Avatars = scenes.BuildAvatars(snapshot.Names.ToList(), null, snapshot.IndexRects.ToList());
            scenes._logger.LogInformation("[COMBAT_TEAM] 复用本次连续挑战队伍：{Names}；不执行头像分类或OCR",
                string.Join(",", snapshot.Names));
            return scenes;
        }

        var recognized = await GetCombatScenesWithRetryAsync(runtime, config, ct, expectedCount).ConfigureAwait(false);
        if (session != null)
        {
            var status = recognized.CurrentMultiGameStatus ?? new MultiGameStatus();
            session.Remember(runtime, new CombatTeamSnapshot(recognized.Avatars.Select(a => a.Name),
                recognized.Avatars.Select(a => a.IndexRect), status.IsInMultiGame, status.IsHost, status.PlayerCount));
            recognized._logger.LogInformation("[COMBAT_TEAM] 已确认并保存本次连续挑战队伍：{Names}",
                string.Join(",", recognized.Avatars.Select(a => a.Name)));
        }
        return recognized;
    }

    /// <summary>加载后等待角色栏恢复；只匹配编号/出战标记，不分类头像、不检查背包或派蒙图标。</summary>
    internal static async Task WaitForPartyHudAfterLoadingAsync(GameRuntime runtime, int? expectedCount,
        CancellationToken ct)
    {
        TaskControl.Logger.LogInformation("[COMBAT_READY] 加载后至少等待2秒，再检查角色栏");
        await CombatStartupPolicy.WaitForHudAsync(() =>
        {
            using var image = runtime.CaptureToRectArea();
            var count = PartyAvatarSideIndexHelper.CountIndexRect(image);
            return CombatStartupPolicy.IsHudReady(count,
                PartyAvatarSideIndexHelper.HasActiveAvatarArrow(image), expectedCount);
        }, (milliseconds, token) => runtime.Delay(milliseconds, token), ct).ConfigureAwait(false);
        TaskControl.Logger.LogInformation("[COMBAT_READY] 角色栏已恢复，允许启动本轮战斗");
    }
}
