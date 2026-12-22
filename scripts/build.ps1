<#
  用系统自带的 .NET Framework 4.x 编译器构建 cdesk.exe。
  不需要 Visual Studio、不需要 .NET SDK：只需要 Windows 自带的 csc.exe。

  目录约定（2026-12-22 起）：
    开发目录   D:\77共享\RDP桌面分身\childdesk   ← 源码、脚本、文档都在这里
    实例目录   D:\childdesk                       ← 只放运行时（cdesk.exe / data / Sunshine）

  用法：
    .\scripts\build.ps1                      # 只编译到 dist\cdesk.exe
    .\scripts\build.ps1 -Deploy D:\childdesk # 编译并部署到实例目录
#>
[CmdletBinding()]
param(
    # 输出文件名，默认 cdesk.exe
    [string]$Output = 'cdesk.exe',

    # 可选：编译完把 exe 复制到这个实例目录（例如 D:\childdesk）
    [string]$Deploy = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$sourceDir = Join-Path $root 'src'
$distDir = Join-Path $root 'dist'
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) { throw '需要 64 位 .NET Framework 4.x 编译器（csc.exe）。' }
if (-not (Test-Path -LiteralPath $sourceDir -PathType Container)) { throw "找不到源码目录：$sourceDir" }
if (-not (Test-Path -LiteralPath $distDir -PathType Container)) { New-Item -ItemType Directory -Path $distDir | Out-Null }

$outputPath = Join-Path $distDir $Output
$temporary = Join-Path $distDir ('cdesk-build-' + [guid]::NewGuid().ToString('N') + '.exe')
try {
    $compilerArgs = @(
        '/nologo'
        '/target:exe'
        '/platform:x64'
        '/optimize+'
        # 源文件是 UTF-8 无 BOM；不指定代码页时 csc 会按系统 ANSI 解释，中文会变乱码。
        '/codepage:65001'
        '/warn:4'
        "/out:$temporary"
        '/r:System.dll'
        '/r:System.Core.dll'
        '/r:System.Drawing.dll'
        '/r:System.Windows.Forms.dll'
        '/r:System.Security.dll'
        '/r:System.ServiceProcess.dll'
    '/r:System.Web.Extensions.dll'
    )
    $compilerArgs += @(Get-ChildItem -LiteralPath $sourceDir -Filter '*.cs' | ForEach-Object FullName)

    & $csc @compilerArgs
    if ($LASTEXITCODE -ne 0) { throw "编译失败（退出码 $LASTEXITCODE）。" }

    # 守护进程可能正占用旧 exe（Windows 不允许覆盖正在运行的映像，但允许改名）。
    if (Test-Path -LiteralPath $outputPath) {
        try {
            Remove-Item -LiteralPath $outputPath -Force -ErrorAction Stop
        }
        catch {
            $archived = Join-Path $distDir ('archive\cdesk-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.exe')
            New-Item -ItemType Directory -Force -Path (Split-Path $archived) | Out-Null
            Move-Item -LiteralPath $outputPath -Destination $archived -Force
            Write-Host "旧产物被占用，已归档到 $archived"
        }
    }
    Move-Item -LiteralPath $temporary -Destination $outputPath -Force
    $size = (Get-Item -LiteralPath $outputPath).Length
    Write-Host ("已生成 {0}（{1:N0} 字节）" -f $outputPath, $size)

    if ($Deploy) {
        if (-not (Test-Path -LiteralPath $Deploy -PathType Container)) { throw "实例目录不存在：$Deploy" }
        $target = Join-Path $Deploy $Output
        try {
            Copy-Item -LiteralPath $outputPath -Destination $target -Force -ErrorAction Stop
            Write-Host ("已部署到 {0}（{1:N0} 字节）" -f $target, (Get-Item -LiteralPath $target).Length)
        }
        catch {
            $archived = Join-Path $Deploy ('cdesk-old-' + (Get-Date -Format 'HHmmss') + '.exe')
            Move-Item -LiteralPath $target -Destination $archived -Force
            Copy-Item -LiteralPath $outputPath -Destination $target -Force
            Write-Host "旧实例已改名 $archived，新版本就位"
        }
    }
}
finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force }
}