using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Infrastructure.Network;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.Common.Situation;

/// <summary>
/// 发给 4b 的一问（第三轮的定义）：只发 BGI 确实知道的。按键、血量练习里没有，现在不发
/// </summary>
public sealed class SituationRequest
{
    /// <summary>任务：farm 锄地 / travel 赶路 / gather 采集</summary>
    [JsonProperty("task")]
    public string Task { get; init; } = string.Empty;

    /// <summary>阶段：travel 赶路 / fight 战斗 / fight_done BGI 刚判打完</summary>
    [JsonProperty("phase")]
    public string Phase { get; init; } = string.Empty;

    /// <summary>人的状态：climbing 在爬墙 / gliding 在滑翔 / swimming 在游泳 / falling 在下落；都不是就不发。只是事实，不是说爬错了</summary>
    [JsonProperty("state", NullValueHandling = NullValueHandling.Ignore)]
    public string? State { get; init; }

    /// <summary>BGI 的判定，只有 stuck 疑似卡死；没有就不发</summary>
    [JsonProperty("judgment", NullValueHandling = NullValueHandling.Ignore)]
    public string? Judgment { get; init; }

    /// <summary>赶路时下一个点在镜头的哪边、多远；不是在走向一个点、或者没认出自己在哪就不发</summary>
    [JsonProperty("target", NullValueHandling = NullValueHandling.Ignore)]
    public SituationTarget? Target { get; init; }

    /// <summary>yolo 在"现在"那张上看到几只怪（置信度不低于 0.4）；认不了就不发</summary>
    [JsonProperty("yolo_enemies", NullValueHandling = NullValueHandling.Ignore)]
    public int? YoloEnemies { get; init; }

    /// <summary>接手时：这次接手里已经照做过的 4b 原话，最近 3 条，旧的在前（见 <see cref="SituationTried"/>）；没接手时不发</summary>
    [JsonProperty("tried", NullValueHandling = NullValueHandling.Ignore)]
    public IReadOnlyList<SituationTriedStep>? Tried { get; init; }

    /// <summary>接手时：这次接手已经多少秒（整数）；没接手时不发</summary>
    [JsonProperty("taken_s", NullValueHandling = NullValueHandling.Ignore)]
    public int? TakenSeconds { get; init; }

    /// <summary>3 张 960×540 JPEG 的 base64，旧的在前：约 2 秒前、1 秒前、现在</summary>
    [JsonProperty("images")]
    public IReadOnlyList<string> Images { get; init; } = [];
}

/// <summary>
/// 4b 问答服务的客户端：读回话写法、问一句。服务里用什么模型 BGI 不管
/// </summary>
/// <param name="http">HTTP 客户端</param>
/// <param name="server">服务地址</param>
public sealed class SituationClient(HttpClient http, Uri server)
{
    /// <summary>一次提问最多等多久：一问约 0.4 秒，再晚的回答已经过时了</summary>
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);

    /// <summary>用程序统一注册的客户端创建</summary>
    /// <param name="server">服务地址</param>
    public static SituationClient Create(Uri server) =>
        new(App.GetService<IHttpClientFactory>()!.CreateClient(HttpClientNames.Default), server);

    /// <summary>读回话的写法（answer_grammar.json）</summary>
    /// <param name="ct">取消令牌</param>
    public async Task<SituationGrammar> GetGrammarAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AskTimeout);
        try
        {
            var text = await http.GetStringAsync(new Uri(server, "grammar"), timeout.Token);
            return SituationGrammar.FromJson(text);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("4b 问答服务没有及时给回话写法");
        }
    }

    /// <summary>问一句，返回 4b 的原话。服务说字段不对（400）、模型没回（502）、超时都抛异常，算故障</summary>
    /// <param name="request">这一问</param>
    /// <param name="ct">取消令牌</param>
    public async Task<(string Answer, int Ms)> AskAsync(SituationRequest request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AskTimeout);
        try
        {
            using var content = new StringContent(JsonConvert.SerializeObject(request), Encoding.UTF8, "application/json");
            using var response = await http.PostAsync(new Uri(server, "situ"), content, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"4b 问答服务回 {(int)response.StatusCode}：{Shorten(text)}");
            }

            var body = JObject.Parse(text);
            var answer = body["answer"]?.ToString() ?? throw new HttpRequestException("4b 问答服务的回答里没有 answer");
            return (answer, body["ms"]?.Value<int>() ?? 0);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("4b 问答服务没有及时回答");
        }
    }

    /// <summary>看服务在不在：GET / 回 {"ok": true, "model": …}。在就返回模型名，不在、超时、回的不对都返回 null，不抛异常</summary>
    /// <param name="ct">取消令牌</param>
    public async Task<string?> PingAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AskTimeout);
        try
        {
            var body = JObject.Parse(await http.GetStringAsync(server, timeout.Token));
            return body["ok"]?.Value<bool>() == true ? body["model"]?.ToString() ?? string.Empty : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or FormatException or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>出错的正文太长时截一段，记日志用</summary>
    private static string Shorten(string text) => text.Length <= 200 ? text : text[..200];
}
