using System;
using System.Globalization;

namespace BetterGenshinImpact.GameTask.AutoPathing.GuidedWalk;

/// <summary>
/// 带路的参数，写在路线点的 action_params 里，例如 <c>server=http://127.0.0.1:8022;mode=eyes;seconds=90</c>。
/// 地址不写死在代码里：换端口只改路线文件。
/// 只收本机地址：发出去的画面带 UID，别人分享的路线不能让它发到外面。服务在别的机器上时，用隧道接到本机
/// </summary>
/// <param name="Server">带路服务的地址，只能是本机</param>
/// <param name="Mode">交给服务的模式名，BGI 不解释（练习时用来区分"看图"和"不看图"两种走法）</param>
/// <param name="Seconds">最多走多少秒，到时间就算没走到</param>
/// <param name="ArriveMeters">离目标多近算走到（米）</param>
public sealed record GuidedWalkOptions(Uri Server, string Mode, int Seconds, double ArriveMeters)
{
    /// <summary>没写 seconds 时最多走多少秒</summary>
    private const int DefaultSeconds = 90;

    /// <summary>没写 arrive 时离目标多近算走到（米），和普通途经点差不多</summary>
    private const double DefaultArriveMeters = 3;

    /// <summary>解析 action_params；没写服务地址、地址不对或不是本机就抛异常</summary>
    /// <param name="actionParams">用分号隔开的 名字=值</param>
    public static GuidedWalkOptions Parse(string? actionParams)
    {
        Uri? server = null;
        var mode = string.Empty;
        var seconds = DefaultSeconds;
        var arrive = DefaultArriveMeters;
        foreach (var part in (actionParams ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var split = part.IndexOf('=');
            if (split <= 0)
            {
                throw new FormatException($"带路参数写法不对：{part}，应为 名字=值");
            }

            var value = part[(split + 1)..].Trim();
            switch (part[..split].Trim().ToLowerInvariant())
            {
                case "server":
                    server = new Uri(value, UriKind.Absolute);
                    break;
                case "mode":
                    mode = value;
                    break;
                case "seconds":
                    seconds = int.Parse(value, CultureInfo.InvariantCulture);
                    break;
                case "arrive":
                    arrive = double.Parse(value, CultureInfo.InvariantCulture);
                    break;
                default:
                    throw new FormatException($"不认识的带路参数：{part}");
            }
        }

        if (server == null)
        {
            throw new FormatException("带路参数里没有写服务地址（server=http://…）");
        }

        // file:// 也算本机，所以协议一起查
        if (!server.IsLoopback || server.Scheme != Uri.UriSchemeHttp && server.Scheme != Uri.UriSchemeHttps)
        {
            throw new FormatException($"带路服务只能用本机地址，不接受 {server}");
        }

        return new GuidedWalkOptions(server, mode, seconds, arrive);
    }
}
