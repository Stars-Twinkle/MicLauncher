<#
.SYNOPSIS
    构建 / 运行 MicLauncher（Debug 或 Release，x64）。

.DESCRIPTION
    仓库根目录同时存在 MicLauncher.sln 与 MicLauncher.csproj。
    解决方案只定义了 Debug|Any CPU 与 Release|Any CPU（映射到项目的 x64），
    因此 `dotnet build -c Debug -p:Platform=x64` 会报 MSB4126。
    本脚本一律显式指定 .csproj，绕开该问题。

    注意：本文件必须保存为 UTF-8 with BOM，否则 Windows PowerShell 5.1
    会按 GBK 解码中文注释并产生语法错误。

.EXAMPLE
    .\tools\build.ps1
    .\tools\build.ps1 -Run
    .\tools\build.ps1 -Config Release -Rebuild
    .\tools\build.ps1 -Publish          # 等价于 tools\release.ps1
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')] [string]$Config = 'Debug',
    [switch]$Run,
    [switch]$Publish,
    [switch]$Rebuild
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $repo 'MicLauncher.csproj'
if (-not (Test-Path $proj)) { throw "找不到项目：$proj" }

& (Join-Path $PSScriptRoot 'gen-secrets.ps1')

if ($Publish) {
    $releaseScript = Join-Path $PSScriptRoot 'release.ps1'
    & $releaseScript
    exit $LASTEXITCODE
}

Push-Location $repo
try {
    $dotnetArgs = @('build', $proj, '-c', $Config, '-p:Platform=x64')
    if ($Rebuild) { $dotnetArgs += '--no-incremental' }
    & dotnet @dotnetArgs
    if ($LASTEXITCODE -ne 0) { throw "构建失败：$LASTEXITCODE" }

    $exe = Join-Path $repo "bin\x64\$Config\net10.0-windows10.0.19041.0\win-x64\MicLauncher.exe"
    Write-Host "输出：$exe" -ForegroundColor Green

    if ($Run) {
        if (-not (Test-Path $exe)) { throw "缺少可执行文件：$exe" }
        Write-Host '启动 MicLauncher…'
        Start-Process -FilePath $exe
    }
}
finally {
    Pop-Location
}
