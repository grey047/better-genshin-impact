using BetterGenshinImpact.GameTask.Common.Job;
using OpenCvSharp;
using System;

namespace BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;

/// <summary>
/// 走向地脉溢口（还没开启的地脉花）时，每一步要做的动作。
/// </summary>
public enum LeyLineOpenStep
{
    /// <summary>小地图上没有地脉花图标：不知道花在哪边，交给调用方处理。</summary>
    Search,

    /// <summary>已经站在花的正中间，没有方向可言：先退下来。</summary>
    StepOff,

    /// <summary>花不在正前方：把镜头转向花。</summary>
    Turn,

    /// <summary>花在正前方：点按前进一小步。</summary>
    Creep
}

/// <summary>
/// 小地图上地脉花图标相对角色的位置（1080p 小地图像素，右为正、下为正）。
/// </summary>
/// <param name="Dx">水平偏移。</param>
/// <param name="Dy">竖直偏移。</param>
public readonly record struct LeyLineBloomOffset(double Dx, double Dy)
{
    /// <summary>离角色多远（小地图像素）。</summary>
    public double Distance => Math.Sqrt(Dx * Dx + Dy * Dy);

    /// <summary>花在哪个方向（度），和小地图视野朝向同一套：正右（东）为 0，顺时针变大，范围 0～360。</summary>
    public double Bearing => (Math.Atan2(Dy, Dx) * 180 / Math.PI + 360) % 360;
}

/// <summary>
/// 开启地脉花的走位判定：先让花在角色正前方，再一小步一小步贴近。纯计算，便于单元测试。
/// 「到了」只由任务里的「接触地脉溢口」选项决定，这里只管没到时怎么走。
/// </summary>
/// <remarks>
/// 来历：路线终点离花不到 4 就停，人常常已经走过头、花在背后，选项一闪就没了，按 F 没反应却照样开打
/// （2026-12-14 日常同一朵花连着 4 次）。方向取自小地图上的地脉花图标：它和角色画在同一张小地图上，
/// 不受寻路定位误差影响，80 多张截图上位置误差约 0.25 像素。
/// </remarks>
public static class LeyLineOpenApproach
{
    /// <summary>小地图的标准边长（1080p）。</summary>
    private const int MiniMapSize = 212;

    /// <summary>图标白圈的半径（1080p 像素），两种地脉花一样。</summary>
    private const double RingRadius = 14.5;

    /// <summary>
    /// 在角色周围多大范围内找图标中心（1080p 像素）。路线终点离花只有几个像素，留足余量即可；
    /// 首领图标也是同样的白圈，范围放大容易认到旁边的首领。
    /// </summary>
    private const int SearchRadius = 16;

    /// <summary>放大几倍再找，得到亚像素位置。</summary>
    private const int Upscale = 4;

    /// <summary>
    /// 白圈比圈内、圈外亮多少才算找到。实测：有图标 119～155，没有时最高 22。
    /// </summary>
    private const double MinRingContrast = 80;

    /// <summary>离花不到这么远（小地图像素）就当作站在花的正中间，方向不可信。</summary>
    public const double OnTopDistance = 0.8;

    /// <summary>镜头和花的方向差这么多度以内算正前方。离花只有两三个像素时方向本身就有几度误差，不能要求太严。</summary>
    public const double AlignDegrees = 15;

    /// <summary>离花超过这么远（小地图像素）时，一步走长一点。</summary>
    private const double FarDistance = 6;

    /// <summary>贴近时一步按住前进的毫秒数。</summary>
    private const int CreepMilliseconds = 150;

    /// <summary>还远时一步按住前进的毫秒数。</summary>
    private const int FarStepMilliseconds = 400;

    /// <summary>认白圈用的模板：圈上取平均，减去圈内、圈外各一条窄环的平均。</summary>
    private static readonly Lazy<Mat> RingKernel = new(BuildRingKernel);

    /// <summary>
    /// 在小地图上找地脉花图标（白圈），返回它相对角色的位置。找不到返回空。
    /// </summary>
    /// <param name="miniMap">小地图彩色图（BGR），角色在正中间。</param>
    public static LeyLineBloomOffset? Locate(Mat miniMap)
    {
        // 1. 统一到 1080p 尺寸，只取角色周围
        using var normalized = new Mat();
        Cv2.Resize(miniMap, normalized, new Size(MiniMapSize, MiniMapSize));
        var half = SearchRadius + (int)Math.Ceiling(RingRadius + 4);
        var center = MiniMapSize / 2;
        using var around = new Mat(normalized, new Rect(center - half, center - half, half * 2, half * 2));

        // 2. 三个通道取最暗的：白圈三个通道都亮，草地、水面、图标里的蓝色和金色总有一个通道暗
        var channels = Cv2.Split(around);
        using var darkest = new Mat();
        try
        {
            Cv2.Min(channels[0], channels[1], darkest);
            Cv2.Min(darkest, channels[2], darkest);
        }
        finally
        {
            foreach (var channel in channels)
            {
                channel.Dispose();
            }
        }

        // 3. 放大后逐点比对白圈模板，取最像的一处
        using var gray = new Mat();
        darkest.ConvertTo(gray, MatType.CV_32F);
        using var large = new Mat();
        Cv2.Resize(gray, large, new Size(), Upscale, Upscale, InterpolationFlags.Cubic);
        var kernel = RingKernel.Value;
        using var response = new Mat();
        Cv2.MatchTemplate(large, kernel, response, TemplateMatchModes.CCorr);
        Cv2.MinMaxLoc(response, out _, out var contrast, out _, out var best);
        if (contrast < MinRingContrast)
        {
            return null;
        }

        var kernelHalf = kernel.Width / 2;
        return new LeyLineBloomOffset((best.X + kernelHalf) / (double)Upscale - half, (best.Y + kernelHalf) / (double)Upscale - half);
    }

    /// <summary>
    /// 决定这一步怎么走。调用前任务已确认画面上没有可以按的「接触地脉溢口」。
    /// </summary>
    /// <param name="bloom">花相对角色的位置；小地图上没找到为空。</param>
    /// <param name="cameraYaw">镜头朝向（度，小地图视野朝向）；读不出为空。</param>
    /// <returns>这一步的动作。</returns>
    public static LeyLineOpenStep Decide(LeyLineBloomOffset? bloom, double? cameraYaw)
    {
        if (bloom is not { } target)
        {
            return LeyLineOpenStep.Search;
        }

        if (target.Distance < OnTopDistance)
        {
            return LeyLineOpenStep.StepOff;
        }

        // 朝向读不出来时照旧往前凑，转了也不知道转到哪
        return cameraYaw is { } yaw && Math.Abs(CameraTurn.Wrap180(target.Bearing - yaw)) > AlignDegrees
            ? LeyLineOpenStep.Turn
            : LeyLineOpenStep.Creep;
    }

    /// <summary>这一步按住前进多久（毫秒）：贴近时走小步，还远时走长一点。</summary>
    /// <param name="bloom">花相对角色的位置。</param>
    public static int StepMilliseconds(LeyLineBloomOffset bloom) =>
        bloom.Distance > FarDistance ? FarStepMilliseconds : CreepMilliseconds;

    /// <summary>生成白圈模板：圈上的权重合计为 1，圈内外两条窄环合计为 -1，纯色背景得 0 分。</summary>
    private static Mat BuildRingKernel()
    {
        var half = (int)((RingRadius + 4) * Upscale);
        var size = half * 2 + 1;
        var on = 0;
        var off = 0;
        var kinds = new int[size, size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var distance = Math.Abs(Math.Sqrt((x - half) * (x - half) + (y - half) * (y - half)) / Upscale - RingRadius);
                if (distance < 0.6)
                {
                    kinds[y, x] = 1;
                    on++;
                }
                else if (distance is > 1.8 and < 3.2)
                {
                    kinds[y, x] = -1;
                    off++;
                }
            }
        }

        var kernel = new Mat(size, size, MatType.CV_32F, Scalar.All(0));
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (kinds[y, x] != 0)
                {
                    kernel.Set(y, x, kinds[y, x] > 0 ? 1f / on : -1f / off);
                }
            }
        }

        return kernel;
    }
}
