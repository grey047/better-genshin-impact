using BetterGenshinImpact.Core.Config;
using CommunityToolkit.Mvvm.ComponentModel;
using System;

namespace BetterGenshinImpact.Core.Script.Group;

[Serializable]
public partial class ScriptGroupConfig : ObservableObject
{
    /// <summary>本组脚本异常时停止整个调用流程；默认保持原有继续执行行为。</summary>
    [ObservableProperty]
    private bool _stopOnError;

    [ObservableProperty]
    private PathingPartyConfig _pathingConfig = new();

    /// <summary>
    /// Shell 执行配置
    /// </summary>
    [ObservableProperty]
    private ShellConfig _shellConfig = new();
    
    /// <summary>
    /// 是否启用 Shell 执行配置
    /// </summary>
    [ObservableProperty]
    private bool _enableShellConfig;
}
