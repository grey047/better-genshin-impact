using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.Core.Config;

/// <summary>
/// 存储空间设置
/// </summary>
[Serializable]
public partial class StorageConfig : ObservableObject
{
    /// <summary>
    /// 文件缓存（Data/Cache/Files）的总量上限（MB），超过后自动删除最早的缓存，降到上限的 80%。
    /// 推理编译缓存和下载目录不计入
    /// </summary>
    [ObservableProperty]
    private int _fileCacheLimitMb = 1024;

    /// <summary>
    /// 日志目录：运行日志、截图和各功能的调试图片都写在这里。留空表示程序目录下的 log，相对路径按程序目录解析。
    /// 日志文件在启动时打开，修改后重启生效；已有的日志不会自动搬过去
    /// </summary>
    [ObservableProperty]
    private string _logDirectory = "";
}
