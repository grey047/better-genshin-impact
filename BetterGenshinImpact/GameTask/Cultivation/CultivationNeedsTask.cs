using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 养成需求读取（只读）：打开提升指南角色页，读取指定角色在角色等级、武器、角色天赋三个页签的材料需求并合并。
/// 不消耗树脂，不点击「前往」等按钮。体力计划的养成模式和编排都基于它的结果。
/// </summary>
[SoloTaskInfo(TaskId, "养成需求读取", Description = "只读：打开提升指南，读取指定角色在角色等级、武器、角色天赋三个页签的材料需求。不消耗树脂。",
    Group = "工具", Order = 430)]
public class CultivationNeedsTask : ISoloTask<CultivationNeedsParam, CultivationNeedsData>
{
    /// <summary>任务标识。</summary>
    public const string TaskId = "cultivation_needs";

    /// <summary>日志。</summary>
    private static readonly ILogger Logger = App.GetLogger<CultivationNeedsTask>();

    /// <summary>运行环境。</summary>
    private readonly GameRuntime _runtime;

    /// <summary>
    /// 创建任务。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    public CultivationNeedsTask(GameRuntime runtime)
    {
        _runtime = runtime;
    }

    /// <summary>
    /// 读取需求。结束后回到主界面。
    /// </summary>
    /// <param name="param">参数。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>读全时成功；有待确认的行时为未核实；角色不在养成计划时跳过；读取出错时失败。</returns>
    public async Task<SoloTaskResult<CultivationNeedsData>> RunAsync(CultivationNeedsParam param, CancellationToken ct)
    {
        var character = param.CharacterName.Trim();
        if (character.Length == 0)
        {
            return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, "未填写目标角色名");
        }

        var diagnostics = param.SaveDiagnostics ? new CultivationDiagnostics(character) : null;
        CultivationNeedsData data;
        try
        {
            data = await new CultivationNeedReader(_runtime, Logger, ct).ReadAsync(character, diagnostics);
        }
        catch (Exception e) when (e is not OperationCanceledException and not NormalEndException)
        {
            Logger.LogError(e, "[CULTIVATION] 读取失败");
            var failed = new CultivationNeedsData { Character = character, Status = CultivationNeedStatus.ReadFailed, DiagnosticsPath = diagnostics?.DirectoryPath };
            diagnostics?.SaveResult(failed);
            return new SoloTaskResult<CultivationNeedsData>(SoloTaskResultKind.Failed, "读取提升指南失败：" + e.Message,
                CultivationNeedStatus.ReadFailed, failed);
        }
        finally
        {
            // 无论成功与否都尽量回到主界面；运行环境已停止时回不去，不影响结果
            try
            {
                await new ReturnMainUiTask(_runtime).Start(CancellationToken.None);
            }
            catch (Exception e)
            {
                Logger.LogWarning("[CULTIVATION] 返回主界面失败：{Message}", e.Message);
            }
        }

        diagnostics?.SaveResult(data);
        if (data.Status == CultivationNeedStatus.CharacterNotInPlan)
        {
            return new SoloTaskResult<CultivationNeedsData>(SoloTaskResultKind.Skipped, $"{character} 不在提升指南的养成计划里",
                CultivationNeedStatus.CharacterNotInPlan, data);
        }

        var unknown = data.Needs.Count(need => need.Status == CultivationNeedStatus.NeedUnknown);
        var message = $"{character}：{data.Needs.Count} 种材料，待确认 {unknown} 种" +
                      (data.DiagnosticsPath != null ? $"，诊断：{data.DiagnosticsPath}" : string.Empty);
        return unknown > 0 ? SoloTaskResult.Unverified(data, message) : SoloTaskResult.Success(data, message);
    }
}
