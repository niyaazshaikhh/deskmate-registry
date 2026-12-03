#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Generates ECDSA P-256 keys, validates DeskMate provider manifests, signs compiled Tier 2
    adapter DLLs, and builds static dist/ artifacts + index.json for RemoteModelCatalogService.
#>
[CmdletBinding()]
param(
    [switch]$NewKeyPair,
    [switch]$ValidateOnly,
    [string]$RootDirectory = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path,
    [string]$OutputDirectory = "dist",
    [string]$Origin = "https://deskmate-registry.pages.dev",
    [string]$PrivateKeyPem
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Utf8NoBom = [System.Text.UTF8Encoding]::new($false)

function Assert-SafeProviderId([string]$Id) {
    if ([string]::IsNullOrWhiteSpace($Id) -or $Id.Length -gt 64 -or $Id -notmatch '^[a-z0-9]+(?:-[a-z0-9]+)*$') {
        throw "Invalid provider id '$Id'. Must match lowercase slug ^[a-z0-9]+(?:-[a-z0-9]+)*$."
    }

    $upper = $Id.ToUpperInvariant()
    if ($upper -in @('CON', 'PRN', 'AUX', 'NUL') -or $upper -match '^(COM|LPT)[1-9]$') {
        throw "Provider id '$Id' is a Windows reserved device name."
    }
}

function Assert-SemVer([string]$Version, [string]$FieldName) {
    if ([string]::IsNullOrWhiteSpace($Version) -or $Version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
        throw "Field '$FieldName' ('$Version') must use MAJOR.MINOR.PATCH SemVer without leading zeros or suffixes."
    }
}

function Assert-HttpsUrl([string]$Url, [string]$FieldName) {
    [Uri]$parsed = $null
    if (-not [Uri]::TryCreate($Url, [UriKind]::Absolute, [ref]$parsed) -or
        $parsed.Scheme -ne [Uri]::UriSchemeHttps -or
        -not [string]::IsNullOrEmpty($parsed.UserInfo) -or
        $parsed.IsLoopback -or
        $parsed.IdnHost -match '^(example\.com|.*\.example\.com|localhost|.*\.local)$') {
        throw "Field '$FieldName' ('$Url') must be a public HTTPS URL without user info or placeholder hosts."
    }
}

function Get-LowerSha256([byte[]]$Bytes) {
    $hash = [System.Security.Cryptography.SHA256]::HashData($Bytes)
    return ([System.BitConverter]::ToString($hash)).Replace('-', '').ToLowerInvariant()
}

if ($NewKeyPair) {
    $ecdsa = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve]::NamedCurves.nistP256)
    try {
        $publicPem = $ecdsa.ExportSubjectPublicKeyInfoPem()
        $privatePem = $ecdsa.ExportPkcs8PrivateKeyPem()
        Write-Host "=== Pin this PUBLIC SPKI PEM in DeskMate (EcdsaAdapterPackVerifier) ===" -ForegroundColor Cyan
        Write-Host $publicPem
        Write-Host ""
        Write-Host "=== Store this PRIVATE PKCS#8 PEM as DESKMATE_SIGNING_PRIVATE_KEY_PEM secret ===" -ForegroundColor Yellow
        Write-Host $privatePem
    }
    finally {
        $ecdsa.Dispose()
    }
    return
}

$NormalizedOrigin = $Origin.TrimEnd('/')
Assert-HttpsUrl $NormalizedOrigin "Origin"

$distPath = Join-Path $RootDirectory $OutputDirectory
if (-not $ValidateOnly) {
    if (Test-Path $distPath) {
        Remove-Item -LiteralPath $distPath -Recurse -Force
    }
    New-Item -ItemType Directory -Path (Join-Path $distPath "providers") -Force | Out-Null
}

[System.Security.Cryptography.ECDsa]$signingKey = $null
if (-not $ValidateOnly -and -not $PSBoundParameters.ContainsKey('PrivateKeyPem')) {
    $PrivateKeyPem = $env:DESKMATE_SIGNING_PRIVATE_KEY_PEM
}
if (-not $ValidateOnly -and -not [string]::IsNullOrWhiteSpace($PrivateKeyPem)) {
    $signingKey = [System.Security.Cryptography.ECDsa]::Create()
    if (-not ('DeskMateEcdsaHelper' -as [type])) { Add-Type -TypeDefinition 'using System.Security.Cryptography; public static class DeskMateEcdsaHelper { public static void ImportPem(ECDsa k, string pem) => k.ImportFromPem(pem); public static byte[] SignSha256(ECDsa k, byte[] d) => k.SignData(d, HashAlgorithmName.SHA256); }' }
    [DeskMateEcdsaHelper]::ImportPem($signingKey, $PrivateKeyPem)
}

try {
    $providersOut = [System.Collections.Generic.List[object]]::new()
    $seenIds = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)

    # 1. Process declarative Tier 1 manifests under manifests/*/manifest.json
    $manifestsDir = Join-Path $RootDirectory "manifests"
    if (Test-Path $manifestsDir) {
        foreach ($folder in Get-ChildItem -Path $manifestsDir -Directory) {
            $manifestFile = Join-Path $folder.FullName "manifest.json"
            if (-not (Test-Path $manifestFile)) { continue }

            $rawJson = [System.IO.File]::ReadAllText($manifestFile, $Utf8NoBom)
            $manifest = $rawJson | ConvertFrom-Json -Depth 16

            Assert-SafeProviderId $manifest.id
            if (-not $seenIds.Add($manifest.id)) { throw "Duplicate provider id '$($manifest.id)'." }
            if ($manifest.schemaVersion -ne 1) { throw "Manifest '$manifestFile' schemaVersion must be 1." }
            Assert-SemVer $manifest.manifestVersion "manifestVersion"
            Assert-SemVer $manifest.minAppVersion "minAppVersion"
            Assert-HttpsUrl $manifest.termsUrl "termsUrl"
            if ($manifest.PSObject.Properties['sourceUrl'] -and -not [string]::IsNullOrWhiteSpace($manifest.sourceUrl)) {
                Assert-HttpsUrl $manifest.sourceUrl "sourceUrl"
            }
            if ($null -eq $manifest.models -or $manifest.models.Count -eq 0) {
                throw "Manifest '$manifestFile' must declare at least one model."
            }

            $manifestBytes = $Utf8NoBom.GetBytes($rawJson)
            $manifestSha = Get-LowerSha256 $manifestBytes

            if (-not $ValidateOnly) {
                $targetDir = Join-Path $distPath "providers/$($manifest.id)"
                New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
                [System.IO.File]::WriteAllBytes((Join-Path $targetDir "manifest.json"), $manifestBytes)
            }

            $entry = [ordered]@{
                providerId      = $manifest.id
                displayName     = $manifest.displayName
                version         = $manifest.manifestVersion
                summary         = $manifest.summary
                manifestUrl     = "$NormalizedOrigin/providers/$($manifest.id)/manifest.json"
                manifestSha256  = $manifestSha
                minAppVersion   = $manifest.minAppVersion
                protocolAdapter = $manifest.protocolAdapter
                termsUrl        = $manifest.termsUrl
                models          = @($manifest.models | ForEach-Object {
                    [ordered]@{
                        id                              = $_.id
                        displayName                     = $_.displayName
                        description                     = $_.description
                        capabilities                    = @($_.capabilities)
                        supportedExtendedThinkingLevels = @($_.supportedExtendedThinkingLevels)
                        defaultExtendedThinkingLevel    = $_.defaultExtendedThinkingLevel
                        isRecommended                   = [bool]$_.isRecommended
                    }
                })
            }
            if ($manifest.PSObject.Properties['sourceUrl'] -and -not [string]::IsNullOrWhiteSpace($manifest.sourceUrl)) {
                $entry.sourceUrl = $manifest.sourceUrl
            }
            $providersOut.Add([pscustomobject]$entry)
        }
    }

    # 2. Process compiled Tier 2 adapters under adapters/*/manifest.template.json
    $adaptersDir = Join-Path $RootDirectory "adapters"
    if (Test-Path $adaptersDir) {
        foreach ($folder in Get-ChildItem -Path $adaptersDir -Directory) {
            $templateFile = Join-Path $folder.FullName "manifest.template.json"
            if (-not (Test-Path $templateFile)) { continue }

            $rawTemplate = [System.IO.File]::ReadAllText($templateFile, $Utf8NoBom)
            $manifest = $rawTemplate | ConvertFrom-Json -Depth 16

            Assert-SafeProviderId $manifest.id
            if (-not $seenIds.Add($manifest.id)) { throw "Duplicate provider id '$($manifest.id)'." }
            if ($manifest.schemaVersion -ne 1) { throw "Manifest '$templateFile' schemaVersion must be 1." }
            Assert-SemVer $manifest.manifestVersion "manifestVersion"
            Assert-SemVer $manifest.minAppVersion "minAppVersion"
            Assert-HttpsUrl $manifest.termsUrl "termsUrl"
            if ($manifest.PSObject.Properties['sourceUrl'] -and -not [string]::IsNullOrWhiteSpace($manifest.sourceUrl)) {
                Assert-HttpsUrl $manifest.sourceUrl "sourceUrl"
            }
            if ($null -eq $manifest.adapterPack -or [string]::IsNullOrWhiteSpace($manifest.adapterPack.assemblyFile)) {
                throw "Tier 2 template '$templateFile' must declare adapterPack.assemblyFile."
            }

            $assemblyFileName = $manifest.adapterPack.assemblyFile
            if ($assemblyFileName -match '[\\/]' -or -not $assemblyFileName.EndsWith('.dll', [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "adapterPack.assemblyFile '$assemblyFileName' must be a filename-only .dll."
            }

            if ($ValidateOnly) {
                continue
            }

            $builtDll = Get-ChildItem -Path (Join-Path $folder.FullName "bin/Release") -Filter $assemblyFileName -Recurse -File |
                Sort-Object LastWriteTimeUtc -Descending |
                Select-Object -First 1
            if ($null -eq $builtDll) {
                throw "Compiled Release assembly '$assemblyFileName' not found under $($folder.FullName)/bin/Release."
            }

            $dllBytes = [System.IO.File]::ReadAllBytes($builtDll.FullName)
            $dllSha = Get-LowerSha256 $dllBytes
            if ($null -eq $signingKey) {
                throw "DESKMATE_SIGNING_PRIVATE_KEY_PEM is required when publishing Tier 2 adapter packs."
            }

            $sigBytes = [DeskMateEcdsaHelper]::SignSha256($signingKey, $dllBytes)
            $sigBase64 = [Convert]::ToBase64String($sigBytes)

            $manifest.adapterPack.sha256 = $dllSha
            $manifest.adapterPack | Add-Member -MemberType NoteProperty -Name "signature" -Value $sigBase64 -Force

            $finalManifestJson = $manifest | ConvertTo-Json -Depth 16
            $finalManifestBytes = $Utf8NoBom.GetBytes($finalManifestJson)
            $finalManifestSha = Get-LowerSha256 $finalManifestBytes

            $targetDir = Join-Path $distPath "providers/$($manifest.id)"
            New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
            [System.IO.File]::WriteAllBytes((Join-Path $targetDir $assemblyFileName), $dllBytes)
            [System.IO.File]::WriteAllBytes((Join-Path $targetDir "manifest.json"), $finalManifestBytes)

            $entry = [ordered]@{
                providerId           = $manifest.id
                displayName          = $manifest.displayName
                version              = $manifest.manifestVersion
                summary              = $manifest.summary
                manifestUrl          = "$NormalizedOrigin/providers/$($manifest.id)/manifest.json"
                manifestSha256       = $finalManifestSha
                adapterPackUrl       = "$NormalizedOrigin/providers/$($manifest.id)/$assemblyFileName"
                adapterPackSha256    = $dllSha
                adapterPackSignature = $sigBase64
                minAppVersion        = $manifest.minAppVersion
                protocolAdapter      = $manifest.protocolAdapter
                termsUrl             = $manifest.termsUrl
                models               = @($manifest.models | ForEach-Object {
                    [ordered]@{
                        id                              = $_.id
                        displayName                     = $_.displayName
                        description                     = $_.description
                        capabilities                    = @($_.capabilities)
                        supportedExtendedThinkingLevels = @($_.supportedExtendedThinkingLevels)
                        defaultExtendedThinkingLevel    = $_.defaultExtendedThinkingLevel
                        isRecommended                   = [bool]$_.isRecommended
                    }
                })
            }
            if ($manifest.PSObject.Properties['sourceUrl'] -and -not [string]::IsNullOrWhiteSpace($manifest.sourceUrl)) {
                $entry.sourceUrl = $manifest.sourceUrl
            }
            $providersOut.Add([pscustomobject]$entry)
        }
    }

    if (-not $ValidateOnly) {
        $indexObj = [ordered]@{
            schemaVersion  = 1
            publishedAtUtc = [DateTimeOffset]::UtcNow.ToString("O")
            providers      = $providersOut.ToArray()
        }
        $indexJson = $indexObj | ConvertTo-Json -Depth 16
        [System.IO.File]::WriteAllText((Join-Path $distPath "index.json"), $indexJson, $Utf8NoBom)
        Write-Host "Generated $distPath/index.json with $($providersOut.Count) provider(s)." -ForegroundColor Green
    }
    else {
        Write-Host "Validated manifests and Tier 2 templates cleanly." -ForegroundColor Green
    }
}
finally {
    if ($null -ne $signingKey) {
        $signingKey.Dispose()
    }
}
