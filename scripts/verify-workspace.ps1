[CmdletBinding()]
param(
    [ValidateSet("all", "feed", "project", "hygiene")]
    [string]$Mode = "all",
    [string]$Configuration = "Release",
    [string]$Version = "",
    [string]$Feed = "",
    [switch]$SkipPack,
    [string]$Filter = "",
    [switch]$Help
)

$ErrorActionPreference = "Stop"

if ($Help.IsPresent) {
    Write-Host "Usage: ./scripts/verify-workspace.ps1 [-Mode <all|feed|project|hygiene>] [-Configuration <Release|Debug>] [-Version <semver>] [-Feed <path>] [-SkipPack] [-Filter <expr>] [-Help]"
    return
}

function Normalize-Slashes {
    param([string]$PathValue)
    return $PathValue.Replace('\', '/')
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

    $repos = @(
        "NpOn.Core/NpOn.Core.slnx",
        "NpOn.Core.Infras/NpOn.Core.Infras.slnx",
        "NpOn.Platform/NpOn.Platform.slnx",
        "NpOn.Net.V3/NpOn.Net.V3.slnx"
    )

    Write-Host "==> [Hygiene] Checking workspace root MSBuild isolation, LF endings, syntax & path rules..."

    foreach ($forbiddenRoot in @("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props")) {
        if ([System.IO.File]::Exists([System.IO.Path]::Combine($workspaceRoot, $forbiddenRoot))) {
            throw ("Root MSBuild file must not exist (shadows standalone repos): " + $forbiddenRoot)
        }
    }

    $lfTargets = New-Object System.Collections.Generic.List[string]
    $scriptsDir = [System.IO.Path]::Combine($workspaceRoot, "scripts")
    if ([System.IO.Directory]::Exists($scriptsDir)) {
        foreach ($f in [System.IO.Directory]::GetFiles($scriptsDir, "*.sh")) {
            $lfTargets.Add($f)
        }
    }
    $v3ScriptsDir = [System.IO.Path]::Combine($workspaceRoot, "NpOn.Net.V3", "scripts")
    if ([System.IO.Directory]::Exists($v3ScriptsDir)) {
        foreach ($f in [System.IO.Directory]::GetFiles($v3ScriptsDir, "*.sh")) {
            $lfTargets.Add($f)
        }
    }
    $prePushPath = [System.IO.Path]::Combine($workspaceRoot, ".githooks", "pre-push")
    if ([System.IO.File]::Exists($prePushPath)) {
        $lfTargets.Add($prePushPath)
    }

    $bashCmd = Get-Command bash -ErrorAction SilentlyContinue
    foreach ($filePath in $lfTargets) {
        $bytes = [System.IO.File]::ReadAllBytes($filePath)
        if ([System.Array]::IndexOf($bytes, [byte]13) -ge 0) {
            throw ("CRLF detected in LF-required file: " + $filePath)
        }
        if ($null -ne $bashCmd) {
            $relPosix = Normalize-Slashes ($filePath.Substring($workspaceRoot.Length).TrimStart('\', '/'))
            & bash -n $relPosix
            if ($LASTEXITCODE -ne 0) {
                throw ("bash -n syntax check failed for: " + $relPosix)
            }
        }
    }

    $psFiles = New-Object System.Collections.Generic.List[string]
    if ([System.IO.Directory]::Exists($scriptsDir)) {
        foreach ($f in [System.IO.Directory]::GetFiles($scriptsDir, "*.ps1")) {
            $psFiles.Add($f)
        }
    }
    if ([System.IO.Directory]::Exists($v3ScriptsDir)) {
        foreach ($f in [System.IO.Directory]::GetFiles($v3ScriptsDir, "*.ps1")) {
            $psFiles.Add($f)
        }
    }
    foreach ($psFile in $psFiles) {
        $tokens = $null
        $parseErrors = $null
        $null = [System.Management.Automation.Language.Parser]::ParseFile($psFile, [ref]$tokens, [ref]$parseErrors)
        if ($null -ne $parseErrors -and $parseErrors.Count -gt 0) {
            throw ("PowerShell parse error in " + $psFile + ": " + $parseErrors[0].Message)
        }
    }

    $bannedCmd = "Get-Net" + "IPAddress"
    $bannedPsExe = "powershell" + ".exe"
    $scanTargets = New-Object System.Collections.Generic.List[string]
    foreach ($f in $lfTargets) { $scanTargets.Add($f) }
    foreach ($f in $psFiles) { $scanTargets.Add($f) }
    foreach ($repo in @("NpOn.Core", "NpOn.Core.Infras", "NpOn.Platform", "NpOn.Net.V3")) {
        $repoDir = [System.IO.Path]::Combine($workspaceRoot, $repo)
        if ([System.IO.Directory]::Exists($repoDir)) {
            foreach ($f in [System.IO.Directory]::EnumerateFiles($repoDir, "*", [System.IO.SearchOption]::AllDirectories)) {
                $rel = Normalize-Slashes ($f.Substring($workspaceRoot.Length).TrimStart('\', '/'))
                if ($rel -match '(^|/)(bin|obj|\.git)(/|$)') { continue }
                $ext = [System.IO.Path]::GetExtension($f)
                if (@(".csproj", ".props", ".targets", ".slnx") -contains $ext) {
                    $scanTargets.Add($f)
                }
            }
        }
    }

    foreach ($filePath in $scanTargets) {
        $text = [System.IO.File]::ReadAllText($filePath)
        if ($text.Contains($bannedCmd) -or $text.Contains($bannedPsExe)) {
            throw ("Banned Windows-only token found in: " + $filePath)
        }
        if ($text -match '(^|[^A-Za-z0-9_])[CD]:\\') {
            throw ("Hardcoded Windows drive path found in: " + $filePath)
        }
    }

    foreach ($sln in $repos) {
        if (-not [System.IO.File]::Exists([System.IO.Path]::Combine($workspaceRoot, $sln))) {
            throw ("Missing expected solution: " + $sln)
        }
    }

    Write-Host "==> [Hygiene] PASS"

    if ($Mode -eq "hygiene") {
        Write-Host "==> Workspace verification (hygiene) completed successfully."
        return
    }

    if ($Mode -eq "feed" -or $Mode -eq "all") {
        Write-Host "==> [Feed Mode] Verifying UseLocalProjectReferences=false across all 4 repos..."

        if (-not $SkipPack.IsPresent) {
            $packScript = [System.IO.Path]::Combine($workspaceRoot, "scripts", "pack-feed.ps1")
            $packParams = @{
                Configuration = $Configuration
                Feed = $feedDir
            }
            if (-not [string]::IsNullOrWhiteSpace($Version)) {
                $packParams["Version"] = $Version
            }
            & $packScript @packParams
        }

        $resolvedVersion = $Version
        $markerPath = [System.IO.Path]::Combine($feedDir, ".npon-feed-version")
        if ([string]::IsNullOrWhiteSpace($resolvedVersion) -and [System.IO.File]::Exists($markerPath)) {
            $resolvedVersion = [System.IO.File]::ReadAllText($markerPath).Trim()
        }
        if ([string]::IsNullOrWhiteSpace($resolvedVersion)) {
            throw "Unable to determine packed NpOn.* version. Pass -Version or run without -SkipPack."
        }

        $configFile = "NuGet.Config"
        $customConfig = [System.IO.Path]::Combine($workspaceRoot, ".npon", "nuget.local.config")
        if ($feedDir -ne $defaultFeedDir -and [System.IO.File]::Exists($customConfig)) {
            $configFile = ".npon/nuget.local.config"
        }

        $props = @(
            "-p:UseLocalProjectReferences=false",
            ("-p:NpOnPackageVersion=" + $resolvedVersion),
            ("-p:NpOnCoreVersion=" + $resolvedVersion),
            ("-p:NpOnCoreInfrasVersion=" + $resolvedVersion),
            ("-p:NpOnPlatformVersion=" + $resolvedVersion)
        )

        foreach ($sln in $repos) {
            Write-Host ("--> [Feed Mode] Restore, Build & Test: {0} (Version={1})" -f $sln, $resolvedVersion)
            Invoke-DotNet (@("restore", $sln, "--configfile", $configFile, "--no-http-cache") + $props)
            Invoke-DotNet (@("build", $sln, "-c", $Configuration, "--no-restore") + $props)
            $testArgs = @("test", $sln, "-c", $Configuration, "--no-build") + $props
            if (-not [string]::IsNullOrWhiteSpace($Filter)) {
                $testArgs += @("--filter", $Filter)
            }
            Invoke-DotNet $testArgs
        }

        Write-Host "==> [Feed Mode] PASS"
    }

    if ($Mode -eq "project" -or $Mode -eq "all") {
        Write-Host "==> [ProjectRef Mode] Verifying UseLocalProjectReferences=true across all 4 repos..."

        foreach ($sln in $repos) {
            Write-Host ("--> [ProjectRef Mode] Restore, Build & Test: {0}" -f $sln)
            Invoke-DotNet @("restore", $sln, "-p:UseLocalProjectReferences=true")
            Invoke-DotNet @("build", $sln, "-c", $Configuration, "--no-restore", "-p:UseLocalProjectReferences=true")
            $testArgs = @("test", $sln, "-c", $Configuration, "--no-build", "-p:UseLocalProjectReferences=true")
            if (-not [string]::IsNullOrWhiteSpace($Filter)) {
                $testArgs += @("--filter", $Filter)
            }
            Invoke-DotNet $testArgs
        }

        Write-Host "==> [ProjectRef Mode] PASS"
    }

    Write-Host ("==> Workspace verification ({0}) completed successfully." -f $Mode)
}
finally {
    Pop-Location
}
