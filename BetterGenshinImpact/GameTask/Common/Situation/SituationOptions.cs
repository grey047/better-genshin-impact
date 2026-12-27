using System;
using System.Globalization;

namespace BetterGenshinImpact.GameTask.Common.Situation;

/// <summary>
/// 4b 一直看（第二轮）的参数，写在配置的 <c>PathingConditionConfig.SituationGuide</c> 里，例如 <c>server=http://127.0.0.1:8024;seconds=20</c>。
/// 地址不写死在代码里。只收本机地址：发出去的画面带 UID，服务在别的机器上时用隧道接到本机
/// </summary>
/// <param name="Server">问答服务的地址，只能是本机</param>
/// <param name="Seconds">一次接手最多多少秒，到了交还 BGI</param>
public sealed record SituationOptions(Uri Server, int Seconds)
{
    /// <summary>没写 seconds 时一次接手最多多少秒（第二轮的定义：最多 20 秒）</summary>
    private const int DefaultSeconds = 20;

    /// <summary>解析配置；没填返回 null（不看）；写法不对、不是本机地址抛异常</summary>
    /// <param name="text">用分号隔开的 名字=值</param>
    public static SituationOptions? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        Uri? server = null;
        var seconds = DefaultSeconds;
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var split = part.IndexOf('=');
            if (split <= 0)
            {
                throw new FormatException($"4b 一直看的参数写法不对：{part}，应为 名字=值");
            }

            var value = part[(split + 1)..].Trim();
            switch (part[..split].Trim().ToLowerInvariant())
            {
                case "server":
                    server = new Uri(value, UriKind.Absolute);
                    break;
                case "seconds":
                    seconds = int.Parse(value, CultureInfo.InvariantCulture);
                    break;
                default:
                    throw new FormatException($"不认识的 4b 一直看参数：{part}");
            }
        }

        if (server == null)
        {
            throw new FormatException("4b 一直看的参数里没有写服务地址（server=http://…）");
        }

        // file:// 也算本机，所以协议一起查
        if (!server.IsLoopback || server.Scheme != Uri.UriSchemeHttp && server.Scheme != Uri.UriSchemeHttps)
        {
            throw new FormatException($"4b 一直看只能用本机地址，不接受 {server}");
        }

        return new SituationOptions(server, seconds);
    }
}
