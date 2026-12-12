[CmdletBinding()]
param(
    [string]$LhmDir = ''
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$root = $PSScriptRoot
if (-not $root) {
    $root = Split-Path -Parent $MyInvocation.MyCommand.Path
}

$sourceFile = Join-Path $root 'src\FanDesk.cs'
$manifestFile = Join-Path $root 'FanDesk.exe.manifest'
$configFile = Join-Path $root 'FanDesk.exe.config'
$outputExe = Join-Path $root 'FanDesk.exe'
$iconFile = Join-Path $root 'FanDesk.ico'
$libDir = Join-Path $root 'lib'
$lhmLibName = 'LibreHardwareMonitorLib.dll'
$lhmDownloadUrl = 'https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/releases/download/v0.9.6/LibreHardwareMonitor.zip'
$lhmExcludePattern = '^(OxyPlot|Aga\.Controls|Microsoft\.Win32\.TaskScheduler)'
$cscPath = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$frameworkDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'

function Copy-LhmDependencies {
    param(
        [Parameter(Mandatory = $true)][string]$SourceDir,
        [Parameter(Mandatory = $true)][string]$DestinationDir
    )

    if (-not (Test-Path $DestinationDir)) {
        New-Item -ItemType Directory -Path $DestinationDir -Force | Out-Null
    }

    $dependencyDlls = @(Get-ChildItem -Path $SourceDir -Filter '*.dll' -File |
        Where-Object { $_.Name -notmatch $lhmExcludePattern })
    if ($dependencyDlls.Count -eq 0) {
        throw "目录中没有可用的 DLL: $SourceDir"
    }

    foreach ($dependency in $dependencyDlls) {
        $destination = Join-Path $DestinationDir $dependency.Name
        # FanDesk 运行时这些 DLL 会被占用；内容未变时无需重复复制。
        if ((Test-Path $destination) -and ((Get-Item $destination).Length -eq $dependency.Length)) {
            continue
        }
        Copy-Item -Path $dependency.FullName -Destination $destination -Force
    }

    return $dependencyDlls.Count
}

Write-Host '=== FanDesk 构建脚本 ===' -ForegroundColor Cyan
Write-Host ("项目目录: " + $root)

try {
    $running = Get-Process -Name 'FanDesk' -ErrorAction SilentlyContinue
    if ($running) {
        Write-Host '检测到 FanDesk.exe 正在运行，请先从托盘退出后再编译' -ForegroundColor Red
        exit 1
    }

    if (-not (Test-Path $sourceFile)) {
        throw "未找到源文件: $sourceFile"
    }
    if (-not (Test-Path $manifestFile)) {
        throw "未找到清单文件: $manifestFile"
    }
    if (-not (Test-Path $configFile)) {
        throw "未找到配置文件: $configFile"
    }
    if (-not (Test-Path $cscPath)) {
        throw "未找到 C# 编译器: $cscPath"
    }

    if ($LhmDir) {
        if (-not (Test-Path -Path $LhmDir -PathType Container)) {
            Write-Host ("[依赖准备失败] 未找到 LibreHardwareMonitor 解压目录: " + $LhmDir) -ForegroundColor Red
            Write-Host '请用 -LhmDir 指定包含 LibreHardwareMonitorLib.dll 的已解压目录。' -ForegroundColor Yellow
            exit 1
        }

        $lhmLibInSource = Join-Path $LhmDir $lhmLibName
        if (-not (Test-Path -Path $lhmLibInSource -PathType Leaf)) {
            Write-Host ("[依赖准备失败] 目录中缺少 " + $lhmLibName + ": " + $LhmDir) -ForegroundColor Red
            Write-Host '请确认 -LhmDir 指向 LibreHardwareMonitor 发布包的解压目录。' -ForegroundColor Yellow
            exit 1
        }

        $copiedCount = Copy-LhmDependencies -SourceDir $LhmDir -DestinationDir $libDir
        Write-Host ("[1/3] 已从 -LhmDir 同步依赖: " + $copiedCount + " 个 DLL -> " + $libDir) -ForegroundColor Green
    }
    elseif (Test-Path (Join-Path $libDir $lhmLibName)) {
        Write-Host '[1/3] 使用 lib 目录中已有的依赖（离线构建）' -ForegroundColor Green
    }
    else {
        $tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('fandesk-lhm-' + [guid]::NewGuid().ToString('N'))
        try {
            New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
            $zipPath = Join-Path $tempRoot 'LibreHardwareMonitor.zip'
            Write-Host '[1/3] 未找到本地依赖，正在从 GitHub Release 下载 LibreHardwareMonitor 0.9.6 ...' -ForegroundColor Yellow
            Invoke-WebRequest -Uri $lhmDownloadUrl -OutFile $zipPath -UseBasicParsing

            $extractDir = Join-Path $tempRoot 'extracted'
            Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

            $lhmLibFile = Get-ChildItem -Path $extractDir -Filter $lhmLibName -File -Recurse |
                Select-Object -First 1
            if (-not $lhmLibFile) {
                throw ("下载内容中未找到 " + $lhmLibName)
            }

            $copiedCount = Copy-LhmDependencies -SourceDir $lhmLibFile.DirectoryName -DestinationDir $libDir
            Write-Host ("[1/3] 已从 GitHub Release 同步依赖: " + $copiedCount + " 个 DLL -> " + $libDir) -ForegroundColor Green
        }
        catch {
            Write-Host ('[依赖准备失败] ' + $_.Exception.Message) -ForegroundColor Red
            Write-Host '可以改用以下任一方式：' -ForegroundColor Yellow
            Write-Host '  1) 下载 LibreHardwareMonitor 0.9.6 发布包并解压，然后以 -LhmDir 指向该目录重新运行本脚本。'
            Write-Host '  2) 手动把 LibreHardwareMonitor 运行时 DLL 放入 lib\ 目录后重新运行本脚本。'
            exit 1
        }
        finally {
            if (Test-Path $tempRoot) {
                Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }

    $requiredDependency = Join-Path $libDir $lhmLibName
    if (-not (Test-Path $requiredDependency)) {
        throw "LibreHardwareMonitorLib.dll 未成功复制到 $libDir"
    }

    if (-not (Test-Path $iconFile)) {
        throw ("未找到图标文件: " + $iconFile + "。请先运行 python scripts\make_icon.py 生成图标。")
    }
    Write-Host ("[2/3] 使用已有图标: " + $iconFile) -ForegroundColor Green

    $systemReferences = @(
        'System.dll',
        'System.Core.dll',
        'System.Drawing.dll',
        'System.Windows.Forms.dll',
        'System.Web.Extensions.dll'
    )

    $referenceArgs = @()
    foreach ($referenceName in $systemReferences) {
        $referencePath = Join-Path $frameworkDir $referenceName
        if (-not (Test-Path $referencePath)) {
            throw "缺少 .NET Framework 引用程序集: $referencePath"
        }
        $referenceArgs += ('/reference:' + $referencePath)
    }

    $lhmReference = Join-Path $libDir $lhmLibName
    if (-not (Test-Path $lhmReference)) {
        throw "缺少 LibreHardwareMonitorLib.dll 引用: $lhmReference"
    }
    $referenceArgs += ('/reference:' + $lhmReference)

    $cscArgs = @(
        '/nologo',
        '/noconfig',
        '/target:winexe',
        '/platform:x64',
        '/optimize+',
        '/utf8output',
        '/codepage:65001',
        '/langversion:5',
        ('/win32manifest:' + $manifestFile),
        ('/win32icon:' + $iconFile),
        ('/out:' + $outputExe)
    ) + $referenceArgs + @($sourceFile)

    Write-Host '[3/3] 正在编译 FanDesk.exe ...' -ForegroundColor Green
    Write-Host ("编译器: " + $cscPath)
    Write-Host ("参数: " + ($cscArgs -join ' '))

    $compileOutput = & $cscPath @cscArgs 2>&1
    $compileExitCode = $LASTEXITCODE

    $compileLines = @($compileOutput)
    if ($compileLines.Count -gt 0) {
        foreach ($line in $compileLines) {
            Write-Host ([string]$line)
        }
    }

    if ($compileExitCode -ne 0) {
        Write-Host ("编译失败，退出码: " + $compileExitCode) -ForegroundColor Red
        exit $compileExitCode
    }

    if (-not (Test-Path $outputExe)) {
        throw "编译器返回成功，但未找到输出文件: $outputExe"
    }

    $warningLines = @($compileLines | Where-Object { ([string]$_ -match 'warning\s+CS\d+') })
    if ($warningLines.Count -eq 0) {
        Write-Host '编译警告: 0' -ForegroundColor Green
    }
    else {
        Write-Host ("编译警告: " + $warningLines.Count) -ForegroundColor Yellow
    }

    Write-Host '=== 构建成功 ===' -ForegroundColor Cyan
    Write-Host ("输出: " + $outputExe)
    Write-Host ("图标: " + $iconFile)
    exit 0
}
catch {
    Write-Host ('[构建失败] ' + $_.Exception.Message) -ForegroundColor Red
    exit 1
}
