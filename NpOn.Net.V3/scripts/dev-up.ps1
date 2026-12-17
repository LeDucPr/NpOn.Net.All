[CmdletBinding()]
param(
    [ValidateSet("docker", "k3s", "down", "status")]
    [string]$Mode = "docker",
    [ValidateSet("local-dev", "optional-providers", "envoy-mesh")]
    [string]$Overlay = "local-dev",
    [switch]$WithInfra,
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"

function Resolve-HostIp {
    try {
        $hostName = [System.Net.Dns]::GetHostName()
        $addrs = [System.Net.Dns]::GetHostAddresses($hostName)
        foreach ($addr in $addrs) {
            if ($addr.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork -and
                -not [System.Net.IPAddress]::IsLoopback($addr)) {
                $ipStr = $addr.ToString()
                if (-not $ipStr.StartsWith("169.254.")) {
                    return $ipStr
                }
            }
        }
    }
    catch {
        # Fallback to loopback when DNS lookup is unavailable.
    }
    return "127.0.0.1"
}

function New-RandomSecret {
    param([int]$Bytes = 24)
    $buf = New-Object byte[] $Bytes
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $rng.GetBytes($buf)
    }
    finally {
        $rng.Dispose()
    }
    return ([System.BitConverter]::ToString($buf) -replace "-", "").ToLowerInvariant()
}

function Ensure-EnvFile {
    param(
        [string]$TemplatePath,
        [string]$TargetPath,
        [string]$HostIp
    )
    if (Test-Path $TargetPath) {
        return
    }
    if (-not (Test-Path $TemplatePath)) {
        throw "Missing template file: $TemplatePath"
    }

    $lines = Get-Content -Path $TemplatePath
    $out = New-Object System.Collections.Generic.List[string]
    foreach ($line in $lines) {
        if ($line -match "^HOST_IP=") {
            $out.Add("HOST_IP=$HostIp")
        }
        elseif ($line -match "^([A-Z0-9_]+)=CHANGE_ME_.*$") {
            $key = $matches[1]
            $out.Add("$key=$(New-RandomSecret 24)")
        }
        else {
            $out.Add($line)
        }
    }
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($TargetPath, (($out -join "`n") + "`n"), $utf8NoBom)
    Write-Host "[dev-up] Generated dev secrets file: $TargetPath" -ForegroundColor Green
}

function Sync-K8sSecretLiterals {
    param(
        [string]$Namespace,
        [string]$SecretName,
        [hashtable]$Literals
    )
    $kubectlArgs = @("-n", $Namespace, "create", "secret", "generic", $SecretName)
    foreach ($entry in $Literals.GetEnumerator()) {
        $kubectlArgs += ("--from-literal=" + $entry.Key + "=" + $entry.Value)
    }
    $kubectlArgs += @("--dry-run=client", "-o", "yaml")
    $yaml = & kubectl @kubectlArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Failed rendering secret $Namespace/$SecretName"
    }
    $yaml | & kubectl apply -f - | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Failed applying secret $Namespace/$SecretName"
    }
}

$v3Root = Split-Path -Parent $PSScriptRoot
$allRoot = Split-Path -Parent $v3Root
$dockerDir = Join-Path $v3Root "deploy/docker"
$k8sOverlayDir = Join-Path $v3Root ("deploy/kubernetes/overlays/" + $Overlay)
$localFeedDir = Join-Path $allRoot ".npon/packages"
$hostIp = Resolve-HostIp

Push-Location $v3Root
try {
    $env:HOST_IP = $hostIp
    Write-Host "[dev-up] Mode=$Mode Overlay=$Overlay HostIP=$hostIp" -ForegroundColor Cyan

    $dockerEnv = Join-Path $dockerDir ".env"
    $dockerEnvExample = Join-Path $dockerDir ".env.example"
    Ensure-EnvFile -TemplatePath $dockerEnvExample -TargetPath $dockerEnv -HostIp $hostIp

    $localDevSecretsEnv = Join-Path $v3Root "deploy/kubernetes/overlays/local-dev/.env.local-dev"
    $localDevTemplate = Join-Path $v3Root "deploy/kubernetes/overlays/local-dev/secrets/npon-apps/.env.example"
    Ensure-EnvFile -TemplatePath $localDevTemplate -TargetPath $localDevSecretsEnv -HostIp $hostIp

    if ($Mode -eq "down") {
        if (Get-Command docker -ErrorAction SilentlyContinue) {
            & docker compose --env-file $dockerEnv -f (Join-Path $dockerDir "compose.yaml") down
        }
        if (Get-Command kubectl -ErrorAction SilentlyContinue) {
            & kubectl delete -k $k8sOverlayDir --ignore-not-found=true
        }
        return
    }

    if ($Mode -eq "status") {
        if (Get-Command docker -ErrorAction SilentlyContinue) {
            & docker compose --env-file $dockerEnv -f (Join-Path $dockerDir "compose.yaml") ps
        }
        if (Get-Command kubectl -ErrorAction SilentlyContinue) {
            & kubectl get pods,svc -n npon-apps
        }
        return
    }

    if ($Mode -eq "docker") {
        if ($WithInfra.IsPresent) {
            foreach ($infra in @("postgres", "clickhouse", "dragonfly", "rabbitmq")) {
                $infraCompose = Join-Path $dockerDir ("infra/" + $infra + "/compose.yaml")
                if (Test-Path $infraCompose) {
                    & docker compose --env-file $dockerEnv -f $infraCompose up -d
                    if ($LASTEXITCODE -ne 0) { throw "Failed starting infra/$infra" }
                }
            }
        }

        $composeArgs = @("compose", "--env-file", $dockerEnv, "-f", (Join-Path $dockerDir "compose.yaml"), "up", "-d")
        if (-not $NoBuild.IsPresent) {
            if (-not (Test-Path (Join-Path $localFeedDir ".npon-feed-version"))) {
                $packScript = Join-Path $allRoot "scripts/pack-feed.ps1"
                if (Test-Path $packScript) {
                    & $packScript -Configuration Release -Feed $localFeedDir
                }
            }
            $composeArgs += "--build"
        }
        & docker @composeArgs
        if ($LASTEXITCODE -ne 0) { throw "docker compose up failed" }
        Write-Host "[dev-up] Docker Compose stack started." -ForegroundColor Green
        return
    }

    if ($Mode -eq "k3s") {
        if (-not $NoBuild.IsPresent) {
            $feedVersionMarker = Join-Path $localFeedDir ".npon-feed-version"
            if (-not (Test-Path $feedVersionMarker)) {
                $packScript = Join-Path $allRoot "scripts/pack-feed.ps1"
                if (-not (Test-Path $packScript)) {
                    throw "Missing pack-feed.ps1 at $packScript and feed marker not found at $feedVersionMarker"
                }
                & $packScript -Configuration Release -Feed $localFeedDir
                if ($LASTEXITCODE -ne 0) { throw "pack-feed.ps1 failed" }
            }

            & docker build --build-context "npon-feed=$localFeedDir" -f "src/Services/Account/Service/NpOn.AccountService/Dockerfile" -t npon-v3-account:latest .
            if ($LASTEXITCODE -ne 0) { throw "Failed building npon-v3-account image" }
            & docker build --build-context "npon-feed=$localFeedDir" -f "src/Services/Tracker/Service/NpOn.TrackerService/Dockerfile" -t npon-v3-tracker:latest .
            if ($LASTEXITCODE -ne 0) { throw "Failed building npon-v3-tracker image" }
            & docker build --build-context "npon-feed=$localFeedDir" -f "src/Gateways/NpOn.SSO/Dockerfile" -t npon-v3-sso:latest .
            if ($LASTEXITCODE -ne 0) { throw "Failed building npon-v3-sso image" }
        }

        & kubectl apply -k $k8sOverlayDir
        if ($LASTEXITCODE -ne 0) { throw "kubectl apply -k failed for $k8sOverlayDir" }

        $secretMap = @{}
        foreach ($line in (Get-Content -Path $localDevSecretsEnv)) {
            if ($line -match "^([A-Z0-9_]+)=(.*)$") {
                $secretMap[$matches[1]] = $matches[2]
            }
        }

        if ($secretMap.Count -gt 0) {
            & kubectl -n npon-apps create secret generic npon-interservice-secret `
                --from-env-file=$localDevSecretsEnv `
                --dry-run=client -o yaml | & kubectl apply -f -
            if ($LASTEXITCODE -ne 0) { throw "Failed syncing npon-apps/npon-interservice-secret" }

            Sync-K8sSecretLiterals -Namespace "npon-data" -SecretName "postgres-secret" -Literals @{
                POSTGRES_USER     = $secretMap["POSTGRES_USER"]
                POSTGRES_PASSWORD = $secretMap["POSTGRES_PASSWORD"]
            }
            Sync-K8sSecretLiterals -Namespace "npon-data" -SecretName "clickhouse-secret" -Literals @{
                CLICKHOUSE_USER     = $secretMap["CLICKHOUSE_USER"]
                CLICKHOUSE_PASSWORD = $secretMap["CLICKHOUSE_PASSWORD"]
            }
            Sync-K8sSecretLiterals -Namespace "npon-messaging" -SecretName "dragonfly-secret" -Literals @{
                REDIS_PASSWORD = $secretMap["REDIS_PASSWORD"]
            }
            Sync-K8sSecretLiterals -Namespace "npon-messaging" -SecretName "rabbitmq-secret" -Literals @{
                RABBITMQ_DEFAULT_USER = $secretMap["RABBITMQ_USER"]
                RABBITMQ_DEFAULT_PASS = $secretMap["RABBITMQ_PASSWORD"]
            }
            Sync-K8sSecretLiterals -Namespace "npon-messaging" -SecretName "redpanda-secret" -Literals @{
                REDPANDA_ADMIN_USER     = $secretMap["KAFKA_SASL_USERNAME"]
                REDPANDA_ADMIN_PASSWORD = $secretMap["KAFKA_SASL_PASSWORD"]
            }
        }

        Write-Host "[dev-up] k3s Kustomize overlay '$Overlay' applied and secrets synced across namespaces." -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
