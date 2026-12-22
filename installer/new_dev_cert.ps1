param(
    [string]$Subject = "CN=Kura, O=DJI Pocket For Desktop",
    [string]$PublicCertOut = ""
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($PublicCertOut)) {
    $PublicCertOut = Join-Path $Root "dist\Kura-CodeSigning-Public.cer"
}

$existing = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
    Where-Object { $_.Subject -eq $Subject -and $_.NotAfter -gt (Get-Date).AddMonths(1) } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if ($existing) {
    $cert = $existing
    Write-Host "Reusing existing certificate: $($cert.Thumbprint) ($($cert.Subject))" -ForegroundColor Yellow
} else {
    $cert = New-SelfSignedCertificate `
        -Type CodeSigningCert `
        -Subject $Subject `
        -KeyAlgorithm RSA `
        -KeyLength 3072 `
        -HashAlgorithm SHA256 `
        -KeyExportPolicy Exportable `
        -NotAfter (Get-Date).AddYears(5) `
        -CertStoreLocation "Cert:\CurrentUser\My"
    Write-Host "Created self-signed Code Signing certificate: $($cert.Thumbprint)" -ForegroundColor Green
}

$outDir = Split-Path -Parent $PublicCertOut
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }
Export-Certificate -Cert $cert -FilePath $PublicCertOut -Force | Out-Null
Write-Host "Exported public certificate: $PublicCertOut" -ForegroundColor Cyan
Write-Output $cert.Thumbprint
