using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 读取目标角色在提升指南里的材料需求：打开角色页、选中角色、依次读角色等级、武器、角色天赋三个页签，最后合并。
/// 只读，不消耗树脂；圣遗物页签第一版不读。
/// </summary>
public sealed class CultivationNeedReader
{
    /// <summary>读取顺序。</summary>
    private static readonly CultivationTab[] Tabs = [CultivationTab.Level, CultivationTab.Weapon, CultivationTab.Talent];

    /// <summary>运行环境。</summary>
    private readonly GameRuntime _runtime;

    /// <summary>取消令牌。</summary>
    private readonly CancellationToken _ct;

    /// <summary>日志。</summary>
    private readonly ILogger _logger;

    /// <summary>
    /// 创建读取器。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    /// <param name="logger">日志。</param>
    /// <param name="ct">取消令牌。</param>
    public CultivationNeedReader(GameRuntime runtime, ILogger logger, CancellationToken ct)
    {
        _runtime = runtime;
        _logger = logger;
        _ct = ct;
    }

    /// <summary>
    /// 读取需求。
    /// </summary>
    /// <param name="character">角色名。</param>
    /// <param name="diagnostics">诊断文件；为空时不保存截图。</param>
    /// <returns>读取结果；角色不在养成计划时状态为 character_not_in_plan。</returns>
    public async Task<CultivationNeedsData> ReadAsync(string character, CultivationDiagnostics? diagnostics)
    {
        var data = new CultivationNeedsData { Character = character, DiagnosticsPath = diagnostics?.DirectoryPath };
        var navigator = new CultivationGuideNavigator(_runtime, _ct);

        // 1. 打开角色页并选中角色
        await navigator.OpenCharacterPageAsync();
        if (!await navigator.SelectCharacterAsync(character))
        {
            using var frame = navigator.Capture();
            diagnostics?.Save(frame, "not-in-plan");
            data.Status = CultivationNeedStatus.CharacterNotInPlan;
            _logger.LogWarning("[CULTIVATION] {Character} 不在提升指南的养成计划里", character);
            return data;
        }

        // 2. 依次读三个页签
        using var icons = ItemIconRecognizerFactory.CreateConfigured();
        var reader = new CultivationPageReader(OcrFactory.Paddle, icons);
        var rows = new List<CultivationNeedRow>();
        foreach (var tab in Tabs)
        {
            await navigator.SwitchTabAsync(tab);
            using (var check = navigator.Capture())
            {
                if (CultivationPageReader.IsTabComplete(check, tab))
                {
                    diagnostics?.Save(check, tab + "-complete");
                    data.CompletedTabs.Add(tab);
                    _logger.LogInformation("[CULTIVATION] {Tab} 已完成，跳过", tab);
                    continue;
                }
            }

            await navigator.ScrollListToTopAsync();
            var step = 0;
            var first = navigator.Capture();
            diagnostics?.Save(first, $"{tab}-0");
            var tabRows = await CultivationTabScan.ReadAsync(tab, reader, first, async () =>
            {
                await navigator.ScrollListDownAsync();
                var frame = navigator.Capture();
                diagnostics?.Save(frame, $"{tab}-{++step}");
                return frame;
            }, logger: _logger);
            _logger.LogInformation("[CULTIVATION] {Tab}：{Count} 行", tab, tabRows.Count);
            rows.AddRange(tabRows);
        }

        // 3. 合并：已有只取一次，需要加总
        data.Rows = rows;
        data.Needs = CultivationNeedMerger.Merge(rows);
        foreach (var need in data.Needs)
        {
            _logger.LogInformation("[CULTIVATION] {Material}：{Held}/{Needed}，{Source}，{Status}",
                need.Material ?? "（未识别）", need.Held?.ToString() ?? "?", need.Needed?.ToString() ?? "?", need.Source.Text, need.Status);
        }

        return data;
    }
}
