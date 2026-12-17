[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$Version = "",
    [string]$Feed = "",
    [switch]$Timestamp,
    [string]$PushUrl = "",
    [string]$ApiKey = "",
    [int]$KeepVersions = 2,
    [switch]$Help
)

$ErrorActionPreference = "Stop"

if ($Help.IsPresent) {
    Write-Host "Usage: ./scripts/pack-feed.ps1 [-Configuration <Release|Debug>] [-Version <semver>] [-Feed <path>] [-Timestamp] [-PushUrl <url>] [-ApiKey <key>] [-KeepVersions <n>] [-Help]"
    return
}

if ($KeepVersions -lt 1) {
    throw "-KeepVersions must be >= 1."
}

function Normalize-Slashes {
    param([string]$PathValue)
    return $PathValue.Replace('\', '/')
}

function Get-ContentHash8 {
    param([string]$RootDir)
    $extensions = @(".cs", ".csproj", ".props", ".targets", ".slnx", ".sql")
    $candidates = New-Object System.Collections.Generic.List[string]

    foreach ($repo in @("NpOn.Core", "NpOn.Core.Infras", "NpOn.Platform")) {
        $repoDir = [System.IO.Path]::Combine($RootDir, $repo)
        if (-not [System.IO.Directory]::Exists($repoDir)) {
            continue
        }
        foreach ($file in [System.IO.Directory]::EnumerateFiles($repoDir, "*", [System.IO.SearchOption]::AllDirectories)) {
            $rel = Normalize-Slashes ($file.Substring($RootDir.Length).TrimStart('\', '/'))
            if ($rel -match '(^|/)(bin|obj|\.git)(/|$)') {
                continue
            }
            $ext = [System.IO.Path]::GetExtension($file)
            if ($extensions -ccontains $ext) {
                $candidates.Add($rel)
            }
        }
    }

    $sorted = $candidates.ToArray()
    [System.Array]::Sort($sorted, [System.StringComparer]::Ordinal)

    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $manifestSha = [System.Security.Cryptography.SHA256]::Create()
    $fileSha = [System.Security.Cryptography.SHA256]::Create()
    try {
        foreach ($relPath in $sorted) {
            $fullPath = [System.IO.Path]::Combine($RootDir, $relPath)
            $contentBytes = [System.IO.File]::ReadAllBytes($fullPath)
            $fileHashBytes = $fileSha.ComputeHash($contentBytes)
            $fileHex = ([System.BitConverter]::ToString($fileHashBytes)).Replace("-", "").ToLowerInvariant()
            $lineBytes = $utf8.GetBytes(($relPath + ":" + $fileHex + "`n"))
            $null = $manifestSha.TransformBlock($lineBytes, 0, $lineBytes.Length, $null, 0)
        }
        $empty = New-Object byte[] 0
        $null = $manifestSha.TransformFinalBlock($empty, 0, 0)
        $hex = ([System.BitConverter]::ToString($manifestSha.Hash)).Replace("-", "").ToLowerInvariant()
        return $hex.Substring(0, 8)
    }
    finally {
        $fileSha.Dispose()
        $manifestSha.Dispose()
    }
}

function Invoke-DotNet {
    param([string[]]$Arguments)
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw ("dotnet command failed with exit code " + $LASTEXITCODE + ": dotnet " + ($Arguments -join " "))
    }
}

$workspaceRoot = Split-Path -Parent $PSScriptRoot
Push-Location $workspaceRoot
try {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw "Required command 'dotnet' was not found in PATH."
    }

    $defaultFeedDir = Normalize-Slashes ([System.IO.Path]::GetFullPath([System.IO.Path]::Combine($workspaceRoot, ".npon/packages")))
    if (-not [string]::IsNullOrWhiteSpace($Feed)) {
        $feedDir = Normalize-Slashes $Feed
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:NPON_LOCAL_FEED)) {
        $feedDir = Normalize-Slashes $env:NPON_LOCAL_FEED
    }
    else {
        $feedDir = $defaultFeedDir
    }
    if (-not [System.IO.Path]::IsPathRooted($feedDir)) {
        $feedDir = Normalize-Slashes ([System.IO.Path]::GetFullPath([System.IO.Path]::Combine($workspaceRoot, $feedDir)))
    }

    foreach ($sln in @("NpOn.Core/NpOn.Core.slnx", "NpOn.Core.Infras/NpOn.Core.Infras.slnx", "NpOn.Platform/NpOn.Platform.slnx")) {
        if (-not [System.IO.File]::Exists([System.IO.Path]::Combine($workspaceRoot, $sln))) {
            throw ("Missing expected solution file: " + $sln)
        }
    }

    if ([string]::IsNullOrWhiteSpace($Version)) {
        if ($Timestamp.IsPresent) {
            $Version = "3.0.0-local." + [System.DateTime]::UtcNow.ToString("yyyyMMddHHmmss", [System.Globalization.CultureInfo]::InvariantCulture)
        }
        else {
            $sha8 = Get-ContentHash8 -RootDir $workspaceRoot
            $Version = "3.0.0-dev." + $sha8
        }
    }

    $null = [System.IO.Directory]::CreateDirectory($feedDir)

    $configFile = "NuGet.Config"
    if ($feedDir -ne $defaultFeedDir) {
        $nponDir = [System.IO.Path]::Combine($workspaceRoot, ".npon")
        $null = [System.IO.Directory]::CreateDirectory($nponDir)
        $configFile = ".npon/nuget.local.config"
        $configContent = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="npon-local" value="$feedDir" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="npon-local">
      <package pattern="NpOn.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
"@
        $configContent = $configContent.Replace("`r`n", "`n")
        [System.IO.File]::WriteAllText([System.IO.Path]::Combine($workspaceRoot, $configFile), $configContent, (New-Object System.Text.UTF8Encoding($false)))
    }

    Write-Host ("==> Packing NpOn.* packages (Version={0}, Configuration={1}, Feed={2})" -f $Version, $Configuration, $feedDir)

    Write-Host "[1/3] Restoring & packing NpOn.Core..."
    Invoke-DotNet @("restore", "NpOn.Core/NpOn.Core.slnx", "--configfile", $configFile, "-p:UseLocalProjectReferences=false")
    Invoke-DotNet @(
        "pack", "NpOn.Core/NpOn.Core.slnx",
        "-c", $Configuration,
        "--no-restore",
        "-o", $feedDir,
        "-p:UseLocalProjectReferences=false",
        ("-p:Version=" + $Version),
        ("-p:PackageVersion=" + $Version),
        ("-p:NpOnPackageVersion=" + $Version),
        ("-p:NpOnCoreVersion=" + $Version)
    )

    Write-Host "[2/3] Restoring & packing NpOn.Core.Infras against local feed..."
    Invoke-DotNet @(
        "restore", "NpOn.Core.Infras/NpOn.Core.Infras.slnx",
        "--configfile", $configFile,
        "--no-http-cache",
        "-p:UseLocalProjectReferences=false",
        ("-p:NpOnPackageVersion=" + $Version),
        ("-p:NpOnCoreVersion=" + $Version)
    )
    Invoke-DotNet @(
        "pack", "NpOn.Core.Infras/NpOn.Core.Infras.slnx",
        "-c", $Configuration,
        "--no-restore",
        "-o", $feedDir,
        "-p:UseLocalProjectReferences=false",
        ("-p:Version=" + $Version),
        ("-p:PackageVersion=" + $Version),
        ("-p:NpOnPackageVersion=" + $Version),
        ("-p:NpOnCoreVersion=" + $Version),
        ("-p:NpOnCoreInfrasVersion=" + $Version)
    )

    Write-Host "[3/3] Restoring & packing NpOn.Platform against local feed..."
    Invoke-DotNet @(
        "restore", "NpOn.Platform/NpOn.Platform.slnx",
        "--configfile", $configFile,
        "--no-http-cache",
        "-p:UseLocalProjectReferences=false",
        ("-p:NpOnPackageVersion=" + $Version),
        ("-p:NpOnCoreVersion=" + $Version)
    )
    Invoke-DotNet @(
        "pack", "NpOn.Platform/NpOn.Platform.slnx",
        "-c", $Configuration,
        "--no-restore",
        "-o", $feedDir,
        "-p:UseLocalProjectReferences=false",
        ("-p:Version=" + $Version),
        ("-p:PackageVersion=" + $Version),
        ("-p:NpOnPackageVersion=" + $Version),
        ("-p:NpOnCoreVersion=" + $Version),
        ("-p:NpOnPlatformVersion=" + $Version)
    )

    $versionMarkerPath = [System.IO.Path]::Combine($feedDir, ".npon-feed-version")
    [System.IO.File]::WriteAllText($versionMarkerPath, ($Version + "`n"), (New-Object System.Text.UTF8Encoding($false)))
    Write-Host ("==> Packed version {0} into {1}" -f $Version, $feedDir)

    $versionFiles = @{}
    $versionTimes = @{}
    foreach ($ext in @("*.nupkg", "*.snupkg")) {
        foreach ($f in [System.IO.Directory]::GetFiles($feedDir, $ext)) {
            $fileName = [System.IO.Path]::GetFileName($f)
            if ($fileName -match '^.+\.(3\.0\.0-(?:dev|local)\.[0-9A-Za-z-]+)\.(?:nupkg|snupkg)$') {
                $ver = $matches[1]
                if (-not $versionFiles.ContainsKey($ver)) {
                    $versionFiles[$ver] = New-Object System.Collections.Generic.List[string]
                    $versionTimes[$ver] = [System.DateTime]::MinValue
                }
                $versionFiles[$ver].Add($f)
                $mtime = [System.IO.File]::GetLastWriteTimeUtc($f)
                if ($mtime -gt $versionTimes[$ver]) {
                    $versionTimes[$ver] = $mtime
                }
            }
        }
    }

    if ($versionFiles.Count -gt $KeepVersions) {
        $keepSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
        if ($versionFiles.ContainsKey($Version)) {
            $null = $keepSet.Add($Version)
        }
        $orderedOther = $versionTimes.GetEnumerator() |
            Where-Object { $_.Key -ne $Version } |
            Sort-Object -Property Value -Descending
        foreach ($entry in $orderedOther) {
            if ($keepSet.Count -ge $KeepVersions) { break }
            $null = $keepSet.Add($entry.Key)
        }

        $prunedVersions = 0
        $prunedFiles = 0
        foreach ($ver in $versionFiles.Keys) {
            if (-not $keepSet.Contains($ver)) {
                $prunedVersions++
                foreach ($oldFile in $versionFiles[$ver]) {
                    [System.IO.File]::Delete($oldFile)
                    $prunedFiles++
                }
            }
        }
        if ($prunedFiles -gt 0) {
            Write-Host ("==> Retention pruning: removed {0} old feed version(s) ({1} files), kept {2}." -f $prunedVersions, $prunedFiles, $keepSet.Count)
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($PushUrl)) {
        $resolvedKey = $ApiKey
        if ([string]::IsNullOrWhiteSpace($resolvedKey)) {
            $resolvedKey = $env:NPON_NUGET_TOKEN
        }
        if ([string]::IsNullOrWhiteSpace($resolvedKey)) {
            throw "-PushUrl requires -ApiKey or NPON_NUGET_TOKEN."
        }
        $pattern = "*." + $Version + ".nupkg"
        $packages = [System.IO.Directory]::GetFiles($feedDir, $pattern)
        if ($packages.Length -eq 0) {
            throw ("No .nupkg files matching version " + $Version + " found in " + $feedDir)
        }
        foreach ($pkg in $packages) {
            $pkgNorm = Normalize-Slashes $pkg
            Write-Host ("Pushing {0} -> {1}" -f $pkgNorm, $PushUrl)
            Invoke-DotNet @("nuget", "push", $pkgNorm, "--source", $PushUrl, "--api-key", $resolvedKey, "--skip-duplicate")
        }
    }
}
finally {
    Pop-Location
}
