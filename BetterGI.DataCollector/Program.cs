using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace BetterGI.DataCollector;

/// <summary>
/// 原神训练数据采集：玩游戏时在后台记录截图和键鼠，不需要启动 BetterGI。
/// 用法：
///   BetterGI.DataCollector.exe              正常采集（默认找到游戏窗口就开始录）
///   BetterGI.DataCollector.exe --snapshot   截一张图检查截图方式是否正常，然后退出
///   --window 进程名                         改为采集指定进程的最大窗口（自检用）
///   --duration 秒数                         运行指定秒数后自动结束
///   --no-elevate                            不自动以管理员身份重启
/// </summary>
public static class Program
{
    private static readonly ManualResetEventSlim Wake = new();
    private static readonly ManualResetEventSlim Exited = new();
    private static NativeMethods.ConsoleCtrlHandler? _ctrlHandler;
    private static volatile bool _quit;
    private static int _toggleRequests;

    [STAThread]
    public static int Main(string[] args)
    {
        // 物理像素坐标，客户区尺寸与截图尺寸一致；必须在创建任何窗口之前设置
        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        Console.OutputEncoding = Encoding.UTF8;
        var snapshot = args.Contains("--snapshot", StringComparer.OrdinalIgnoreCase);
        var noElevate = args.Contains("--no-elevate", StringComparer.OrdinalIgnoreCase);
        var windowIndex = Array.FindIndex(args, a => string.Equals(a, "--window", StringComparison.OrdinalIgnoreCase));
        var windowOverride = windowIndex >= 0 && windowIndex + 1 < args.Length ? args[windowIndex + 1] : null;
        var durationIndex = Array.FindIndex(args, a => string.Equals(a, "--duration", StringComparison.OrdinalIgnoreCase));
        TimeSpan? duration = durationIndex >= 0 && durationIndex + 1 < args.Length
                             && double.TryParse(args[durationIndex + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : null;

        CollectorConfig config;
        try
        {
            config = CollectorConfig.LoadOrCreate(AppContext.BaseDirectory);
            Directory.CreateDirectory(config.OutputRoot);
        }
        catch (Exception ex)
        {
            Log($"读取 {CollectorConfig.FileName} 失败：{ex.Message}");
            return 1;
        }

        if (!snapshot && !noElevate && !IsElevated())
        {
            if (TryRelaunchElevated(args))
            {
                return 0;
            }

            Log("警告：未以管理员身份运行。原神以管理员权限运行，此时游戏在前台的键鼠输入收不到。");
        }

        NativeMethods.timeBeginPeriod(1);
        try
        {
            return snapshot ? RunSnapshot(config, windowOverride) : RunCollector(config, windowOverride, duration);
        }
        finally
        {
            NativeMethods.timeEndPeriod(1);
        }
    }

    private static int RunCollector(CollectorConfig config, string? windowOverride, TimeSpan? duration)
    {
        var runWatch = Stopwatch.StartNew();
        _ctrlHandler = OnConsoleCtrl;
        NativeMethods.SetConsoleCtrlHandler(_ctrlHandler, true);

        Log("BetterGI 训练数据采集");
        Log($"数据目录：{config.OutputRoot}");
        Log(config.IsPng
            ? $"截图：{config.CaptureMode}，{config.FramesPerSecond:0.#} 帧/秒，保存为 {config.OutputWidth}×{config.OutputHeight} PNG（无损）"
            : $"截图：{config.CaptureMode}，{config.FramesPerSecond:0.#} 帧/秒，保存为 {config.OutputWidth}×{config.OutputHeight} JPEG（质量 {config.JpegQuality}）");
        Log($"热键（仅游戏在前台时生效）：{config.ToggleHotkey} 开始/暂停，{config.DiscardHotkey} 丢弃最近 {config.DiscardSeconds} 秒");
        Log("只在游戏窗口处于前台时记录截图和键鼠；切到其他窗口时自动暂停。按 Ctrl+C 或关闭本窗口结束。");

        using var input = new InputRecorder(config);
        input.HotkeyPressed += OnHotkey;
        try
        {
            input.Start();
        }
        catch (Exception ex)
        {
            Log($"键鼠采集启动失败：{ex.Message}");
            return 1;
        }

        var wantRecording = config.AutoStart;
        RecordingSession? session = null;
        GameWindowInfo? game = null;
        var waitingLogged = false;
        var statusWatch = Stopwatch.StartNew();
        var diskWatch = Stopwatch.StartNew();

        void StopSession(string reason)
        {
            if (session == null)
            {
                return;
            }

            input.Detach();
            session.Stop(reason);
            Log($"录制结束（{reason}）：{Summary(session)}，目录 {session.Directory}");
            session = null;
        }

        try
        {
            while (!_quit)
            {
                if (duration is { } limit && runWatch.Elapsed >= limit)
                {
                    break;
                }

                if (game == null || !game.IsAlive)
                {
                    StopSession("游戏窗口已关闭");
                    game = windowOverride != null
                        ? GameWindow.FindLargestWindow(windowOverride)
                        : GameWindow.FindGame(config.GameProcessNames);
                    input.HotkeyWindow = game?.Handle ?? 0;
                    if (game == null)
                    {
                        if (!waitingLogged)
                        {
                            Log("等待游戏窗口……");
                            waitingLogged = true;
                        }

                        WaitTick(2000);
                        continue;
                    }

                    waitingLogged = false;
                    var (w, h) = game.ClientSize;
                    Log($"找到游戏窗口：{game.ProcessName}（PID {game.ProcessId}），客户区 {w}×{h}");
                    if (w > 0 && h > 0 && Math.Abs(w * 9 - h * 16) > 16)
                    {
                        Log("提示：游戏画面不是 16:9，保存时会被拉伸到训练尺寸，建议改成 1920×1080 等 16:9 分辨率。");
                    }
                }

                if (Interlocked.Exchange(ref _toggleRequests, 0) % 2 == 1)
                {
                    wantRecording = !wantRecording;
                    Beep(wantRecording ? 1200 : 600);
                }

                if (wantRecording && session == null)
                {
                    if (!HasFreeSpace(config, out var freeGb))
                    {
                        Log($"磁盘剩余 {freeGb:0.0} GB，低于 {config.MinFreeDiskGb} GB，不开始录制。");
                        wantRecording = false;
                    }
                    else
                    {
                        try
                        {
                            session = RecordingSession.Start(config, game);
                            input.Attach(session);
                            Log($"开始录制：{session.Directory}");
                            statusWatch.Restart();
                        }
                        catch (Exception ex)
                        {
                            Log($"开始录制失败：{ex.Message}");
                            session = null;
                            wantRecording = false;
                        }
                    }
                }
                else if (!wantRecording && session != null)
                {
                    StopSession("热键暂停");
                }

                if (session != null)
                {
                    var fault = session.Fault ?? session.FrameRecorder.Fault;
                    if (fault != null)
                    {
                        StopSession(fault);
                        wantRecording = false;
                    }
                    else if (diskWatch.ElapsedMilliseconds >= 30_000)
                    {
                        diskWatch.Restart();
                        if (!HasFreeSpace(config, out var freeGb))
                        {
                            StopSession($"磁盘剩余 {freeGb:0.0} GB");
                            wantRecording = false;
                        }
                    }

                    if (session != null && statusWatch.ElapsedMilliseconds >= 60_000)
                    {
                        statusWatch.Restart();
                        Log($"录制中：{Summary(session)}{(session.FrameRecorder.GameForeground ? "" : "（游戏不在前台，已暂停记录）")}");
                    }
                }

                WaitTick(500);
            }
        }
        finally
        {
            StopSession("程序退出");
            Exited.Set();
        }

        return 0;
    }

    private static int RunSnapshot(CollectorConfig config, string? windowOverride)
    {
        var game = windowOverride != null
            ? GameWindow.FindLargestWindow(windowOverride)
            : GameWindow.FindGame(config.GameProcessNames);
        if (game == null)
        {
            Log(windowOverride != null ? $"找不到进程 {windowOverride} 的窗口" : "找不到游戏窗口，请先启动原神");
            return 1;
        }

        var (w, h) = game.ClientSize;
        Log($"窗口：{game.ProcessName}（PID {game.ProcessId}），客户区 {w}×{h}，截图方式 {config.CaptureMode}");
        using var capture = FrameRecorder.StartCapture(config, game.Handle);
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < 5000)
        {
            using var frame = capture.Capture();
            if (frame != null && !frame.Frame.Empty())
            {
                using var bgr = frame.Frame.Channels() == 4 ? frame.Frame.CvtColor(ColorConversionCodes.BGRA2BGR) : null;
                var src = bgr ?? frame.Frame;
                var encoded = FrameRecorder.Encode(config, src, [(int)ImwriteFlags.JpegQuality, config.JpegQuality]);
                var path = Path.Combine(config.OutputRoot, $"snapshot-{DateTime.Now:yyyyMMdd-HHmmss}{config.ImageExtension}");
                File.WriteAllBytes(path, encoded);

                var mean = Cv2.Mean(src);
                var brightness = (mean.Val0 + mean.Val1 + mean.Val2) / 3;
                Log($"截图成功：原图 {src.Width}×{src.Height}，已保存 {path}，平均亮度 {brightness:0.0}");
                if (brightness < 3)
                {
                    Log("画面几乎全黑：截图方式可能不适用，可在 collector.json 里把 CaptureMode 换成 BitBlt 或 WindowsGraphicsCapture 再试。");
                    return 2;
                }

                return 0;
            }

            Thread.Sleep(100);
        }

        Log("5 秒内没有拿到画面：游戏窗口可能被最小化，或者截图方式不适用。");
        return 2;
    }

    private static void OnHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.Toggle:
                Interlocked.Increment(ref _toggleRequests);
                Wake.Set();
                break;
            case HotkeyAction.Discard:
                Log("已标记丢弃最近一段数据");
                Beep(900, 2);
                break;
        }
    }

    private static bool OnConsoleCtrl(uint ctrlType)
    {
        _quit = true;
        Wake.Set();
        if (ctrlType is NativeMethods.CTRL_CLOSE_EVENT or NativeMethods.CTRL_LOGOFF_EVENT or NativeMethods.CTRL_SHUTDOWN_EVENT)
        {
            // 关窗时系统只给几秒，等主循环把数据写完再返回
            Exited.Wait(TimeSpan.FromSeconds(4.5));
        }

        return true;
    }

    private static void WaitTick(int milliseconds)
    {
        Wake.Wait(milliseconds);
        Wake.Reset();
    }

    private static string Summary(RecordingSession session)
    {
        var duration = TimeSpan.FromMilliseconds(session.ElapsedMs(Stopwatch.GetTimestamp()));
        return $"时长 {duration:hh\\:mm\\:ss}，截图 {session.Frames}，键鼠事件 {session.InputEvents}，丢弃标记 {session.Discards}";
    }

    private static bool HasFreeSpace(CollectorConfig config, out double freeGb)
    {
        var root = Path.GetPathRoot(config.OutputRoot);
        freeGb = root == null ? double.MaxValue : new DriveInfo(root).AvailableFreeSpace / 1024d / 1024 / 1024;
        return freeGb >= config.MinFreeDiskGb;
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool TryRelaunchElevated(string[] args)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                Arguments = string.Join(" ", args.Select(a => $"\"{a}\"")),
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
            });
            return true;
        }
        catch (Win32Exception)
        {
            // 用户取消了 UAC
            return false;
        }
    }

    private static void Beep(int frequency, int times = 1)
    {
        Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < times; i++)
                {
                    Console.Beep(frequency, 120);
                }
            }
            catch (Exception)
            {
                // 没有蜂鸣设备时忽略
            }
        });
    }

    private static void Log(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
}
