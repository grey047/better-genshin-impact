param(
 [switch]$PreflightOnly,
 [ValidatePattern('^$|^repair-[a-z0-9-]+$')][string]$AttemptTag='',
 [string]$RuntimeRoot='D:\Games\Genshin Impact Tools\BetterGI\BetterGenshinImpact\bin\x64\Debug\net8.0-windows10.0.22621.0',
 [string]$EvidenceRoot='E:\DevCaches\BetterGI\daily-runs',
 [string]$ReceiptPath=''
)
$ErrorActionPreference='Stop'
$planId='p_resident_small_daily'
$prepareId='p_resident_account_prepare'
$sessionId=[Diagnostics.Process]::GetCurrentProcess().SessionId
$zone=[TimeZoneInfo]::FindSystemTimeZoneById('Eastern Standard Time')
$day=[TimeZoneInfo]::ConvertTime([DateTimeOffset]::Now,$zone).ToString('yyyyMMdd')
if(-not $ReceiptPath){$receiptSuffix=if($AttemptTag){"-$AttemptTag"}else{''};$ReceiptPath=Join-Path $PSScriptRoot "bettergi-daily-$day$receiptSuffix-launch.json"}
$planPath=Join-Path $RuntimeRoot "User\Pulonia\plans\$planId.json"
$plan=Get-Content -LiteralPath $planPath -Raw|ConvertFrom-Json
if($plan.account_id -ne 'acc_ye88q0vdmk1x5c7f' -or $plan.purpose -ne 0 -or $plan.triggers.Count){throw '常驻计划身份或定时设置不符，未启动。'}
$tasks=@($plan.root_task.children)
$expected=@('t_daily_restore','t_daily_stygian','t_daily_rewards','t_daily_teapot','t_daily_codes','t_daily_mail','t_daily_battlepass','t_daily_check')
if(($tasks.id -join '|') -ne ($expected -join '|') -or @($tasks|Where-Object {$_.is_enabled -eq $false}).Count){throw '日常任务顺序或启用状态已变化，需先核对。'}
$fight=$tasks[1].parameters
if($fight.boss_num -ne 1 -or $fight.resin_usage.mode -ne 'Exhaust' -or $fight.resin_usage.original_tier -ne 'Prefer40' -or $fight.resin_usage.allowed.fragile -or $fight.resin_usage.allowed.transient){throw '日常体力配置不符。'}
if(-not $tasks[2].parameters.defer_battle_pass_rewards -or -not $tasks[3].parameters.strict_purchase_priority){throw '纪行时机或尘歌壶优先级不符。'}
if($tasks[4].parameters.settings.requiredUid -ne '611767492'){throw '兑换码UID保护不符。'}
if(-not(Test-Path -LiteralPath $fight.combat_script_bag_path)){throw '幽境策略文件不存在。'}
$manifest=Get-Content -LiteralPath (Join-Path $RuntimeRoot 'User\resident-daily-manifest.json') -Raw|ConvertFrom-Json
if((Get-FileHash (Join-Path $RuntimeRoot 'BetterGI.dll') -Algorithm SHA256).Hash -ne $manifest.programSha256){throw '程序版本与本次编排验证不符，请先核对升级记录。'}
if($PreflightOnly){[pscustomobject]@{status='preflight_passed';plan=$plan.name;tasks=$tasks.name;uid='611767492';desktop='ordinary';closeAfterRun=$true;nativeTriggers=0}|ConvertTo-Json -Depth 4;return}

# Elevate the runner once so it can observe and close only its own ordinary-desktop processes.
$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
$principal=[Security.Principal.WindowsPrincipal]::new($identity)
if(-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){
 $elevationArgs=@('-NoProfile','-File',('"'+$PSCommandPath+'"'),'-RuntimeRoot',('"'+$RuntimeRoot+'"'),'-EvidenceRoot',('"'+$EvidenceRoot+'"'),'-ReceiptPath',('"'+$ReceiptPath+'"'))
 if($AttemptTag){$elevationArgs+=@('-AttemptTag',$AttemptTag)}
 $elevated=Start-Process -FilePath ([Environment]::ProcessPath) -ArgumentList $elevationArgs -Verb RunAs -WindowStyle Hidden -PassThru
 $elevated.WaitForExit();exit $elevated.ExitCode
}

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class ResidentDesktopProbe {
 [DllImport("user32.dll", SetLastError=true)] static extern IntPtr OpenInputDesktop(uint flags,bool inherit,uint access);
 [DllImport("user32.dll", CharSet=CharSet.Unicode,SetLastError=true)] static extern bool GetUserObjectInformation(IntPtr h,int index,StringBuilder data,uint size,out uint needed);
 [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr h);
 public static bool IsDefault(){var h=OpenInputDesktop(0,false,1);if(h==IntPtr.Zero)return false;try{uint needed;var s=new StringBuilder(256);return GetUserObjectInformation(h,2,s,512,out needed)&&s.ToString()=="Default";}finally{CloseDesktop(h);}}
}
'@
if(-not [ResidentDesktopProbe]::IsDefault()){throw '普通桌面锁定或不可用，未启动日常。'}
$existing=@(Get-Process -Name BetterGI -ErrorAction SilentlyContinue|Where-Object SessionId -eq $sessionId)
if($existing.Count){throw '普通桌面已有BetterGI实例，请先核对已有任务；本入口不创建重复实例或打断它。'}
if(@(Get-Process -Name GenshinImpact -ErrorAction SilentlyContinue|Where-Object SessionId -ne $sessionId).Count){throw '其他Windows会话中有原神运行，先核对账号占用，不自动启动普通桌面日常。'}
$historyDir=Join-Path $RuntimeRoot "User\Pulonia\history\$planId"
foreach($f in @(Get-ChildItem -LiteralPath $historyDir -Filter '*.json' -ErrorAction SilentlyContinue)){
 $j=Get-Content $f.FullName -Raw|ConvertFrom-Json
 if($j.started_at -and [TimeZoneInfo]::ConvertTime([DateTimeOffset]::Parse($j.started_at),$zone).ToString('yyyyMMdd') -eq $day){throw '今天已有常驻日常运行记录，先核对结果，不自动重跑。'}
}
$runDirectory=Join-Path $EvidenceRoot $day
if($AttemptTag){
 $priorReceipt=Join-Path $runDirectory 'result.json'
 if(-not(Test-Path -LiteralPath $priorReceipt)){throw '修正验证缺少首次失败回执。'}
 $prior=Get-Content -LiteralPath $priorReceipt -Raw|ConvertFrom-Json
 if($prior.status -ne 'failed' -or $prior.uidVerified -or $prior.dailyStartedAt -or $prior.runId){throw '仅允许账号准备失败、资源流程尚未启动的独立修正验证；请人工核对其他失败。'}
 $runDirectory=Join-Path $runDirectory $AttemptTag
}
New-Item -ItemType Directory -Path $runDirectory -Force|Out-Null
$lockPath=Join-Path $runDirectory 'launch.lock'
$lock=$null;$bgi=$null;$ownedGames=@();$started=[DateTimeOffset]::Now
$priorGames=@(Get-Process -Name GenshinImpact -ErrorAction SilentlyContinue|ForEach-Object Id)
$receipt=@{startedAt=$started.ToString('o');planId=$planId;uid='611767492';windowsSession=$sessionId;mode='ordinary';status='starting';closeAfterRun=$true;logOffsets=@{};ownedGames=@()}
if($AttemptTag){$receipt.attemptTag=$AttemptTag;$receipt.retryOf=$priorReceipt}
function Save-Receipt { $receipt|ConvertTo-Json -Depth 8|Set-Content -LiteralPath $ReceiptPath -Encoding utf8 }
function Refresh-OwnedGames {
 foreach($p in @(Get-Process -Name GenshinImpact -ErrorAction SilentlyContinue|Where-Object {$_.SessionId -eq $sessionId -and $_.Id -notin $priorGames})){
  if($p.Id -notin @($script:ownedGames.pid)){$script:ownedGames+=@{pid=$p.Id;startedAt=$p.StartTime.ToUniversalTime().ToString('o')}}
 }
 $receipt.ownedGames=$script:ownedGames
}
function Wait-NativePlan([string]$id,[DateTimeOffset]$since,[int]$seconds){
 $until=[DateTimeOffset]::Now.AddSeconds($seconds);$dir=Join-Path $RuntimeRoot "User\Pulonia\history\$id"
 while([DateTimeOffset]::Now -lt $until){
  Refresh-OwnedGames
  foreach($f in @(Get-ChildItem -LiteralPath $dir -Filter '*.json' -ErrorAction SilentlyContinue|Sort-Object LastWriteTime -Descending)){
   $j=Get-Content $f.FullName -Raw|ConvertFrom-Json
   if($j.started_at -and [DateTimeOffset]::Parse($j.started_at) -ge $since -and $j.finished_at){
    Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $runDirectory ($id+'-native.json')) -Force
    return $j
   }
  }
  if(-not(Get-Process -Id $bgi.Id -ErrorAction SilentlyContinue)){throw 'BetterGI在回执完成前退出。'}
  Start-Sleep -Seconds 2
 }
 throw "等待原生日常回执超时：$id"
}
function Close-Owned([int]$processId,[string]$startUtc){
 $p=Get-Process -Id $processId -ErrorAction SilentlyContinue
 if(-not $p){return $true}
 if($p.SessionId -ne $sessionId -or $p.StartTime.ToUniversalTime() -ne [DateTime]::Parse($startUtc).ToUniversalTime()){return $false}
 [void]$p.CloseMainWindow();if(-not $p.WaitForExit(5000)){$p.Kill();$p.WaitForExit(5000)|Out-Null}
 return -not [bool](Get-Process -Id $processId -ErrorAction SilentlyContinue)
}
try {
 $lock=[IO.File]::Open($lockPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
 foreach($l in @(Get-ChildItem (Join-Path $RuntimeRoot 'log') -Filter 'better-genshin-impact*.log')){$receipt.logOffsets[$l.FullName]=$l.Length}
 # BetterGI is the interactive desktop app, not a background helper; keep its normal window activation.
 $bgi=Start-Process -FilePath (Join-Path $RuntimeRoot 'BetterGI.exe') -ArgumentList '--instance','primary','--pulonia-run',$prepareId -WorkingDirectory $RuntimeRoot -WindowStyle Normal -PassThru
 $receipt.processId=$bgi.Id;$receipt.processStartedUtc=$bgi.StartTime.ToUniversalTime().ToString('o');Save-Receipt
 $prepare=Wait-NativePlan $prepareId $started 600
 if($prepare.status -ne 3){throw "账号准备失败：$($prepare.message)"}
 $guard=Get-Content -LiteralPath (Join-Path $RuntimeRoot 'User\JsScript\LocalDailyAccountGuard\last-run.json') -Raw|ConvertFrom-Json
 if($guard.status -ne 'verified' -or $guard.actualUid -ne '611767492' -or [DateTimeOffset]::Parse($guard.startedAt) -lt $started){throw '缺少本次小号UID核验回执。'}
 $receipt.uidVerified=$true;$receipt.status='daily_running';$dailyStarted=[DateTimeOffset]::Now;$receipt.dailyStartedAt=$dailyStarted.ToString('o');Save-Receipt
 # A pre-existing game in this ordinary desktop may be adopted only after the small UID is verified.
 foreach($p in @(Get-Process -Name GenshinImpact -ErrorAction SilentlyContinue|Where-Object {$_.SessionId -eq $sessionId -and $_.Id -in $priorGames})){
  $ownedGames+=@{pid=$p.Id;startedAt=$p.StartTime.ToUniversalTime().ToString('o');adoptedAfterUidCheck=$true}
 }
 $forwarder=Start-Process -FilePath (Join-Path $RuntimeRoot 'BetterGI.exe') -ArgumentList '--instance','primary','--pulonia-run',$planId -WorkingDirectory $RuntimeRoot -WindowStyle Hidden -PassThru
 if(-not $forwarder.WaitForExit(15000)){throw '日常转发入口未按预期退出，停止本次。'}
 $daily=Wait-NativePlan $planId $dailyStarted 7200
 $receipt.runId=$daily.run_id;$receipt.nativeStatus=$daily.status;$receipt.nativeMessage=$daily.message
 $receipt.nodeResults=@($daily.node_results|Select-Object task_name,status,outcome_kind,message,reason_code)
 $receipt.status=if($daily.status -eq 3){'completed_requires_reward_review'}else{'failed'}
 $autoCodePath=Join-Path $RuntimeRoot 'User\JsScript\LocalAutoCode\last-run.json'
 if(Test-Path $autoCodePath){Copy-Item $autoCodePath (Join-Path $runDirectory 'autocode.json') -Force;$auto=Get-Content $autoCodePath -Raw|ConvertFrom-Json;$receipt.autocodeReceiptIsCurrent=([DateTimeOffset]::Parse($auto.startedAt) -ge $dailyStarted)}
} catch {$receipt.status='failed';$receipt.error=$_.Exception.Message}
finally {
 if($bgi){Refresh-OwnedGames}
 # Stop the exact owned automation instance first; its shutdown releases input on failure.
 if($bgi){$receipt.bettergiExited=Close-Owned $bgi.Id $receipt.processStartedUtc}
 $receipt.gameExitResults=@($ownedGames|ForEach-Object{@{pid=$_.pid;exited=(Close-Owned $_.pid $_.startedAt)}})
 foreach($l in @(Get-ChildItem (Join-Path $RuntimeRoot 'log') -Filter 'better-genshin-impact*.log')){
  $offset=if($receipt.logOffsets.ContainsKey($l.FullName)){[long]$receipt.logOffsets[$l.FullName]}else{0L}
  if($l.Length -gt $offset){$stream=[IO.File]::Open($l.FullName,'Open','Read','ReadWrite');try{[void]$stream.Seek($offset,'Begin');$reader=[IO.StreamReader]::new($stream,[Text.Encoding]::UTF8);$text=$reader.ReadToEnd();$text|Set-Content -LiteralPath (Join-Path $runDirectory $l.Name) -Encoding utf8}finally{$stream.Dispose()}}
 }
 if($lock){$lock.Dispose()}
 $receipt.finishedAt=[DateTimeOffset]::Now.ToString('o');Save-Receipt
 Copy-Item -LiteralPath $ReceiptPath -Destination (Join-Path $runDirectory 'result.json') -Force
}
$receipt|ConvertTo-Json -Depth 7
if($receipt.status -eq 'failed'){exit 1}
