using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace BetterGI.DataCollector;

/// <summary>
/// 找到的游戏窗口
/// </summary>
public sealed record GameWindowInfo(nint Handle, string ProcessName, int ProcessId)
{
    public bool IsAlive => NativeMethods.IsWindow(Handle);

    public bool IsForeground => NativeMethods.GetForegroundWindow() == Handle;

    public bool IsMinimized => NativeMethods.IsIconic(Handle);

    public (int Width, int Height) ClientSize =>
        NativeMethods.GetClientRect(Handle, out var rect)
            ? (rect.Right - rect.Left, rect.Bottom - rect.Top)
            : (0, 0);

    public double DpiScale
    {
        get
        {
            var dpi = NativeMethods.GetDpiForWindow(Handle);
            return dpi == 0 ? 1.0 : dpi / 96.0;
        }
    }
}

/// <summary>
/// 窗口查找，与 BetterGI 的 SystemControl 一致：按 UnityWndClass 枚举顶层可见窗口，再核对进程名，同会话优先
/// </summary>
public static class GameWindow
{
    public static GameWindowInfo? FindGame(IEnumerable<string> processNames)
    {
        var nameSet = new HashSet<string>(processNames, StringComparer.OrdinalIgnoreCase);
        var currentSession = Process.GetCurrentProcess().SessionId;
        GameWindowInfo? crossSession = null;
        GameWindowInfo? found = null;
        var buffer = new char[256];

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd))
            {
                return true;
            }

            var length = NativeMethods.GetClassName(hWnd, buffer, buffer.Length);
            var className = new string(buffer, 0, Math.Max(0, length));
            if (!string.Equals(className, "UnityWndClass", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var info = TryDescribe(hWnd, nameSet, out var sessionId);
            if (info == null)
            {
                return true;
            }

            if (sessionId == currentSession)
            {
                found = info;
                return false;
            }

            crossSession ??= info;
            return true;
        }, 0);

        return found ?? crossSession;
    }

    /// <summary>
    /// 自检用：取指定进程名下客户区最大的可见顶层窗口
    /// </summary>
    public static GameWindowInfo? FindLargestWindow(string processName)
    {
        var nameSet = new HashSet<string>([processName], StringComparer.OrdinalIgnoreCase);
        GameWindowInfo? best = null;
        var bestArea = 0L;

        NativeMethods.EnumWindows((hWnd, lParam) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd))
            {
                return true;
            }

            var info = TryDescribe(hWnd, nameSet, out var _);
            if (info == null)
            {
                return true;
            }

            var (w, h) = info.ClientSize;
            var area = (long)w * h;
            if (area > bestArea)
            {
                bestArea = area;
                best = info;
            }

            return true;
        }, 0);

        return best;
    }

    private static GameWindowInfo? TryDescribe(nint hWnd, HashSet<string> nameSet, out int sessionId)
    {
        sessionId = -1;
        NativeMethods.GetWindowThreadProcessId(hWnd, out var pid);
        try
        {
            using var process = Process.GetProcessById((int)pid);
            if (!nameSet.Contains(process.ProcessName))
            {
                return null;
            }

            sessionId = process.SessionId;
            return new GameWindowInfo(hWnd, process.ProcessName, process.Id);
        }
        catch (ArgumentException)
        {
            // 进程已退出
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // 跨会话或提权进程访问被拒
            return null;
        }
    }
}
