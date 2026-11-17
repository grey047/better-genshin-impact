using System;
using System.Runtime.InteropServices;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.Common;

/// <summary>任务开始时有界调用的 Win32 激活尝试；只操作绑定窗口，不发送模拟按键或改变全局焦点设置。</summary>
internal static class GameWindowFocus
{
    /// <summary>尝试激活并回读真实前台；临时输入线程连接始终在返回前解除。</summary>
    internal static bool TryActivate(IGameWindow window)
    {
        if (!window.IsAlive) return false;
        if (!window.RequiresForeground)
        {
            if (window.IsMinimized) window.Activate();
            return !window.IsMinimized;
        }

        var handle = window.Handle;
        var targetThread = GetWindowThreadProcessId(handle, out var targetPid);
        if (targetThread == 0 || targetPid != window.ProcessId) return false;
        var before = GetForegroundWindow();
        if (before == handle && !window.IsMinimized) return true;
        ShowWindowAsync(handle, 9); // SW_RESTORE；不等待另一个线程处理窗口消息。
        var direct = SetForegroundWindow(handle);
        var attachedForeground = false;
        var attachedTarget = false;
        var currentThread = GetCurrentThreadId();
        var foregroundThread = GetWindowThreadProcessId(before, out var beforePid);
        try
        {
            // 后台启动未取得前台权限时，只在两个窗口仍响应的情况下短暂连接输入队列。
            if (GetForegroundWindow() != handle && IsResponsive(handle) && IsResponsive(before))
            {
                if (foregroundThread != 0 && foregroundThread != currentThread)
                    attachedForeground = AttachThreadInput(currentThread, foregroundThread, true);
                if (targetThread != currentThread && targetThread != foregroundThread)
                    attachedTarget = AttachThreadInput(currentThread, targetThread, true);
                SetForegroundWindow(handle);
            }
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(currentThread, targetThread, false);
            if (attachedForeground) AttachThreadInput(currentThread, foregroundThread, false);
        }

        var after = GetForegroundWindow();
        GetWindowThreadProcessId(after, out var afterPid);
        var confirmed = after == handle && !window.IsMinimized;
        TaskControl.Logger.LogInformation(
            "[GAME_STARTUP_FOCUS] targetPid={TargetPid} beforePid={BeforePid} afterPid={AfterPid} direct={Direct} attachForeground={AttachForeground} attachTarget={AttachTarget} confirmed={Confirmed}",
            targetPid, beforePid, afterPid, direct, attachedForeground, attachedTarget, confirmed);
        return confirmed;
    }

    /// <summary>避免连接无响应窗口的输入队列；WM_NULL 探测最多等待100毫秒。</summary>
    private static bool IsResponsive(nint handle) => handle != 0 &&
        SendMessageTimeout(handle, 0, 0, 0, 2, 100, out _) != 0;

    /// <summary>回读当前前台窗口。</summary>
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    /// <summary>查询窗口线程和进程身份。</summary>
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);
    /// <summary>查询调用线程身份。</summary>
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    /// <summary>异步还原本次目标窗口。</summary>
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(nint handle, int command);
    /// <summary>请求系统将目标置前，返回值不替代前台回读。</summary>
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint handle);
    /// <summary>短暂连接或分离同桌面的输入线程。</summary>
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint thread, uint target, [MarshalAs(UnmanagedType.Bool)] bool attach);
    /// <summary>有超时的窗口响应探测。</summary>
    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeout(nint handle, uint message, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);
}
