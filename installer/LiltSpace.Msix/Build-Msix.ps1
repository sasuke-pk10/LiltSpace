<#
.SYNOPSIS
    Builds an x64 MSIX package for LiltSpace (for Microsoft Store submission or local sideload testing).

.DESCRIPTION
    Packages the published single-file LiltSpace.exe together with AppxManifest.xml, Store PNG assets,
    and a generated resources.pri into an MSIX package using the Windows 10/11 SDK (MakePri.exe + MakeAppx.exe).
    Optionally signs the resulting MSIX with a temporary self-signed certificate matching the manifest Publisher
    (for local sideloading, CI smoke verification, or Partner Center test uploads).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir,

    [Parameter(Mandatory = $true)]
    [string]$OutputMsixPath,

    [string]$Version = "0.1.0",

    # Partner Center の「製品 ID (Product identity)」から取得した値をそのまま指定可能
    [string]$PackageName = "sasuke-pk10.LiltSpace",
    [string]$Publisher = "CN=sasuke-pk10",
    [string]$PublisherDisplayName = "sasuke-pk10",

    [switch]$TestSign,
    [string]$ExportCertPath = ""
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

function Find-WindowsSdkTool {
    param([Parameter(Mandatory = $true)][string]$ToolName)

    $fromPath = Get-Command $ToolName -ErrorAction SilentlyContinue
    if ($fromPath) { return $fromPath.Source }

    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    if (Test-Path $kitsRoot) {
        $candidates = Get-ChildItem -Path $kitsRoot -Directory |
            Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
            Sort-Object { [version]$_.Name } -Descending
        foreach ($dir in $candidates) {
            $p = Join-Path $dir.FullName "x64\$ToolName"
            if (Test-Path $p) { return $p }
        }
        $fallback = Join-Path $kitsRoot "x64\$ToolName"
        if (Test-Path $fallback) { return $fallback }
    }
    throw "Windows SDK tool not found: $ToolName"
}

function Normalize-MsixVersion {
    param([string]$RawVersion)
    $clean = ($RawVersion -replace '^v', '').Split('-')[0].Trim()
    $parts = $clean.Split('.') | Where-Object { $_ -ne '' }
    while ($parts.Count -lt 4) { $parts += '0' }
    if ($parts.Count -gt 4) { $parts = $parts[0..3] }
    foreach ($p in $parts) {
        if ($p -notmatch '^\d+$' -or [int]$p -gt 65535) {
            throw "Invalid MSIX version component '$p' in '$RawVersion'"
        }
    }
    return ($parts -join '.')
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$publishAbs = (Resolve-Path $PublishDir).Path
$exePath = Join-Path $publishAbs "LiltSpace.exe"
if (-not (Test-Path $exePath)) {
    throw "Published LiltSpace.exe not found at: $exePath"
}

$msixVersion = Normalize-MsixVersion -RawVersion $Version
$makePri = Find-WindowsSdkTool -ToolName "makepri.exe"
$makeAppx = Find-WindowsSdkTool -ToolName "makeappx.exe"
Write-Host "Using Windows SDK tools:"
Write-Host "  MakePri : $makePri"
Write-Host "  MakeAppx: $makeAppx"
Write-Host "  Identity: Name=$PackageName, Publisher=$Publisher, Version=$msixVersion"

$stagingDir = Join-Path ([System.IO.Path]::GetTempPath()) ("LiltSpace-msix-" + [Guid]::NewGuid().ToString("N"))
$priConfigPath = Join-Path ([System.IO.Path]::GetTempPath()) ("LiltSpace-priconfig-" + [Guid]::NewGuid().ToString("N") + ".xml")
New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null

try {
    Copy-Item -Path $exePath -Destination (Join-Path $stagingDir "LiltSpace.exe") -Force
    Copy-Item -Path (Join-Path $scriptDir "Assets") -Destination (Join-Path $stagingDir "Assets") -Recurse -Force

    $manifestTemplate = Get-Content -Path (Join-Path $scriptDir "AppxManifest.xml") -Raw -Encoding utf8
    $manifestXml = $manifestTemplate
    $manifestXml = $manifestXml.Replace("__PACKAGE_NAME__", [System.Security.SecurityElement]::Escape($PackageName))
    $manifestXml = $manifestXml.Replace("__PACKAGE_PUBLISHER__", [System.Security.SecurityElement]::Escape($Publisher))
    $manifestXml = $manifestXml.Replace("__PACKAGE_VERSION__", [System.Security.SecurityElement]::Escape($msixVersion))
    $manifestXml = $manifestXml.Replace("__PUBLISHER_DISPLAY_NAME__", [System.Security.SecurityElement]::Escape($PublisherDisplayName))

    $stagedManifestPath = Join-Path $stagingDir "AppxManifest.xml"
    [System.IO.File]::WriteAllText($stagedManifestPath, $manifestXml, [System.Text.UTF8Encoding]::new($false))

    # Scale-200 や altform-unplated アセットを Windows が認識できるよう resources.pri を生成
    & $makePri createconfig /cf $priConfigPath /dq "ja-JP_scale-200" /o | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "makepri createconfig failed with exit code $LASTEXITCODE" }

    $priOutPath = Join-Path $stagingDir "resources.pri"
    & $makePri new /pr $stagingDir /cf $priConfigPath /mn $stagedManifestPath /of $priOutPath /o | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "makepri new failed with exit code $LASTEXITCODE" }

    $outDir = Split-Path -Parent $OutputMsixPath
    if (-not [string]::IsNullOrWhiteSpace($outDir) -and -not (Test-Path $outDir)) {
        New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    }
    $outMsixAbs = if ([System.IO.Path]::IsPathRooted($OutputMsixPath)) {
        $OutputMsixPath
    } else {
        Join-Path (Get-Location).Path $OutputMsixPath
    }

    & $makeAppx pack /d $stagingDir /p $outMsixAbs /o /v | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "makeappx pack failed with exit code $LASTEXITCODE" }

    if ($TestSign) {
        $signTool = Find-WindowsSdkTool -ToolName "signtool.exe"
        Write-Host "Test-signing MSIX with temporary self-signed certificate ($Publisher)..."
        $cert = New-SelfSignedCertificate `
            -Type Custom `
            -Subject $Publisher `
            -KeyUsage DigitalSignature `
            -FriendlyName "LiltSpace MSIX Test Cert" `
            -CertStoreLocation "Cert:\CurrentUser\My" `
            -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
        try {
            $pfxPath = Join-Path ([System.IO.Path]::GetTempPath()) ("LiltSpace-testcert-" + [Guid]::NewGuid().ToString("N") + ".pfx")
            $pwdPlain = [Guid]::NewGuid().ToString("N")
            $pwdSecure = ConvertTo-SecureString -String $pwdPlain -Force -AsPlainText
            Export-PfxCertificate -Cert $cert -FilePath $pfxPath -Password $pwdSecure | Out-Null

            if (-not [string]::IsNullOrWhiteSpace($ExportCertPath)) {
                $cerDir = Split-Path -Parent $ExportCertPath
                if (-not [string]::IsNullOrWhiteSpace($cerDir) -and -not (Test-Path $cerDir)) {
                    New-Item -ItemType Directory -Path $cerDir -Force | Out-Null
                }
                Export-Certificate -Cert $cert -FilePath $ExportCertPath -Force | Out-Null
                Write-Host "Exported public test certificate to: $ExportCertPath"
            }

            try {
                & $signTool sign /fd SHA256 /f $pfxPath /p $pwdPlain $outMsixAbs | Out-Host
                if ($LASTEXITCODE -ne 0) { throw "signtool sign failed with exit code $LASTEXITCODE" }
            } finally {
                Remove-Item -Path $pfxPath -Force -ErrorAction SilentlyContinue
            }
        } finally {
            Remove-Item -Path ("Cert:\CurrentUser\My\" + $cert.Thumbprint) -Force -ErrorAction SilentlyContinue
        }
    }

    $item = Get-Item $outMsixAbs
    Write-Host "Built MSIX successfully: $($item.FullName) ($($item.Length) bytes)"
} finally {
    Remove-Item -Path $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -Path $priConfigPath -Force -ErrorAction SilentlyContinue
}
