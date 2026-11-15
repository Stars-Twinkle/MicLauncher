param(
    [string]$OutputRoot = (Join-Path $PSScriptRoot '..\artifacts')
)

$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $projectRoot 'MicLauncher.csproj'
$outputRoot = [IO.Path]::GetFullPath($OutputRoot)
$staging = Join-Path $outputRoot 'MicLauncher'
$zip = Join-Path $outputRoot 'MicLauncher-win-x64.zip'

if (Get-Process MicLauncher -ErrorAction SilentlyContinue) {
    throw 'Close MicLauncher before publishing.'
}

New-Item -ItemType Directory -Force -Path $outputRoot | Out-Null
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
if (Test-Path $zip) { Remove-Item $zip -Force }

$candidates = @()
$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
if ($dotnetCommand -and $dotnetCommand.Source) { $candidates += $dotnetCommand.Source }
$candidates += 'D:\dsh-dotnet8\dotnet.exe'
$candidates += 'C:\Program Files\dotnet\dotnet.exe'
if ($env:DOTNET_ROOT) { $candidates += (Join-Path $env:DOTNET_ROOT 'dotnet.exe') }

$dotnet = $null
foreach ($candidate in $candidates) {
    if ([string]::IsNullOrWhiteSpace($candidate)) { continue }
    if (-not (Test-Path $candidate)) { continue }
    $sdks = & $candidate --list-sdks 2>$null
    if ($LASTEXITCODE -eq 0 -and $sdks) {
        $dotnet = $candidate
        break
    }
}
if (-not $dotnet) { throw '.NET SDK not found.' }

Push-Location $projectRoot
try {
    & $dotnet publish $project -c Release -p:Platform=x64 -o $staging -v minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }

    $data = Join-Path $staging 'data'
    if (Test-Path $data) { Remove-Item $data -Recurse -Force }
    $config = Join-Path $data 'config.json'
    if (Test-Path $config) { throw 'Refusing to publish config.json.' }

    Compress-Archive -Path (Join-Path $staging '*') -DestinationPath $zip -CompressionLevel Optimal
    Write-Host "Published: $zip"
} finally {
    Pop-Location
}
