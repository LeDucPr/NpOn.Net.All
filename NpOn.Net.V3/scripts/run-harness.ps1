[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$LiveIntegration,
    [switch]$RunBenchmarks,
    [switch]$UseFeedMode,
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$v3Root = Split-Path -Parent $PSScriptRoot
$allRoot = Split-Path -Parent $v3Root
$useLocalRefs = if ($UseFeedMode.IsPresent) { "false" } else { "true" }
$sw = [System.Diagnostics.Stopwatch]::StartNew()

Push-Location $v3Root
try {
    Write-Host "================================================================================" -ForegroundColor Cyan
    Write-Host "  NPON.NET V3 VERIFICATION HARNESS (5-STAGE)" -ForegroundColor Cyan
    Write-Host "  Root: $v3Root | Configuration: $Configuration | UseLocalProjectReferences: $useLocalRefs" -ForegroundColor Cyan
    Write-Host "================================================================================" -ForegroundColor Cyan

    # Stage 1: Architecture, Hygiene & Build
    Write-Host "`n[Stage 1] Workspace Hygiene, Architecture & Solution Build..." -ForegroundColor Yellow
    $verifyScript = Join-Path $allRoot "scripts/verify-workspace.ps1"
    if (Test-Path $verifyScript) {
        & $verifyScript -Mode hygiene
    }

    if (-not $SkipBuild.IsPresent) {
        & dotnet build "NpOn.Net.V3.slnx" -c $Configuration ("-p:UseLocalProjectReferences=" + $useLocalRefs) --nologo
        if ($LASTEXITCODE -ne 0) { throw "Stage 1 failed: NpOn.Net.V3.slnx build failed." }
    }

    & dotnet test "tests/NpOn.Architecture.Tests/NpOn.Architecture.Tests.csproj" -c $Configuration --no-build ("-p:UseLocalProjectReferences=" + $useLocalRefs) --nologo
    if ($LASTEXITCODE -ne 0) { throw "Stage 1 failed: NpOn.Architecture.Tests failed." }
    Write-Host "[PASS] Stage 1: Architecture & Build verified." -ForegroundColor Green

    # Stage 2: Automated Verification Tests
    Write-Host "`n[Stage 2] Integration & Service Verification Tests..." -ForegroundColor Yellow
    $testArgs = @("test", "tests/NpOn.Integration.Tests/NpOn.Integration.Tests.csproj", "-c", $Configuration, "--no-build", ("-p:UseLocalProjectReferences=" + $useLocalRefs), "--nologo")
    if (-not $LiveIntegration.IsPresent) {
        $testArgs += @("--filter", "Category!=Integration")
    }
    & dotnet @testArgs
    if ($LASTEXITCODE -ne 0) { throw "Stage 2 failed: NpOn.Integration.Tests failed." }
    Write-Host "[PASS] Stage 2: Integration Tests verified." -ForegroundColor Green

    # Stage 3: Performance & Zero-Allocation Benchmarks
    Write-Host "`n[Stage 3] Performance & Zero-Allocation Benchmarks..." -ForegroundColor Yellow
    if ($RunBenchmarks.IsPresent) {
        & dotnet run --project "tests/NpOn.OmsDapper/NpOn.OmsDapper.csproj" -c $Configuration --no-build ("-p:UseLocalProjectReferences=" + $useLocalRefs) -- --auto --runs 3
        if ($LASTEXITCODE -ne 0) { throw "Stage 3 failed: NpOn.OmsDapper benchmark failed." }
    }
    else {
        Write-Host "[INFO] Skipping live NpOn.OmsDapper benchmark (pass -RunBenchmarks to execute)." -ForegroundColor Gray
    }
    Write-Host "[PASS] Stage 3: Performance stage completed." -ForegroundColor Green

    # Stage 4: Human-Readable Reporting
    Write-Host "`n[Stage 4] Summary Report..." -ForegroundColor Yellow
    $sw.Stop()
    Write-Host ("  Elapsed: {0:N2}s | Status: PASS" -f $sw.Elapsed.TotalSeconds) -ForegroundColor Green

    # Stage 5: Runtime Diagnostics
    Write-Host "`n[Stage 5] Runtime Diagnostics..." -ForegroundColor Yellow
    $wsMb = [Math]::Round(([System.Diagnostics.Process]::GetCurrentProcess().WorkingSet64 / 1MB), 2)
    $availWorkers = 0
    $availIo = 0
    [System.Threading.ThreadPool]::GetAvailableThreads([ref]$availWorkers, [ref]$availIo)
    Write-Host "  WorkingSet: ${wsMb} MB | ThreadPool Workers Available: $availWorkers (IOCP: $availIo)" -ForegroundColor Gray
    Write-Host "[PASS] All 5 V3 Harness stages completed cleanly." -ForegroundColor Green
}
finally {
    Pop-Location
}
