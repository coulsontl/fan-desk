[CmdletBinding()]
param(
    [switch]$Status,
    [switch]$Enable,
    [switch]$Disable,
    [switch]$NoTray
)

$ErrorActionPreference = 'Stop'

$taskName = 'FanDeskAutoStart'
$scriptRoot = $PSScriptRoot
if (-not $scriptRoot) {
    $scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
}
$appRoot = Split-Path -Parent $scriptRoot
$exePath = Join-Path $appRoot 'FanDesk.exe'
$scriptPath = $MyInvocation.MyCommand.Path

function Test-FanDeskAdmin {
    try {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = New-Object Security.Principal.WindowsPrincipal($identity)
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }
    catch {
        return $false
    }
}

function Get-FanDeskTask {
    try {
        return Get-ScheduledTask -TaskName $taskName -ErrorAction Stop
    }
    catch {
        return $null
    }
}

function Show-FanDeskStatus {
    $task = Get-FanDeskTask
    if ($null -eq $task) {
        Write-Host '当前状态：未开启' -ForegroundColor Yellow
        Write-Host '说明：计划任务 FanDeskAutoStart 不存在，登录时不会自动启动 FanDesk。'
        return
    }

    $taskInfo = Get-ScheduledTaskInfo -TaskName $taskName
    $action = $task.Actions | Select-Object -First 1

    Write-Host '当前状态：已开启' -ForegroundColor Green
    Write-Host ("计划任务：" + $task.TaskPath + $task.TaskName)
    Write-Host ("运行状态：" + $task.State)
    if ($null -ne $action) {
        Write-Host ("启动命令：" + $action.Execute + " " + $action.Arguments)
        Write-Host ("工作目录：" + $action.WorkingDirectory)
    }
    Write-Host ("上次运行：" + $taskInfo.LastRunTime)
    Write-Host ("上次结果：" + $taskInfo.LastTaskResult)
    if (-not (Test-Path $exePath)) {
        Write-Host ("警告：未找到 " + $exePath + "，请先运行 build.ps1。") -ForegroundColor Yellow
    }
}

function Enable-FanDeskAutoStart {
    param(
        [switch]$NoTray
    )

    if (-not (Test-FanDeskAdmin)) {
        throw '需要管理员权限才能创建开机自启计划任务。请右键选择“以管理员身份运行”，或运行根目录的 切换开机自启.cmd。'
    }
    if (-not (Test-Path $exePath)) {
        throw ("未找到 " + $exePath + "，请先运行 build.ps1 编译 FanDesk。")
    }

    $startArguments = if ($NoTray) { '--silent --no-tray' } else { '--silent' }
    $currentUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $action = New-ScheduledTaskAction -Execute $exePath -Argument $startArguments -WorkingDirectory $appRoot
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $currentUser
    $principal = New-ScheduledTaskPrincipal -UserId $currentUser -LogonType Interactive -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -StartWhenAvailable -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew

    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal `
        -Settings $settings -Description 'FanDesk 登录时静默启动（最高权限，免 UAC）' -Force | Out-Null

    Write-Host '已开启 FanDesk 开机自启。' -ForegroundColor Green
    Write-Host ('计划任务：' + $taskName)
    Write-Host ('启动参数：' + $startArguments)
    Write-Host ('启动命令：' + $exePath + ' ' + $startArguments)
    Write-Host '如需关闭，请再次运行本脚本或执行 -Disable。'
}

function Disable-FanDeskAutoStart {
    if (-not (Test-FanDeskAdmin)) {
        throw '需要管理员权限才能删除开机自启计划任务。请右键选择“以管理员身份运行”，或运行根目录的 切换开机自启.cmd。'
    }

    $task = Get-FanDeskTask
    if ($null -eq $task) {
        Write-Host 'FanDesk 开机自启当前已经是关闭状态。' -ForegroundColor Yellow
        return
    }

    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    Write-Host '已关闭 FanDesk 开机自启。' -ForegroundColor Green
    Write-Host ('已删除计划任务：' + $taskName)
}

Write-Host '=== FanDesk 开机自启 ===' -ForegroundColor Cyan

if ($Status) {
    Show-FanDeskStatus
    exit 0
}

if ($Enable) {
    try {
        Enable-FanDeskAutoStart -NoTray:$NoTray
        exit 0
    }
    catch {
        Write-Host ('操作失败：' + $_.Exception.Message) -ForegroundColor Red
        exit 1
    }
}

if ($Disable) {
    try {
        Disable-FanDeskAutoStart
        exit 0
    }
    catch {
        Write-Host ('操作失败：' + $_.Exception.Message) -ForegroundColor Red
        exit 1
    }
}

try {
    if (-not (Test-FanDeskAdmin)) {
        Write-Host '需要管理员权限，正在请求 UAC 提权...' -ForegroundColor Yellow
        $argumentList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $scriptPath + '"'))
        if ($NoTray) {
            $argumentList += '-NoTray'
        }
        Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList $argumentList
        exit 0
    }

    if ($null -ne (Get-FanDeskTask)) {
        Disable-FanDeskAutoStart
    }
    else {
        Enable-FanDeskAutoStart -NoTray:$NoTray
    }
}
catch {
    Write-Host ('操作失败：' + $_.Exception.Message) -ForegroundColor Red
}

Read-Host '按 Enter 键关闭此窗口'
