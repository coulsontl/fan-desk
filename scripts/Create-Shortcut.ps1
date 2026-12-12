[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$scriptRoot = $PSScriptRoot
if (-not $scriptRoot) {
    $scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
}
$appRoot = Split-Path -Parent $scriptRoot
$exePath = Join-Path $appRoot 'FanDesk.exe'
$iconPath = Join-Path $appRoot 'FanDesk.ico'
$desktopPath = [Environment]::GetFolderPath('Desktop')
$shortcutPath = Join-Path $desktopPath 'FanDesk.lnk'

try {
    if (-not (Test-Path $exePath)) {
        throw ("未找到 " + $exePath + "，请先运行 build.ps1 编译。")
    }
    if (-not (Test-Path $iconPath)) {
        throw ("未找到图标 " + $iconPath + "，请先运行 build.ps1 生成。")
    }

    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $exePath
    $shortcut.WorkingDirectory = $appRoot
    $shortcut.IconLocation = ($iconPath + ',0')
    $shortcut.Description = 'FanDesk 风扇与硬件监控'
    $shortcut.Save()

    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shortcut)
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell)

    Write-Host '桌面快捷方式已创建。' -ForegroundColor Green
    Write-Host ('快捷方式：' + $shortcutPath)
    Write-Host ('目标：' + $exePath)
    Write-Host ('工作目录：' + $appRoot)
    Write-Host ('图标：' + $iconPath)
    exit 0
}
catch {
    Write-Host ('创建快捷方式失败：' + $_.Exception.Message) -ForegroundColor Red
    exit 1
}
