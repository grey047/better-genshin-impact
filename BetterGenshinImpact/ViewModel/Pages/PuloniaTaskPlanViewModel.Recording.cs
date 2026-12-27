using BetterGenshinImpact.Pulonia.Models;

namespace BetterGenshinImpact.ViewModel.Pages;

/// <summary>
/// 任务计划页计划标题旁的“录像”，编辑 <see cref="PuloniaTaskPlan.RecordVideo"/>。修改走文档的自动保存与撤销。
/// </summary>
public partial class PuloniaTaskPlanViewModel
{
    /// <summary>当前计划开没开录像模式（<see cref="PuloniaTaskPlan.RecordVideo"/>）；只管本计划自己的任务。</summary>
    public bool RecordsVideo
    {
        get => SelectedDocument?.Plan.RecordVideo ?? false;
        set
        {
            if (SelectedDocument is not { } document || value == document.Plan.RecordVideo)
                return;
            document.ApplyMutation(() => document.Plan.RecordVideo = value, document.SelectedNode);
            NotifyRecordingChanged();
            StatusMessage = value
                ? "已开启录像：本计划的任务从头录到尾，存在日志目录的 recordings 里，一小时约 5 GB。将自动保存。"
                : "已关闭录像，将自动保存。";
        }
    }

    /// <summary>计划切换、撤销或文档变化后同步录像开关的显示。</summary>
    private void NotifyRecordingChanged() => OnPropertyChanged(nameof(RecordsVideo));
}
