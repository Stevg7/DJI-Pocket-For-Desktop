param(
    [string]$Version = "",
    [string]$CertThumbprint = "",
    [string]$PfxPath = "",
    [string]$PfxPassword = "",
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [switch]$FrameworkDependent,
    [switch]$SkipSign
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csproj = Get-Content (Join-Path $Root "src\OsmoMimo.WinUI\OsmoMimo.WinUI.csproj") -Raw -Encoding UTF8
    $Version = ($csproj.Project.PropertyGroup.Version | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1).Trim()
    if ([string]::IsNullOrWhiteSpace($Version)) { throw "Failed to read <Version> from OsmoMimo.WinUI.csproj" }
    Write-Host "Resolved version from csproj: $Version" -ForegroundColor Cyan
}
$Dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe"
if (-not (Test-Path $Dotnet)) { $Dotnet = "dotnet" }
$Wix = "$env:USERPROFILE\.dotnet\tools\wix.exe"
if (-not (Test-Path $Wix)) { $Wix = "wix" }

$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
$env:PATH = "$env:USERPROFILE\.dotnet;$env:USERPROFILE\.dotnet\tools;$env:PATH"

$SignTool = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin" -Filter "signtool.exe" -Recurse -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -like "*\x64\*" } |
    Sort-Object FullName -Descending |
    Select-Object -First 1 -ExpandProperty FullName

$PublishDir = Join-Path $Root "dist\publish\win-x64"
$OutDir = Join-Path $Root "dist"
$MsiPath = Join-Path $OutDir "DJI-Pocket-For-Desktop-$Version-x64.msi"
$WxsPath = Join-Path $PSScriptRoot "Package.wxs"
$LicenseRtf = Join-Path $PSScriptRoot "LICENSE.rtf"
$BannerBmp = Join-Path $PSScriptRoot "banner.bmp"
$DialogBmp = Join-Path $PSScriptRoot "dialog.bmp"

function Invoke-CodeSign {
    param([string]$TargetFile, [string]$Desc = "")
    if ($SkipSign) { return }
    if (-not $SignTool) { throw "signtool.exe not found (install Windows SDK)." }

    $signArgs = @("sign", "/fd", "SHA256")
    if (-not [string]::IsNullOrWhiteSpace($Desc)) {
        $signArgs += @("/d", $Desc, "/du", "https://github.com/Stevg7/DJI-Pocket-For-Desktop")
    }
    if (-not [string]::IsNullOrWhiteSpace($PfxPath)) {
        $signArgs += @("/f", $PfxPath)
        if (-not [string]::IsNullOrWhiteSpace($PfxPassword)) { $signArgs += @("/p", $PfxPassword) }
    } elseif (-not [string]::IsNullOrWhiteSpace($CertThumbprint)) {
        $signArgs += @("/sha1", $CertThumbprint)
    } else {
        throw "No signing certificate configured."
    }

    # Try with RFC 3161 timestamp first; fall back cleanly if offline.
    $tsArgs = $signArgs + @("/tr", $TimestampUrl, "/td", "SHA256", $TargetFile)
    & $SignTool @tsArgs
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Timestamp server failed; retrying without timestamp..." -ForegroundColor Yellow
        $noTsArgs = $signArgs + @($TargetFile)
        & $SignTool @noTsArgs
        if ($LASTEXITCODE -ne 0) { throw "signtool failed for $TargetFile ($LASTEXITCODE)" }
    }
}

# Resolve signing certificate automatically if not explicitly provided
if (-not $SkipSign -and [string]::IsNullOrWhiteSpace($PfxPath) -and [string]::IsNullOrWhiteSpace($CertThumbprint)) {
    $autoCert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
        Where-Object { $_.Subject -like "*CN=Kura*" -and $_.NotAfter -gt (Get-Date).AddDays(7) } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1
    if ($autoCert) {
        $CertThumbprint = $autoCert.Thumbprint
        Write-Host "Using Code Signing certificate: $CertThumbprint ($($autoCert.Subject))" -ForegroundColor Cyan
    } else {
        $CertThumbprint = (& (Join-Path $PSScriptRoot "new_dev_cert.ps1") | Select-Object -Last 1).Trim()
    }
}

Write-Host "[1/4] Cleaning dist directory..." -ForegroundColor Cyan
if (Test-Path $PublishDir) { Remove-Item $PublishDir -Recurse -Force }
New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null

$selfContained = if ($FrameworkDependent) { "false" } else { "true" }
Write-Host "[2/4] Publishing OsmoMimo.WinUI (Release|x64, self-contained=$selfContained)..." -ForegroundColor Cyan
& $Dotnet publish (Join-Path $Root "src\OsmoMimo.WinUI\OsmoMimo.WinUI.csproj") `
    -c Release `
    -r win-x64 `
    -p:Platform=x64 `
    --self-contained $selfContained `
    -p:WindowsAppSDKSelfContained=$selfContained `
    -p:PublishSingleFile=false `
    -o $PublishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# WinUI 3 unpackaged builds with EnableMsixTooling=false omit app .xbf and .pri from `dotnet publish -o`.
$BinDir = Join-Path $Root "src\OsmoMimo.WinUI\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64"
Get-ChildItem $BinDir -Recurse -File -Include "*.xbf", "OsmoMimo.pri", "resources.pri" |
    Where-Object { $_.FullName -notmatch "\\ref\\" } |
    ForEach-Object {
        $rel = $_.FullName.Substring($BinDir.Length).TrimStart('\', '/')
        $dst = Join-Path $PublishDir $rel
        $dstDir = Split-Path -Parent $dst
        if (-not (Test-Path $dstDir)) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }
        Copy-Item $_.FullName $dst -Force
    }
foreach ($req in @("App.xbf", "MainWindow.xbf", "Controls\StudioSlider.xbf", "Styles\StudioTheme.xbf", "OsmoMimo.pri", "Assets\app_icon.ico", "Assets\app_icon.png")) {
    if (-not (Test-Path (Join-Path $PublishDir $req))) {
        throw "Required WinUI 3 asset missing from publish dir: $req"
    }
}
foreach ($art in @($BannerBmp, $DialogBmp, $LicenseRtf)) {
    if (-not (Test-Path $art)) { throw "Required installer asset missing: $art" }
}

if (-not $SkipSign) {
    Write-Host "[2.5/4] Signing application binaries..." -ForegroundColor Cyan
    foreach ($bin in @("OsmoMimo.exe", "OsmoMimo.dll", "OsmoMimo.Core.dll")) {
        $fp = Join-Path $PublishDir $bin
        if (Test-Path $fp) { Invoke-CodeSign -TargetFile $fp -Desc "DJI Pocket For Desktop" }
    }
}

$exts = & $Wix extension list -g 2>&1
if ($exts -notmatch "WixToolset\.Util\.wixext") {
    & $Wix extension add -g WixToolset.Util.wixext/5.0.2
}

Write-Host "[3/4] Building MSI installer -> $MsiPath" -ForegroundColor Cyan
& $Wix build $WxsPath `
    -arch x64 `
    -ext WixToolset.UI.wixext `
    -ext WixToolset.Util.wixext `
    -culture zh-CN `
    -d AppVersion=$Version `
    -d PublishDir=$PublishDir `
    -d LicenseRtf=$LicenseRtf `
    -d BannerBmp=$BannerBmp `
    -d DialogBmp=$DialogBmp `
    -o $MsiPath
if ($LASTEXITCODE -ne 0) { throw "wix build failed ($LASTEXITCODE)" }

if (-not $SkipSign) {
    Write-Host "[4/4] Signing MSI installer..." -ForegroundColor Cyan
    Invoke-CodeSign -TargetFile $MsiPath -Desc "DJI Pocket For Desktop Setup"
}

$sz = [math]::Round((Get-Item $MsiPath).Length / 1MB, 2)
Write-Host "DONE: $MsiPath ($sz MB)" -ForegroundColor Green
