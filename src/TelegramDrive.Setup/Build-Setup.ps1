<#
.SYNOPSIS
    Builds and packages TelegramDrive_Setup_x64.exe using dotnet publish and Inno Setup 6 (ISCC.exe).

.PARAMETER Configuration
    MSBuild configuration (default: Release).

.PARAMETER Version
    Installer version passed to Inno Setup (default: 1.0.0).

.PARAMETER SkipPublish
    Skips 'dotnet publish' and uses existing files in artifacts/publish/win-x64.

.PARAMETER SkipRedistCheck
    Warns instead of failing when files in src/TelegramDrive.Setup/redist are missing.
    Note: Missing redistributables will be omitted from the compiled installer.

.PARAMETER IsccPath
    Optional explicit path to ISCC.exe.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Version = '1.0.0',
    [switch]$SkipPublish,
    [switch]$SkipRedistCheck,
    [string]$IsccPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$SetupDir = $PSScriptRoot
$RepoRoot = (Resolve-Path (Join-Path $SetupDir '..\..')).Path
$DesktopProject = Join-Path $RepoRoot 'src\TelegramDrive.Desktop\TelegramDrive.Desktop.csproj'
$PublishDir = Join-Path $RepoRoot 'artifacts\publish\win-x64'
$RedistDir = Join-Path $SetupDir 'redist'
$IssPath = Join-Path $SetupDir 'TelegramDrive.iss'
$SetupOutput = Join-Path $RepoRoot 'artifacts\setup\TelegramDrive_Setup_x64.exe'

function Resolve-IsccExecutable {
    param([string]$ExplicitPath)

    if ($ExplicitPath) {
        if (Test-Path -LiteralPath $ExplicitPath) {
            return (Resolve-Path -LiteralPath $ExplicitPath).Path
        }
        throw "Belirtilen ISCC.exe yolu bulunamadi: $ExplicitPath"
    }

    $cmd = Get-Command 'iscc.exe' -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) }

    if ($candidates.Count -gt 0) {
        return $candidates[0]
    }

    throw @"
Inno Setup 6 (ISCC.exe) bulunamadi.
Kurmak icin:
  winget install JRSoftware.InnoSetup
veya https://jrsoftware.org/isdl.php adresinden indirin.
"@
}

Write-Host '=== TelegramDrive x64 Setup Derleme ===' -ForegroundColor Cyan
Write-Host "Repo Koku    : $RepoRoot"
Write-Host "Yapilandirma : $Configuration"
Write-Host "Surum        : $Version"

# 1. Publish TelegramDrive.Desktop
if (-not $SkipPublish) {
    if (-not (Test-Path -LiteralPath $DesktopProject)) {
        throw "Proje dosyasi bulunamadi: $DesktopProject"
    }

    if (Test-Path -LiteralPath $PublishDir) {
        Write-Host "Onceki publish ciktilari temizleniyor: $PublishDir" -ForegroundColor DarkGray
        Remove-Item -LiteralPath $PublishDir -Recurse -Force
    }

    Write-Host "`n[1/3] TelegramDrive.Desktop yayinlaniyor (win-x64, framework-dependent)..." -ForegroundColor Yellow
    & dotnet publish $DesktopProject `
        -c $Configuration `
        -r win-x64 `
        --self-contained false `
        -o $PublishDir

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish basarisiz oldu (ExitCode: $LASTEXITCODE)."
    }
}
else {
    Write-Host "`n[1/3] -SkipPublish secildi, mevcut publish ciktilari kullanilacak." -ForegroundColor DarkYellow
}

$PublishedExe = Join-Path $PublishDir 'TelegramDrive.Desktop.exe'
if (-not (Test-Path -LiteralPath $PublishedExe)) {
    throw "Yayinlanan uygulama bulunamadi: $PublishedExe"
}

# 2. Validate redist/ installers
Write-Host "`n[2/3] Dagitim paketleri (redist\) kontrol ediliyor..." -ForegroundColor Yellow

$RequiredRedists = @(
    @{
        File = 'winfsp-x64.msi'
        Url  = 'https://winfsp.dev/rel/ (winfsp-*.msi dosyasini winfsp-x64.msi olarak kaydedin)'
    },
    @{
        File = 'windowsdesktop-runtime-10-win-x64.exe'
        Url  = 'https://dotnet.microsoft.com/en-us/download/dotnet/10.0 (.NET Desktop Runtime 10 x64)'
    },
    @{
        File = 'VC_redist.x64.exe'
        Url  = 'https://aka.ms/vs/17/release/vc_redist.x64.exe'
    }
)

$MissingRedists = @()
foreach ($item in $RequiredRedists) {
    $fullPath = Join-Path $RedistDir $item.File
    if (Test-Path -LiteralPath $fullPath) {
        $sizeMb = [Math]::Round((Get-Item -LiteralPath $fullPath).Length / 1MB, 2)
        Write-Host "  [OK] $($item.File) ($sizeMb MB)" -ForegroundColor Green
    }
    else {
        Write-Host "  [EKSIK] $($item.File)" -ForegroundColor Red
        $MissingRedists += $item
    }
}

$IsccArgs = @("/DMyAppVersion=$Version")

if ($MissingRedists.Count -gt 0) {
    $missingText = ($MissingRedists | ForEach-Object { "  - $($_.File)`n    Kaynak: $($_.Url)" }) -join "`n"
    if ($SkipRedistCheck) {
        Write-Warning "Eksik redist dosyalari var ancak -SkipRedistCheck aktif. Eksik dosyalar kurulum paketine dahil edilmeyecek:`n$missingText"
        $IsccArgs += '/DSKIP_MISSING_REDIST'
    }
    else {
        throw @"
Gerekli bagimlilik yukleyicileri '$RedistDir' klasorunde bulunamadi:
$missingText

Dosyalari yerlestirin veya test amacli derleme icin -SkipRedistCheck parametresini kullanin.
"@
    }
}

# 3. Compile with Inno Setup 6
Write-Host "`n[3/3] Inno Setup 6 ile kurulum paketi derleniyor..." -ForegroundColor Yellow
$ResolvedIscc = Resolve-IsccExecutable -ExplicitPath $IsccPath
Write-Host "  ISCC.exe: $ResolvedIscc"

& $ResolvedIscc @IsccArgs $IssPath
if ($LASTEXITCODE -ne 0) {
    throw "ISCC.exe derlemesi basarisiz oldu (ExitCode: $LASTEXITCODE)."
}

if (-not (Test-Path -LiteralPath $SetupOutput)) {
    throw "Beklenen cikti dosyasi olusturulamadi: $SetupOutput"
}

$FinalSizeMb = [Math]::Round((Get-Item -LiteralPath $SetupOutput).Length / 1MB, 2)
Write-Host "`nBasarili! Kurulum paketi olusturuldu:" -ForegroundColor Green
Write-Host "  $SetupOutput ($FinalSizeMb MB)" -ForegroundColor Green
