using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Interface;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.Common.Situation;

/// <summary>
/// BGI 连 4b：BGI 启动时、路线开头读不到 4b、跑着跑着连着问不到时，看 4b 地址（<c>SituationGuide</c> 的 server）通不通；
/// 不通就跑配置里的接 4b 命令（<c>SituationLink</c>，比如本机到 Spark 的 ssh 端口转发）把连接接上。
/// 起的进程归 BGI 管，BGI 退出时一起结束；不随 Windows 自启动（用户 2026-12-20）
/// </summary>
/// <param name="configService">配置</param>
/// <param name="logger">日志</param>
public sealed class SituationLink(IConfigService configService, ILogger<SituationLink> logger) : IHostedService, IDisposable
{
    /// <summary>起了接 4b 的命令后最多等几秒连上：ssh 一般 1～3 秒</summary>
    private const int LinkWaitSeconds = 15;

    /// <summary>同一时间只有一处在检测和接，免得起两条连接</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>BGI 退出时取消还在进行的检测</summary>
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>BGI 起的接 4b 进程；没起过为空</summary>
    private Process? _process;

    /// <summary>BGI 启动时在后台检测一次，不拖慢启动</summary>
    /// <param name="cancellationToken">宿主启动的取消令牌</param>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        EnsureInBackground("BGI 启动");
        return Task.CompletedTask;
    }

    /// <summary>BGI 退出：结束检测和接 4b 的进程</summary>
    /// <param name="cancellationToken">宿主停止的取消令牌</param>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _lifetime.Cancel();
        StopLink();
        return Task.CompletedTask;
    }

    /// <summary>在后台检测并接上，不等结果、不抛异常（结果写日志）</summary>
    /// <param name="why">为什么检测，写进日志</param>
    public void EnsureInBackground(string why) => _ = Task.Run(async () =>
    {
        try
        {
            await EnsureAsync(why, _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            // BGI 退出了
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[4b] 检测 4b 连接时出错（{Why}）", why);
        }
    });

    /// <summary>
    /// 看 4b 通不通，不通就跑接 4b 的命令并等它连上。没开 4b、参数不对返回 false（参数不对由跑路线时报）
    /// </summary>
    /// <param name="why">为什么检测，写进日志</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>4b 通了返回 true</returns>
    public async Task<bool> EnsureAsync(string why, CancellationToken ct)
    {
        SituationOptions? options;
        try
        {
            options = SituationOptions.Parse(configService.Get().PathingConditionConfig.SituationGuide);
        }
        catch (FormatException)
        {
            return false;
        }

        if (options == null)
        {
            return false;
        }

        await _gate.WaitAsync(ct);
        try
        {
            // 1. 本来就通
            var client = SituationClient.Create(options.Server);
            var model = await client.PingAsync(ct);
            if (model != null)
            {
                logger.LogInformation("[4b] 4b 通：{Model}（{Why}）", model, why);
                return true;
            }

            // 2. 不通：没配接 4b 的命令只能报；接的进程还在却不通，多半是那头的服务没开，重接没用
            var command = configService.Get().PathingConditionConfig.SituationLink;
            if (string.IsNullOrWhiteSpace(command))
            {
                logger.LogWarning("[4b] 4b 不通（{Server}），也没配接 4b 的命令（{Why}）", options.Server, why);
                return false;
            }

            if (_process is { HasExited: false })
            {
                logger.LogWarning("[4b] 4b 不通：连接进程还在，4b 那头没回话（{Why}）", why);
                return false;
            }

            // 3. 跑接 4b 的命令，每秒看一次，连上为止
            if (!StartLink(command, options.Server.Port))
            {
                return false;
            }

            for (var second = 1; second <= LinkWaitSeconds; second++)
            {
                await Task.Delay(1000, ct);
                model = await client.PingAsync(ct);
                if (model != null)
                {
                    logger.LogInformation("[4b] 接上 4b 了：{Model}，用了 {Seconds} 秒（{Why}）", model, second, why);
                    return true;
                }

                if (_process is { HasExited: true } exited)
                {
                    logger.LogWarning("[4b] 接 4b 的命令退出了（退出码 {Code}），4b 不通（{Why}）", exited.ExitCode, why);
                    return false;
                }
            }

            logger.LogWarning("[4b] 接 4b 的命令跑了 {Seconds} 秒还不通，连接进程留着（{Why}）", LinkWaitSeconds, why);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>把配置的命令换好端口、展开环境变量，拆成程序和参数</summary>
    /// <param name="command">配置里的接 4b 命令，程序路径有空格时用双引号括起来</param>
    /// <param name="port">4b 地址的端口，换掉命令里的 {port}</param>
    public static (string File, string Arguments) BuildCommand(string command, int port)
    {
        var text = Environment.ExpandEnvironmentVariables(
            command.Replace("{port}", port.ToString(CultureInfo.InvariantCulture))).Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end < 0)
            {
                throw new FormatException("接 4b 的命令少了一个双引号");
            }

            return (text[1..end], text[(end + 1)..].Trim());
        }

        var space = text.IndexOf(' ');
        return space < 0 ? (text, string.Empty) : (text[..space], text[(space + 1)..].Trim());
    }

    /// <summary>起接 4b 的进程：不开窗口，它的报错写进 BGI 日志</summary>
    /// <param name="command">配置里的接 4b 命令</param>
    /// <param name="port">4b 地址的端口</param>
    /// <returns>起成了返回 true</returns>
    private bool StartLink(string command, int port)
    {
        StopLink();
        try
        {
            var (file, arguments) = BuildCommand(command, port);
            var process = new Process
            {
                StartInfo = new ProcessStartInfo(file, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    logger.LogWarning("[4b] 接 4b 的命令说：{Line}", e.Data);
                }
            };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
            logger.LogInformation("[4b] 4b 不通，跑接 4b 的命令（进程 {Pid}）：{File}", process.Id, file);
            return true;
        }
        catch (Exception e) when (e is FormatException or Win32Exception or InvalidOperationException)
        {
            logger.LogWarning("[4b] 起不了接 4b 的命令：{Message}", e.Message);
            return false;
        }
    }

    /// <summary>结束 BGI 起的接 4b 进程（还在的话）</summary>
    private void StopLink()
    {
        if (_process == null)
        {
            return;
        }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                logger.LogInformation("[4b] 结束接 4b 的进程 {Pid}", _process.Id);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            // 已经退出或者结束不了，不影响 BGI
        }

        _process.Dispose();
        _process = null;
    }

    /// <summary>释放：结束接 4b 的进程</summary>
    public void Dispose()
    {
        _lifetime.Cancel();
        StopLink();
        _lifetime.Dispose();
        _gate.Dispose();
    }
}
