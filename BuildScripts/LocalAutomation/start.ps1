param(
    [ValidateSet('小号日常', '小号刷本', '小号采集与晶核', '小号狗粮', '小号锄地')]
    [string]$Profile = '小号日常',
    [string]$RuntimeRoot = '',
    [string]$ReceiptPath = ''
)
$ErrorActionPreference = 'Stop'
if (-not $RuntimeRoot) {
    $RuntimeRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\BetterGenshinImpact\bin\x64\Debug\net8.0-windows10.0.22621.0'))
}
$taskConfigPath = Join-Path $RuntimeRoot ('User\OneDragon\' + $Profile + '.json')
$taskConfig = Get-Content -Raw -LiteralPath $taskConfigPath | ConvertFrom-Json
if ($taskConfig.RequiredUid -notmatch '^[1-9]\d{8}$' -or -not $taskConfig.PreExecutionScriptGroupName) {
    throw '所选配置缺少账号保护，未启动。'
}
if (@(Get-Process -Name BetterGI -ErrorAction SilentlyContinue).Count -gt 0) {
    throw 'BetterGI 已经运行，请先结束当前实例，避免启动参数被现有实例忽略。'
}
if (-not $ReceiptPath) { $ReceiptPath = Join-Path $RuntimeRoot 'User\local-automation-last-launch.json' }
$taskLogs = @{}
Get-ChildItem -LiteralPath (Join-Path $RuntimeRoot 'log') -Filter 'better-genshin-impact*.log' | ForEach-Object {
    $taskLogs[$_.FullName] = $_.Length
}
$taskExecutable = Join-Path $RuntimeRoot 'BetterGI.exe'
$taskPriorGamePids = @(Get-Process -Name GenshinImpact -ErrorAction SilentlyContinue | ForEach-Object Id)
$taskStarted = [DateTimeOffset]::Now
$taskProcess = Start-Process -FilePath $taskExecutable -ArgumentList '--startOneDragon', ('"' + $Profile + '"') -WorkingDirectory $RuntimeRoot -Verb RunAs -WindowStyle Hidden -PassThru
@{
    ProcessId = $taskProcess.Id
    StartedAt = $taskStarted.ToString('o')
    Executable = $taskExecutable
    Arguments = @('--startOneDragon', $Profile)
    RequiredUid = $taskConfig.RequiredUid
    CompletionAction = $taskConfig.CompletionAction
    ConfigPath = $taskConfigPath
    PreviouslyRunningGamePids = $taskPriorGamePids
    LogOffsets = $taskLogs
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ReceiptPath -Encoding utf8
Write-Host "已启动：$Profile，BetterGI PID $($taskProcess.Id)；终端将显示原生日志。"
$taskProcess.WaitForExit()
Write-Host "BetterGI 已退出：$($taskProcess.ExitCode)"
