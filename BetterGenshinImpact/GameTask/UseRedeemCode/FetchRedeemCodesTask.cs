using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Infrastructure.Network;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.UseRedeemCode;

/// <summary>
/// 更新兑换码表：从公开来源取国际服兑换码，把本地码表里还没有的追加进去。
/// 不操作游戏，也不判断码是否有效；之后的兑换步骤（小号兑换脚本或原生兑换）读取码表并由游戏给出结果。
/// </summary>
[SoloTaskInfo(TaskId, "更新兑换码表", Description = "从公开来源获取国际服兑换码，新码追加到本地码表 LocalAutoCode\\codes.txt。",
    Group = "工具", Order = 421, WaitForMainUi = false)]
public class FetchRedeemCodesTask : ISoloTask<NoParam, NoData>
{
    /// <summary>
    /// 任务标识
    /// </summary>
    public const string TaskId = "fetch_redeem_codes";

    /// <summary>
    /// 原因码：所有来源都没取到数据
    /// </summary>
    public const string AllSourcesFailedReason = "redeem_code_sources_failed";

    private static readonly ILogger _logger = App.GetLogger<FetchRedeemCodesTask>();

    /// <summary>
    /// 创建更新兑换码表任务。注册表要求构造函数接收运行环境；本任务只做网络和文件操作，不使用它。
    /// </summary>
    /// <param name="runtime">运行环境（未使用）</param>
    public FetchRedeemCodesTask(GameRuntime runtime)
    {
    }

    /// <summary>
    /// 依次请求各来源，合并候选码后追加到本地码表
    /// </summary>
    /// <param name="param">无参数</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>至少一个来源成功时返回 Success（消息里列出新增码和失败来源）；全部失败返回 Failed</returns>
    public async Task<SoloTaskResult<NoData>> RunAsync(NoParam param, CancellationToken ct)
    {
        var client = App.ServiceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.GameApi);
        var now = DateTimeOffset.Now;
        var candidates = new List<string>();
        var failedSources = new List<string>();

        // 1. 逐个来源请求并解析；网络或格式错误只记该来源失败
        foreach (var source in RedeemCodeSources.All)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
                request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                using var response = await client.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadAsStringAsync(ct);
                var codes = new List<string>(source.Parse(body, now));
                candidates.AddRange(codes);
                _logger.LogInformation("[CODE_FEED] {Source}：{Count} 个候选码", source.Name, codes.Count);
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or InvalidCastException or ArgumentException
                                          || e is TaskCanceledException && !ct.IsCancellationRequested)
            {
                failedSources.Add(source.Name);
                _logger.LogWarning("[CODE_FEED] {Source} 获取失败：{Message}", source.Name, e.Message);
            }
        }

        if (failedSources.Count == RedeemCodeSources.All.Count)
        {
            return SoloTaskResult.Failed(AllSourcesFailedReason, "所有兑换码来源都获取失败，码表未改动");
        }

        // 2. 只追加码表里还没有的码，旧内容不动
        var path = LocalRedeemCodeFile.DefaultPath;
        var added = LocalRedeemCodeFile.AppendNewCodes(path, candidates);
        var addedText = added.Count == 0 ? "没有新码" : $"新增 {added.Count} 个：{string.Join("、", added)}";
        var failedText = failedSources.Count == 0 ? string.Empty : $"；获取失败的来源：{string.Join("、", failedSources)}";
        _logger.LogInformation("[CODE_FEED] {Added}{Failed}（码表 {Path}）", addedText, failedText, path);
        return SoloTaskResult.Success(addedText + failedText);
    }
}
