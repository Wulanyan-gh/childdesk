<#
.SYNOPSIS
  修复"终端服务在运行、但 RDP 监听器起不来"的问题。

.DESCRIPTION
  症状：
    · TermService 显示"正在运行"，fDenyTSConnections 已是 0
    · 3389 没有监听，qwinsta 里只有 services / console，没有 rdp-tcp#0 Listen
    · 系统日志 LocalSessionManager/Operational 出现事件 17：0x80070005
    · 任何 RDP 客户端连本机都只得到「出现了内部错误」

  成因：RDP 破解工具（RDP Wrapper / SuperRDP 等）清理不干净，删掉了
  HKLM\...\WinStations\RDP-Tcp 下的 Security 安全描述符，终端服务无法为
  监听器建立访问控制；而服务本身仍然显示运行中，常规检查全部通过。

  处理：
    1. 先把 TermService 的启动类型改成「禁用」——本机上它一停就会被立刻拉起
       （实测：sc stop 返回 STOP_PENDING，0.5 秒内就有新 PID 在跑），
       不禁用根本没法在"服务已停止"的状态下改注册表；
    2. 备份并删除被破坏的 RDP-Tcp 项；
    3. 恢复启动类型为「手动」并启动，等待 Windows 用默认值重建监听器；
    4. 失败则自动还原备份与启动类型。

.NOTES
  需要管理员（脚本会自行提权）。会短暂停止终端服务，不影响当前控制台会话。
  用法：
    powershell -ExecutionPolicy Bypass -File .\scripts\repair-rdp-listener.ps1
    powershell -ExecutionPolicy Bypass -File .\scripts\repair-rdp-listener.ps1 -CheckOnly
#>
[CmdletBinding()]
param(
    # 只检查、不修改
    [switch]$CheckOnly
)

# 关键：不要用 Stop。PowerShell 5.1 里原生命令写到 stderr 的内容
# （比如 net start 的「服务已经启动」）会被当成终止性错误抛出，
# 导致流程在完全正常的步骤上中断。
$ErrorActionPreference = 'Continue'

$root = Split-Path $PSScriptRoot -Parent
$data = Join-Path $root 'data'
$keyPath = 'HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp'
$keyPs = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp'

function Is-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-RdpPort {
    try {
        $v = (Get-ItemProperty $keyPs -ErrorAction Stop).PortNumber
        if ($v -and $v -gt 0 -and $v -le 65535) { return [int]$v }
    } catch { }
    return 3389
}

function Test-Listener {
    $port = Get-RdpPort
    $listening = $false
    try { $listening = [bool](Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) } catch { }
    $listenStation = $false
    $qw = & qwinsta 2>$null
    if ($qw -match '(?im)^\s*rdp-tcp') { $listenStation = $true }
    return [pscustomobject]@{ Ready = ($listening -and $listenStation); Port = $port; Listening = $listening; Station = $listenStation }
}

function Test-SecurityValue {
    try {
        $v = (Get-ItemProperty $keyPs -Name Security -ErrorAction Stop).Security
        return ($v -is [byte[]] -and $v.Length -gt 0)
    } catch { return $false }
}

function Get-ServiceState {
    $q = & sc.exe queryex termservice 2>&1
    $state = ($q | Select-String 'STATE' | Out-String)
    $pidLine = ($q | Select-String 'PID' | Out-String)
    return (($state + $pidLine) -replace '\s+', ' ').Trim()
}

function Show-State {
    param($state, $hasSecurity)
    Write-Host ("  端口 {0} 监听   : {1}" -f $state.Port, $(if ($state.Listening) { '是' } else { '否' }))
    Write-Host ("  Listen 站点     : {0}" -f $(if ($state.Station) { '有' } else { '没有' }))
    Write-Host ("  RDP-Tcp Security: {0}" -f $(if ($hasSecurity) { '存在' } else { '缺失（0x80070005 的常见成因）' }))
    Write-Host ("  结论            : {0}" -f $(if ($state.Ready) { '监听器正常' } else { '监听器不可用' })) -ForegroundColor $(if ($state.Ready) { 'Green' } else { 'Yellow' })
}

# ---------------------------------------------------------------- 1. 检查

$state = Test-Listener
$hasSecurity = Test-SecurityValue
Write-Host ''
Write-Host '  cdesk — RDP 监听器检查' -ForegroundColor Cyan
Write-Host ''
Show-State $state $hasSecurity

$related = @('TermService', 'SessionEnv', 'UmRdpService')
$brokenServices = @()
foreach ($name in $related) {
    $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
    if (-not $svc) { continue }
    $start = (Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\$name" -ErrorAction SilentlyContinue).Start
    $startText = switch ($start) { 2 { '自动' } 3 { '手动' } 4 { '禁用' } default { "未知($start)" } }
    $mark = if ($start -eq 4) { ' [已禁用]' } else { '' }
    Write-Host ("  {0,-13}: {1}，启动类型 {2}{3}" -f $name, $svc.Status, $startText, $mark)
    if ($start -eq 4) { $brokenServices += $name }
}
Write-Host ''

if ($state.Ready) {
    Write-Host '  监听器正常，无需修复。' -ForegroundColor Green
    Write-Host ''
    exit 0
}
if ($CheckOnly) {
    Write-Host '  当前只做检查（-CheckOnly）。去掉该参数即执行修复。' -ForegroundColor Yellow
    Write-Host ''
    exit 1
}

# ---------------------------------------------------------------- 2. 提权

if (-not (Is-Admin)) {
    Write-Host '  需要管理员权限，正在请求提权…' -ForegroundColor Yellow
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    $process = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -WindowStyle Normal -ArgumentList $arguments
    exit $process.ExitCode
}

Write-Host '  已获得管理员权限。' -ForegroundColor Green
Write-Host ''

# ---------------------------------------------------------------- 3. 修复

# 记录原始启动类型，结束（无论成败）都要还原
$originalStart = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\TermService' -ErrorAction SilentlyContinue).Start
if ($originalStart -notin @(2, 3, 4)) { $originalStart = 3 }

New-Item -ItemType Directory -Path (Join-Path $data 'backup') -Force | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backup = Join-Path $data ("backup\RDP-Tcp-$stamp.reg")

function Restore-Everything {
    param([string]$backupPath, [int]$startType)
    Write-Host '  正在还原…' -ForegroundColor Yellow
    if ($backupPath -and (Test-Path -LiteralPath $backupPath)) {
        & reg import $backupPath 2>&1 | Out-Null
        Write-Host "        注册表已还原：$backupPath"
    }
    $mode = switch ($startType) { 2 { 'auto' } 3 { 'demand' } 4 { 'disabled' } default { 'demand' } }
    & sc.exe config termservice start= $mode | Out-Null
    Write-Host "        TermService 启动类型已还原为 $mode"
    & sc.exe start termservice 2>&1 | Out-Null
}

Write-Host '  [1/6] 备份当前注册表项…'
$export = & reg export $keyPath $backup /y 2>&1
if ($LASTEXITCODE -ne 0) {
    Write-Host ("        导出失败：" + ($export | Out-String).Trim()) -ForegroundColor Red
    exit 1
}
Write-Host "        已备份到 $backup" -ForegroundColor Green

Write-Host '  [2/6] 检查相关服务…'
foreach ($name in $brokenServices) {
    & sc.exe config $name start= demand | Out-Null
    Write-Host "        $name 已从「禁用」改为「手动」" -ForegroundColor Green
}

Write-Host '  [3/6] 把 TermService 启动类型改为「禁用」（防止一停就被拉起）…'
& sc.exe config termservice start= disabled | Out-Null
Write-Host '        已禁用启动类型' -ForegroundColor Green

Write-Host '  [4/6] 停止终端服务并等待真正停止…'
& sc.exe stop termservice 2>&1 | Out-Null
$stopped = $false
for ($i = 1; $i -le 90; $i++) {
    Start-Sleep -Seconds 1
    $q = & sc.exe queryex termservice 2>&1
    if (($q | Out-String) -match 'STATE\s*:\s*1\s+STOPPED') { $stopped = $true; break }
    if ($i % 15 -eq 0) { Write-Host ("        等待中… " + (Get-ServiceState)) }
}
if (-not $stopped) {
    Write-Host ("        无法让服务停下：" + (Get-ServiceState)) -ForegroundColor Red
    Restore-Everything -backupPath $backup -startType $originalStart
    Write-Host ''
    Write-Host '  请重启电脑后再运行一次本脚本。' -ForegroundColor Yellow
    Write-Host ''
    exit 1
}
Write-Host '        终端服务已停止' -ForegroundColor Green

Write-Host '  [5/6] 删除被破坏的 RDP-Tcp 项（Windows 会用默认值重建）…'
$delete = & reg delete $keyPath /f 2>&1
if ($LASTEXITCODE -ne 0) {
    Write-Host ("        删除失败：" + ($delete | Out-String).Trim()) -ForegroundColor Red
    Restore-Everything -backupPath $backup -startType $originalStart
    exit 1
}
Write-Host '        已删除' -ForegroundColor Green

Write-Host '  [6/6] 恢复启动类型并启动服务，等待监听器…'
$mode = switch ($originalStart) { 2 { 'auto' } 3 { 'demand' } 4 { 'demand' } default { 'demand' } }
& sc.exe config termservice start= $mode | Out-Null
& sc.exe start termservice 2>&1 | Out-Null
$now = $null
for ($i = 1; $i -le 90; $i++) {
    Start-Sleep -Seconds 1
    $now = Test-Listener
    if ($now.Ready) { break }
}

if ($now -and $now.Ready) {
    Write-Host ''
    Write-Host '  修复完成：RDP 监听器已就绪。' -ForegroundColor Green
    Show-State $now (Test-SecurityValue)
    Write-Host ''
    Write-Host '  下一步：cdesk up' -ForegroundColor Green
    Write-Host ''
    exit 0
}

# ---------------------------------------------------------------- 4. 失败处理

Write-Host ''
Write-Host '  修复未成功：监听器仍未起来。' -ForegroundColor Red
Show-State $now (Test-SecurityValue)
Write-Host ''
Restore-Everything -backupPath $backup -startType $originalStart
Write-Host ''
Write-Host '  接下来按这个顺序试：' -ForegroundColor Yellow
Write-Host '   1. 重启一次电脑。监听器注册经常必须重启才生效——这一步的成功率最高。'
Write-Host '   2. 重启后仍不行，检查是否有 RDP 破解工具在开机时把补丁写回：'
Write-Host '        任务计划程序 → 任务计划程序库，搜索含 rdp / autoupdate 的任务'
Write-Host '        reg query "HKLM\SYSTEM\CurrentControlSet\Services\TermService\Parameters" /v ServiceDll'
Write-Host '      若 ServiceDll 不是 C:\Windows\System32\termsrv.dll，需要先还原它。'
Write-Host '   3. 管理员运行 sfc /scannow（约 5~15 分钟），完成后重启再试。'
Write-Host '   4. 仍不行，把这三样发出来：'
Write-Host '        cdesk diag'
Write-Host '        Get-WinEvent -LogName "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational" -MaxEvents 20 | Format-Table TimeCreated,Id,Message -AutoSize'
Write-Host '        reg query "HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp"'
Write-Host ''
exit 1