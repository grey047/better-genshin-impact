using System.Collections.Generic;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Pulonia.Models;

namespace BetterGenshinImpact.ViewModel.Pages;

/// <summary>
/// 任务计划页计划标题旁的“完成后”：编辑当前计划的 <see cref="PuloniaTaskPlan.CompletionAction"/>，
/// 选项与旧一条龙的“完成后操作”相同（<see cref="TaskCompletionAction"/>）。修改走文档的自动保存与撤销。
/// </summary>
public partial class PuloniaTaskPlanViewModel
{
    /// <summary>完成后操作下拉框的选项，与旧一条龙共用。</summary>
    public IReadOnlyList<string> CompletionActionOptions => TaskCompletionAction.All;

    /// <summary>当前计划的完成后操作；未设置时显示“无”，选择“无”时保存为空。</summary>
    public string SelectedCompletionAction
    {
        get => SelectedDocument?.Plan.CompletionAction ?? TaskCompletionAction.None;
        set
        {
            // 切换计划时下拉框可能先写回 null，不能据此清除设置
            if (value is null || SelectedDocument is not { } document)
                return;
            var action = value == TaskCompletionAction.None ? null : value;
            if (action == document.Plan.CompletionAction)
                return;
            document.ApplyMutation(() => document.Plan.CompletionAction = action, document.SelectedNode);
            NotifyCompletionActionChanged();
            StatusMessage = action is null
                ? "已取消完成后操作，将自动保存。"
                : $"计划成功跑完后将执行“{action}”；失败或取消时不执行。将自动保存。";
        }
    }

    /// <summary>计划切换、撤销或文档变化后同步完成后操作的显示。</summary>
    private void NotifyCompletionActionChanged() => OnPropertyChanged(nameof(SelectedCompletionAction));
}
