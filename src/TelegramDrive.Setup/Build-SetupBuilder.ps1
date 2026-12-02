<#
.SYNOPSIS
    TelegramDrive.Desktop uygulamasini yayinlar ve D:\SetupBuilder motoru ile Online ve/veya Offline kurulum dosyalarini uretir.
#>
[CmdletBinding()]
param(
    [string]$Version = '1.0.0',
    [string]$SetupBuilderRoot = 'D:\SetupBuilder',
    [ValidateSet('Both', 'Online', 'Offline')]
    [string]$Mode = 'Both',
    [string]$OutputPath = '',
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$desktopProject = Join-Path $repoRoot 'src\TelegramDrive.Desktop\TelegramDrive.Desktop.csproj'
$packagerProject = Join-Path $PSScriptRoot 'Packager\TelegramDrive.Setup.Packager.csproj'
$publishDir = Join-Path $repoRoot 'artifacts\publish\win-x64'
$redistDir = Join-Path $PSScriptRoot 'redist'
$iconIco = Join-Path $repoRoot 'src\TelegramDrive.Desktop\Assets\app.ico'
$logoPng = Join-Path $repoRoot 'src\TelegramDrive.Desktop\Assets\logo.png'

$coreDll = Join-Path $SetupBuilderRoot 'src\SetupBuilder.Core\bin\Release\net10.0\SetupBuilder.Core.dll'
$engineExe = Join-Path $SetupBuilderRoot 'artifacts\builder\InstallerEngine.exe'
if (-not (Test-Path $engineExe)) {
    $engineExe = Join-Path $SetupBuilderRoot 'artifacts\engine\win-x64\InstallerEngine.exe'
}

if (-not (Test-Path $coreDll)) {
    throw "SetupBuilder.Core.dll bulunamadi: $coreDll. Once $SetupBuilderRoot\build\build-all.ps1 calistirin."
}
if (-not (Test-Path $engineExe)) {
    throw "InstallerEngine.exe bulunamadi: $engineExe"
}

if (-not $SkipPublish) {
    Write-Host '[1/3] TelegramDrive.Desktop yayinlaniyor (win-x64)...' -ForegroundColor Cyan
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    dotnet publish $desktopProject `
        --configuration Release `
        --runtime win-x64 `
        --self-contained false `
        --output $publishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish basarisiz oldu." }
}

# Varsa redist\ altindaki bagimlilik kurucularini payload'a ekle
$prereqsDir = Join-Path $publishDir 'prereqs'
if (Test-Path $redistDir) {
    $redistFiles = Get-ChildItem $redistDir -File | Where-Object { $_.Name -ne '.gitkeep' }
    if ($redistFiles.Count -gt 0) {
        New-Item -ItemType Directory -Path $prereqsDir -Force | Out-Null
        foreach ($rf in $redistFiles) {
            Copy-Item $rf.FullName (Join-Path $prereqsDir $rf.Name) -Force
        }
    }
}

$iconArgs = @()
if (Test-Path $iconIco) { $iconArgs += @('--icon', $iconIco) }
if (Test-Path $logoPng) { $iconArgs += @('--logo', $logoPng) }

if ($Mode -eq 'Both' -or $Mode -eq 'Online') {
    $onlineOut = if (-not [string]::IsNullOrWhiteSpace($OutputPath) -and $Mode -eq 'Online') {
        $OutputPath
    } else {
        Join-Path $repoRoot 'artifacts\setup\TelegramDrive_Setup_x64.exe'
    }
    Write-Host "[2/3] Online Setup paketleniyor: $onlineOut" -ForegroundColor Cyan
    dotnet run --project $packagerProject -c Release -p:SetupBuilderCoreDll="$coreDll" -- $publishDir $engineExe $onlineOut $Version --online @iconArgs
    if ($LASTEXITCODE -ne 0) { throw "Online Setup paketleme basarisiz oldu." }
}

if ($Mode -eq 'Both' -or $Mode -eq 'Offline') {
    $offlineOut = if (-not [string]::IsNullOrWhiteSpace($OutputPath) -and $Mode -eq 'Offline') {
        $OutputPath
    } else {
        Join-Path $repoRoot 'artifacts\setup\TelegramDrive_Setup_x64_Offline.exe'
    }
    Write-Host "[3/3] Offline Setup paketleniyor: $offlineOut" -ForegroundColor Cyan
    dotnet run --project $packagerProject -c Release -p:SetupBuilderCoreDll="$coreDll" -- $publishDir $engineExe $offlineOut $Version @iconArgs
    if ($LASTEXITCODE -ne 0) { throw "Offline Setup paketleme basarisiz oldu." }
}
