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
    return $PathValue.Replace('\', '/').TrimEnd('/')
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
        $feedDir = $Feed
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:NPON_LOCAL_FEED)) {
        $feedDir = $env:NPON_LOCAL_FEED
    }
    else {
        $feedDir = $defaultFeedDir
    }
    if (-not [System.IO.Path]::IsPathRooted($feedDir)) {
        $feedDir = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($workspaceRoot, $feedDir))
    }
    else {
        $feedDir = [System.IO.Path]::GetFullPath($feedDir)
    }
    $feedDir = Normalize-Slashes $feedDir

    $repos = @(
        "NpOn.Core/NpOn.Core.slnx",
        "NpOn.Core.Infras/NpOn.Core.Infras.slnx",
        "NpOn.Platform/NpOn.Platform.slnx",
        "NpOn.Net.V3/NpOn.Net.V3.slnx"
    )

    $expectedPlatformPackages = @(
        "NpOn.Grpc",
        "NpOn.Hosting.AspNetCore",
        "NpOn.Observability.Tracker",
        "NpOn.Security.Jwt",
        "NpOn.Security.Grpc",
        "NpOn.Security.EdgeSync"
    )

    $expectedV3ContractPackages = @(
        "NpOn.AccountServiceCommand",
        "NpOn.AccountServiceReadModel",
        "NpOn.AccountEnum",
        "NpOn.ShareAccountConstant",
        "NpOn.IAccountService",
        "NpOn.TrackerServiceCommand",
        "NpOn.TrackerServiceReadModel",
        "NpOn.TrackerConstant",
        "NpOn.TrackerEnum",
        "NpOn.ITrackerService"
    )

    $forbiddenPackedTokens = @(
        "StorageAdapter",
        "ServiceDomain",
        "LocalQueryCatalog",
        "EdgeAuth",
        "ProtoExporter"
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
            $relPosix = ($filePath.Substring($workspaceRoot.Length).TrimStart('\', '/')).Replace('\', '/')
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
                $rel = ($f.Substring($workspaceRoot.Length).TrimStart('\', '/')).Replace('\', '/')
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

        foreach ($platPkg in $expectedPlatformPackages) {
            $expectedNupkg = [System.IO.Path]::Combine($feedDir, ($platPkg + "." + $resolvedVersion + ".nupkg"))
            if (-not [System.IO.File]::Exists($expectedNupkg)) {
                throw ("Expected packed Platform package missing: " + $expectedNupkg)
            }
        }

        $resolvedV3Version = $Version
        $v3MarkerPath = [System.IO.Path]::Combine($feedDir, ".npon-v3-contracts-version")
        if ([string]::IsNullOrWhiteSpace($resolvedV3Version) -and [System.IO.File]::Exists($v3MarkerPath)) {
            $resolvedV3Version = [System.IO.File]::ReadAllText($v3MarkerPath).Trim()
        }
        if ([string]::IsNullOrWhiteSpace($resolvedV3Version)) {
            throw "Unable to determine packed V3 Shared Contracts version (.npon-v3-contracts-version missing). Run without -SkipPack."
        }

        foreach ($v3Pkg in $expectedV3ContractPackages) {
            $expectedV3Nupkg = [System.IO.Path]::Combine($feedDir, ($v3Pkg + "." + $resolvedV3Version + ".nupkg"))
            $expectedV3Snupkg = [System.IO.Path]::Combine($feedDir, ($v3Pkg + "." + $resolvedV3Version + ".snupkg"))
            if (-not [System.IO.File]::Exists($expectedV3Nupkg)) {
                throw ("Expected packed V3 Contract package missing: " + $expectedV3Nupkg)
            }
            if (-not [System.IO.File]::Exists($expectedV3Snupkg)) {
                throw ("Expected packed V3 Contract symbol package missing: " + $expectedV3Snupkg)
            }
        }

        $upstreamNupkgs = [System.IO.Directory]::GetFiles($feedDir, ("*." + $resolvedVersion + ".nupkg"))
        $v3Nupkgs = [System.IO.Directory]::GetFiles($feedDir, ("*." + $resolvedV3Version + ".nupkg"))
        $actualTotalNupkgs = if ($resolvedV3Version -eq $resolvedVersion) { $upstreamNupkgs.Length } else { $upstreamNupkgs.Length + $v3Nupkgs.Length }
        if ($actualTotalNupkgs -ne 42) {
            throw ("Expected exactly 42 active .nupkg files (5 Core + 21 Infras + 6 Platform + 10 V3 Contracts), found " + $actualTotalNupkgs)
        }

        foreach ($ext in @("*.nupkg", "*.snupkg")) {
            foreach ($pkgFile in [System.IO.Directory]::GetFiles($feedDir, $ext)) {
                $baseName = [System.IO.Path]::GetFileName($pkgFile)
                foreach ($tok in $forbiddenPackedTokens) {
                    if ($baseName.IndexOf($tok, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                        throw ("Forbidden internal package packed in feed: " + $baseName + " (matched " + $tok + ")")
                    }
                }
            }
        }

        $protoDir = [System.IO.Path]::Combine($workspaceRoot, ".npon", "protos")
        $protoManifest = [System.IO.Path]::Combine($protoDir, "proto-manifest.json")
        if (-not [System.IO.File]::Exists($protoManifest)) {
            throw ("Missing exported Proto3 manifest: " + $protoManifest)
        }
        $protoFiles = [System.IO.Directory]::GetFiles($protoDir, "*.proto", [System.IO.SearchOption]::AllDirectories)
        if ($protoFiles.Length -lt 1) {
            throw "Expected at least 1 exported .proto file under .npon/protos, found 0."
        }
        Write-Host ("--> [Feed Mode] Verified {0} active .nupkg (10 V3 Contracts @ {1}) and {2} exported .proto file(s)." -f $actualTotalNupkgs, $resolvedV3Version, $protoFiles.Length)

        $feedConfigPath = [System.IO.Path]::Combine($feedDir, "nuget.feed.config")
        if ([System.IO.Directory]::Exists($feedDir) -and -not [System.IO.File]::Exists($feedConfigPath)) {
            $feedConfigContent = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="npon-local" value="." />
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
            $feedConfigContent = $feedConfigContent.Replace("`r`n", "`n")
            [System.IO.File]::WriteAllText($feedConfigPath, $feedConfigContent, (New-Object System.Text.UTF8Encoding($false)))
        }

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

        Write-Host "--> [Feed Mode] Standalone per-repo restore check (without --configfile)..."
        $prevLocalFeed = $env:NPON_LOCAL_FEED
        try {
            foreach ($standaloneRepo in @("NpOn.Core.Infras", "NpOn.Platform", "NpOn.Net.V3")) {
                Write-Host ("    -> cd {0} && dotnet restore {0}.slnx (no --configfile)" -f $standaloneRepo)
                if ($feedDir -ne $defaultFeedDir) {
                    $env:NPON_LOCAL_FEED = $feedDir
                }
                else {
                    Remove-Item Env:NPON_LOCAL_FEED -ErrorAction SilentlyContinue
                }
                Push-Location ([System.IO.Path]::Combine($workspaceRoot, $standaloneRepo))
                try {
                    Invoke-DotNet @(
                        "restore", ($standaloneRepo + ".slnx"),
                        "--no-http-cache",
                        "-p:UseLocalProjectReferences=false",
                        ("-p:NpOnCoreVersion=" + $resolvedVersion),
                        ("-p:NpOnCoreInfrasVersion=" + $resolvedVersion),
                        ("-p:NpOnPlatformVersion=" + $resolvedVersion)
                    )
                }
                finally {
                    Pop-Location
                }
            }
        }
        finally {
            if ($null -eq $prevLocalFeed) {
                Remove-Item Env:NPON_LOCAL_FEED -ErrorAction SilentlyContinue
            }
            else {
                $env:NPON_LOCAL_FEED = $prevLocalFeed
            }
        }

        $props = @(
            "-p:UseLocalProjectReferences=false",
            ("-p:NpOnCoreVersion=" + $resolvedVersion),
            ("-p:NpOnCoreInfrasVersion=" + $resolvedVersion),
            ("-p:NpOnPlatformVersion=" + $resolvedVersion)
        )

        foreach ($sln in $repos) {
            Write-Host ("--> [Feed Mode] Restore, Build & Test: {0} (Upstream={1})" -f $sln, $resolvedVersion)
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
