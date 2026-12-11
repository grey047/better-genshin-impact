using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 路线卡死时自动保存调试截图，不需要开关：检测到卡死就开始，脱困过程中每秒一张，脱困结束再存一张。
/// 截图放在日志目录下的 stuck-debug-{进程号}，文件名带时间、路线名和这条路线第几次卡死，方便事后对着日志看卡在哪里。
/// 每个进程最多存 <see cref="MaxImagesPerProcess"/> 张，避免长时间运行占满磁盘。
/// </summary>
public sealed class StuckDiagnostics : IAsyncDisposable
{
    /// <summary>每个进程最多保存的截图数</summary>
    private const int MaxImagesPerProcess = 600;

    /// <summary>一次卡死最多保存的截图数（脱困最长约 25 秒）</summary>
    private const int MaxImagesPerEvent = 40;

    /// <summary>脱困过程中两张截图的间隔（毫秒）</summary>
    private const int IntervalMs = 1000;

    /// <summary>JPEG 质量：够看清画面，单张约几百 KB</summary>
    private const int JpegQuality = 90;

    /// <summary>本进程已保存（或正在保存）的截图数</summary>
    private static int _imageCount;

    /// <summary>截图所用的运行环境</summary>
    private readonly GameRuntime _runtime;

    /// <summary>本次卡死的文件名前缀：时间-路线-卡死次数</summary>
    private readonly string _prefix;

    /// <summary>停止后台截图</summary>
    private readonly CancellationTokenSource _stop;

    /// <summary>后台每秒截图的循环</summary>
    private readonly Task _loop;

    /// <summary>本次卡死已保存的截图序号</summary>
    private int _sequence;

    private StuckDiagnostics(GameRuntime runtime, string prefix, CancellationToken ct)
    {
        _runtime = runtime;
        _prefix = prefix;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>本进程的截图目录：日志目录下的 stuck-debug-{进程号}</summary>
    public static string OutputDirectory => AppPaths.LogPath("stuck-debug-" + Environment.ProcessId);

    /// <summary>
    /// 检测到卡死时调用：立即开始后台截图，直到返回的对象被释放（脱困结束）
    /// </summary>
    /// <param name="runtime">运行环境</param>
    /// <param name="routeName">路线文件名或路线名</param>
    /// <param name="stuckCount">这条路线第几次卡死</param>
    /// <param name="ct">路线的取消令牌</param>
    /// <returns>截图会话；截图数已满或目录建不了时返回 null，不影响脱困</returns>
    public static StuckDiagnostics? Start(GameRuntime runtime, string routeName, int stuckCount, CancellationToken ct)
    {
        if (Volatile.Read(ref _imageCount) >= MaxImagesPerProcess)
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(OutputDirectory);
        }
        catch (Exception e)
        {
            Logger.LogWarning("[卡死截图] 无法创建目录 {Directory}：{Message}", OutputDirectory, e.Message);
            return null;
        }

        var prefix = BuildPrefix(routeName, stuckCount);
        Logger.LogInformation("[卡死截图] 开始保存：{Directory}\\{Prefix}-*.jpg", OutputDirectory, prefix);
        return new StuckDiagnostics(runtime, prefix, ct);
    }

    /// <summary>
    /// 只存一张（例如连续卡死、放弃这次路线时）
    /// </summary>
    /// <param name="runtime">运行环境</param>
    /// <param name="routeName">路线文件名或路线名</param>
    /// <param name="stuckCount">这条路线第几次卡死</param>
    public static void Snapshot(GameRuntime runtime, string routeName, int stuckCount)
    {
        if (Volatile.Read(ref _imageCount) >= MaxImagesPerProcess)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(OutputDirectory);
            using var region = runtime.CaptureToRectArea();
            var path = Path.Combine(OutputDirectory, BuildPrefix(routeName, stuckCount) + "-放弃.jpg");
            if (TrySave(region.SrcMat, path))
            {
                Logger.LogInformation("[卡死截图] 已保存：{Path}", path);
            }
        }
        catch (Exception e)
        {
            Logger.LogWarning("[卡死截图] 保存失败：{Message}", e.Message);
        }
    }

    /// <summary>
    /// 脱困结束：停止后台截图并补存一张脱困后的画面
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }

        CaptureOne("脱困后");
        _stop.Dispose();
        Logger.LogInformation("[卡死截图] 本次保存 {Count} 张", _sequence);
    }

    /// <summary>后台循环：立即存第一张，之后每秒一张，直到停止或达到本次上限</summary>
    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested && _sequence < MaxImagesPerEvent)
        {
            CaptureOne(_sequence == 0 ? "卡住" : "脱困中");
            await Task.Delay(IntervalMs, _stop.Token);
        }
    }

    /// <summary>截一张并保存，失败只记日志</summary>
    /// <param name="label">画面所处阶段</param>
    private void CaptureOne(string label)
    {
        try
        {
            using var region = _runtime.CaptureToRectArea();
            var path = Path.Combine(OutputDirectory, $"{_prefix}-{_sequence + 1:D2}-{label}.jpg");
            if (TrySave(region.SrcMat, path))
            {
                _sequence++;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Logger.LogWarning("[卡死截图] 截图失败：{Message}", e.Message);
        }
    }

    /// <summary>
    /// 占用一个名额后编码成 JPEG 写盘。OpenCV 的 ImWrite 不支持非 ASCII 路径（路线名是中文），所以先编码再自己写文件
    /// </summary>
    /// <param name="image">画面</param>
    /// <param name="path">保存路径</param>
    /// <returns>是否已保存</returns>
    private static bool TrySave(Mat image, string path)
    {
        if (Interlocked.Increment(ref _imageCount) > MaxImagesPerProcess)
        {
            return false;
        }

        Cv2.ImEncode(".jpg", image, out var jpg, [(int)ImwriteFlags.JpegQuality, JpegQuality]);
        File.WriteAllBytes(path, jpg);
        return true;
    }

    /// <summary>文件名前缀：时间-路线名（去掉扩展名和文件名不允许的字符）-卡死次数</summary>
    /// <param name="routeName">路线文件名或路线名</param>
    /// <param name="stuckCount">第几次卡死</param>
    private static string BuildPrefix(string routeName, int stuckCount)
    {
        var name = Path.GetFileNameWithoutExtension(routeName ?? string.Empty);
        var invalid = Path.GetInvalidFileNameChars();
        name = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "未知路线";
        }

        return $"{DateTime.Now:yyyyMMdd-HHmmss}-{name}-卡死{stuckCount}";
    }
}
