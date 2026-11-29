namespace BetterGI.DataCollector;

/// <summary>
/// 录制时的 Windows 鼠标设置。原神在大世界里按 RawInput 原始计数转视角，这些设置不影响转角；
/// 但在菜单里光标移动会受"指针速度"和"提高指针精确度"影响，训练时换算鼠标位移需要知道它们
/// </summary>
/// <param name="PointerSpeed">指针速度，1～20，默认 10</param>
/// <param name="EnhancePointerPrecision">是否开启"提高指针精确度"（鼠标加速）</param>
/// <param name="AccelerationThreshold1">加速的第一个阈值</param>
/// <param name="AccelerationThreshold2">加速的第二个阈值</param>
public sealed record SystemMouseSettings(int? PointerSpeed, bool? EnhancePointerPrecision, int? AccelerationThreshold1, int? AccelerationThreshold2)
{
    /// <summary>
    /// 读取当前设置；某一项读取失败时记为 null
    /// </summary>
    public static SystemMouseSettings Read()
    {
        int? speed = null;
        var value = 0;
        if (NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSESPEED, 0, ref value, 0))
        {
            speed = value;
        }

        // SPI_GETMOUSE 返回 [阈值1, 阈值2, 加速]，加速不为 0 即开启了"提高指针精确度"
        var mouse = new int[3];
        var hasMouse = NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSE, 0, mouse, 0);
        return new SystemMouseSettings(
            speed,
            hasMouse ? mouse[2] != 0 : null,
            hasMouse ? mouse[0] : null,
            hasMouse ? mouse[1] : null);
    }
}
