using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace BetterGenshinImpact.GameTask.Common;

/// <summary>
/// 任务完成后操作：旧一条龙与任务计划共用同一组选项和执行逻辑。
/// 选项值就是显示文字，旧一条龙配置和任务计划文件都直接保存这些文字。
/// </summary>
public static class TaskCompletionAction
{
    /// <summary>
    /// 不执行任何操作
    /// </summary>
    public const string None = "无";

    /// <summary>
    /// 关闭游戏
    /// </summary>
    public const string CloseGame = "关闭游戏";

    /// <summary>
    /// 关闭 BetterGI
    /// </summary>
    public const string CloseApp = "关闭软件";

    /// <summary>
    /// 关闭游戏和 BetterGI
    /// </summary>
    public const string CloseGameAndApp = "关闭游戏和软件";

    /// <summary>
    /// 关闭游戏后关机
    /// </summary>
    public const string PowerOff = "关机";

    /// <summary>
    /// 下拉框中的全部选项，按显示顺序排列
    /// </summary>
    public static IReadOnlyList<string> All { get; } = [None, CloseGame, CloseApp, CloseGameAndApp, PowerOff];

    /// <summary>
    /// 是否为支持的选项文字
    /// </summary>
    /// <param name="action">完成后操作文字</param>
    public static bool IsKnown(string? action) => action is not null && All.Contains(action);

    /// <summary>
    /// 是否需要执行操作：空值、“无”和未知文字都不执行
    /// </summary>
    /// <param name="action">完成后操作文字</param>
    public static bool HasAction(string? action) => action != None && IsKnown(action);

    /// <summary>
    /// 执行完成后操作；空值、“无”或未知文字时什么都不做
    /// </summary>
    /// <param name="completionAction">配置中的完成后操作</param>
    public static void Run(string? completionAction)
    {
        switch (completionAction)
        {
            case CloseGame:
                SystemControl.CloseGame();
                break;
            case CloseApp:
                Application.Current.Dispatcher.Invoke(() => { Application.Current.Shutdown(); });
                break;
            case CloseGameAndApp:
                SystemControl.CloseGame();
                Application.Current.Dispatcher.Invoke(() => { Application.Current.Shutdown(); });
                break;
            case PowerOff:
                SystemControl.CloseGame();
                SystemControl.Shutdown();
                break;
        }
    }
}
