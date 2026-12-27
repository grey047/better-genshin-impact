using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Infrastructure.Network;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.AutoPathing.GuidedWalk;

/// <summary>
/// 带路服务的客户端：发一张画面和位置，收一个方向。服务里用什么模型、怎么选路，BGI 都不管
/// </summary>
/// <param name="http">HTTP 客户端</param>
/// <param name="server">服务地址</param>
public sealed class GuidedWalkClient(HttpClient http, Uri server)
{
    /// <summary>一次提问最多等多久：再晚的回答已经没用了</summary>
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);

    /// <summary>用程序统一注册的客户端创建</summary>
    /// <param name="server">服务地址</param>
    public static GuidedWalkClient Create(Uri server) => new(CreateHttpClient(), server);

    /// <summary>问一次往哪走</summary>
    /// <param name="request">画面和位置</param>
    /// <param name="ct">取消令牌</param>
    public async Task<GuidedWalkAnswer> AskAsync(GuidedWalkRequest request, CancellationToken ct)
    {
        var text = await PostAsync("step", request, ct);
        return JsonConvert.DeserializeObject<GuidedWalkAnswer>(text) ?? throw new HttpRequestException("带路服务回答是空的");
    }

    /// <summary>告诉服务这一趟结束了和结果，让它把记忆清掉、把结果记下来</summary>
    /// <param name="run">这一趟的名字</param>
    /// <param name="result">结果</param>
    /// <param name="ct">取消令牌</param>
    public Task EndAsync(string run, GuidedWalkResult result, CancellationToken ct) => PostAsync("end", new { run, result }, ct);

    /// <summary>发一个 JSON，返回回答的正文；超时按超时异常抛出，和用户取消分开</summary>
    private async Task<string> PostAsync(string path, object body, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AskTimeout);
        try
        {
            using var content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json");
            using var response = await http.PostAsync(new Uri(server, path), content, timeout.Token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("带路服务没有及时回答");
        }
    }

    /// <summary>取程序统一注册的普通客户端</summary>
    private static HttpClient CreateHttpClient() =>
        App.GetService<IHttpClientFactory>()!.CreateClient(HttpClientNames.Default);
}
