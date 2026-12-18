[CmdletBinding()]
param(
    [ValidateSet("docker", "k3s", "down", "status")]
    [string]$Mode = "docker",
    [ValidateSet("local-dev", "optional-providers", "envoy-mesh", "prod", "prod-envoy-mesh", "kafka-redpanda")]
    [string]$Overlay = "local-dev",
    [switch]$WithInfra,
    [switch]$NoBuild,
    [switch]$Envoy
)

$ErrorActionPreference = "Stop"

function Normalize-Slashes {
    param([string]$PathValue)
    return $PathValue.Replace('\', '/')
}

function Get-UpstreamContentHash8 {
    param(
        [string]$RootDir,
        [string]$BuildConfiguration = "Release"
    )
    $extensions = @(".cs", ".csproj", ".props", ".targets", ".slnx", ".sql")
    $candidates = New-Object System.Collections.Generic.List[string]

    foreach ($repo in @("NpOn.Core", "NpOn.Core.Infras", "NpOn.Platform")) {
        $repoDir = [System.IO.Path]::Combine($RootDir, $repo)
        if (-not [System.IO.Directory]::Exists($repoDir)) {
            continue
        }
        foreach ($file in [System.IO.Directory]::EnumerateFiles($repoDir, "*", [System.IO.SearchOption]::AllDirectories)) {
            $rel = Normalize-Slashes ($file.Substring($RootDir.Length).TrimStart('\', '/'))
            if ($rel -match '(^|/)(bin|obj|\.git|tests)(/|$)') {
                continue
            }
            $ext = [System.IO.Path]::GetExtension($file)
            $fileName = [System.IO.Path]::GetFileName($file)
            if (($extensions -ccontains $ext) -or ($fileName -ceq "README.md")) {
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
        # Must match scripts/pack-feed.ps1 manifest format.
        $cfgBytes = $utf8.GetBytes(("configuration:" + $BuildConfiguration + "`n"))
        $null = $manifestSha.TransformBlock($cfgBytes, 0, $cfgBytes.Length, $null, 0)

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

function Resolve-NuGetFeed {
    param(
        [string]$AllRoot,
        [string]$LocalFeedDir
    )
    $packScript = Join-Path $AllRoot "scripts/pack-feed.ps1"
    $hasSiblings = (Test-Path (Join-Path $AllRoot "NpOn.Core")) -and
                   (Test-Path (Join-Path $AllRoot "NpOn.Core.Infras")) -and
                   (Test-Path (Join-Path $AllRoot "NpOn.Platform")) -and
                   (Test-Path $packScript)

    if ($hasSiblings) {
        $expectedSha8 = Get-UpstreamContentHash8 -RootDir $AllRoot -BuildConfiguration "Release"
        $expectedVersion = "3.0.0-dev." + $expectedSha8
        $markerPath = Join-Path $LocalFeedDir ".npon-feed-version"
        $currentVersion = ""
        if (Test-Path $markerPath) {
            $currentVersion = ([System.IO.File]::ReadAllText($markerPath)).Trim()
        }

        if ($currentVersion -eq $expectedVersion) {
            Write-Host "[dev-up] Monorepo local NuGet feed up-to-date ($currentVersion)." -ForegroundColor Gray
        }
        else {
            Write-Host "[dev-up] Packing monorepo local NuGet feed ($expectedVersion, previous='$currentVersion')..." -ForegroundColor Yellow
            & $packScript -Configuration Release -Feed $LocalFeedDir -Version $expectedVersion
            if ($LASTEXITCODE -ne 0) { throw "pack-feed.ps1 failed" }
        }
        $env:NPON_LOCAL_FEED = $LocalFeedDir
        return $LocalFeedDir
    }

    if (-not [string]::IsNullOrWhiteSpace($env:NPON_LOCAL_FEED) -and [System.IO.Directory]::Exists($env:NPON_LOCAL_FEED)) {
        $nupkgs = [System.IO.Directory]::GetFiles($env:NPON_LOCAL_FEED, "*.nupkg")
        if ($nupkgs.Length -gt 0) {
            Write-Host "[dev-up] Standalone mode: using local NuGet feed at $($env:NPON_LOCAL_FEED)." -ForegroundColor Gray
            return $env:NPON_LOCAL_FEED
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($env:NPON_NUGET_TOKEN)) {
        Write-Host "[dev-up] Standalone mode: using authenticated npon-github NuGet feed via BuildKit secret." -ForegroundColor Gray
    }
    else {
        Write-Host "[dev-up] Standalone mode: no sibling repos or NPON_LOCAL_FEED found; building against npon-github (set NPON_NUGET_TOKEN or NPON_LOCAL_FEED if private packages are required)." -ForegroundColor Yellow
    }
    return ""
}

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

function Read-EnvMap {
    param([string]$EnvPath)
    $map = @{}
    foreach ($line in (Get-Content -Path $EnvPath)) {
        if ($line -match "^([A-Z0-9_]+)=(.*)$") {
            $map[$matches[1]] = $matches[2]
        }
    }
    return $map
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

function Sync-MeshCertSecret {
    param(
        [string]$Namespace,
        [string]$SecretName,
        [string]$CaCrtPath,
        [string]$SvidCrtPath,
        [string]$SvidKeyPath
    )
    $yaml = & kubectl -n $Namespace create secret generic $SecretName `
        "--from-file=ca.crt=$CaCrtPath" `
        "--from-file=svid.crt=$SvidCrtPath" `
        "--from-file=svid.key=$SvidKeyPath" `
        --dry-run=client -o yaml
    if ($LASTEXITCODE -ne 0) {
        throw "Failed rendering mesh cert secret $Namespace/$SecretName"
    }
    $yaml | & kubectl apply -f - | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Failed applying mesh cert secret $Namespace/$SecretName"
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

    $grafanaSecretsEnv = Join-Path $v3Root "deploy/kubernetes/overlays/local-dev/.env.grafana.local-dev"
    $grafanaTemplate = Join-Path $v3Root "deploy/kubernetes/overlays/local-dev/secrets/grafana/.env.example"
    Ensure-EnvFile -TemplatePath $grafanaTemplate -TargetPath $grafanaSecretsEnv -HostIp $hostIp

    if ($Mode -eq "down") {
        if (Get-Command docker -ErrorAction SilentlyContinue) {
            $downArgs = @("compose", "--env-file", $dockerEnv, "-f", (Join-Path $dockerDir "compose.yaml"))
            if ($Envoy.IsPresent) {
                $downArgs += @("-f", (Join-Path $dockerDir "compose.envoy.yaml"))
            }
            $downArgs += "down"
            & docker @downArgs
        }
        if (Get-Command kubectl -ErrorAction SilentlyContinue) {
            & kubectl delete -k $k8sOverlayDir --ignore-not-found=true
        }
        return
    }

    if ($Mode -eq "status") {
        if (Get-Command docker -ErrorAction SilentlyContinue) {
            $statusArgs = @("compose", "--env-file", $dockerEnv, "-f", (Join-Path $dockerDir "compose.yaml"))
            if ($Envoy.IsPresent) {
                $statusArgs += @("-f", (Join-Path $dockerDir "compose.envoy.yaml"))
            }
            $statusArgs += "ps"
            & docker @statusArgs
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

        if ($Envoy.IsPresent) {
            $envoyDir = Join-Path $dockerDir "envoy"
            $envoyCertsDir = Join-Path $envoyDir "certs"
            $hasAllDockerCerts = (Test-Path (Join-Path $envoyCertsDir "envoy-edge.crt")) -and
                                 (Test-Path (Join-Path $envoyCertsDir "sso.crt")) -and
                                 (Test-Path (Join-Path $envoyCertsDir "accountservice.crt")) -and
                                 (Test-Path (Join-Path $envoyCertsDir "trackerservice.crt"))
            if (-not $hasAllDockerCerts) {
                & (Join-Path $envoyDir "gen-certs.ps1") -Target "docker"
                if ($LASTEXITCODE -ne 0) { throw "Failed generating Docker Envoy certificates" }
            }
        }

        $composeArgs = @("compose", "--env-file", $dockerEnv, "-f", (Join-Path $dockerDir "compose.yaml"))
        if (-not $NoBuild.IsPresent) {
            $resolvedFeed = Resolve-NuGetFeed -AllRoot $allRoot -LocalFeedDir $localFeedDir
            if (-not [string]::IsNullOrWhiteSpace($resolvedFeed)) {
                $composeArgs += @("-f", (Join-Path $dockerDir "compose.local-feed.yaml"))
            }
            elseif (-not [string]::IsNullOrWhiteSpace($env:NPON_NUGET_TOKEN)) {
                $githubOverride = Join-Path $dockerDir "compose.github-feed.yaml"
                if (Test-Path $githubOverride) {
                    $composeArgs += @("-f", $githubOverride)
                }
            }
            if ($Envoy.IsPresent) {
                $composeArgs += @("-f", (Join-Path $dockerDir "compose.envoy.yaml"))
            }
            $catalogScript = Join-Path $PSScriptRoot "build-query-catalogs.ps1"
            if (Test-Path $catalogScript) {
                & $catalogScript
                if ($LASTEXITCODE -ne 0) { throw "build-query-catalogs.ps1 failed" }
            }
            $composeArgs += @("up", "-d", "--build")
        }
        else {
            if ($Envoy.IsPresent) {
                $composeArgs += @("-f", (Join-Path $dockerDir "compose.envoy.yaml"))
            }
            $composeArgs += @("up", "-d")
        }
        $env:DOCKER_BUILDKIT = "1"
        & docker @composeArgs
        if ($LASTEXITCODE -ne 0) { throw "docker compose up failed" }
        Write-Host "[dev-up] Docker Compose stack started." -ForegroundColor Green
        return
    }

    if ($Mode -eq "k3s") {
        if (-not $NoBuild.IsPresent) {
            $resolvedFeed = Resolve-NuGetFeed -AllRoot $allRoot -LocalFeedDir $localFeedDir
            $catalogScript = Join-Path $PSScriptRoot "build-query-catalogs.ps1"
            if (-not (Test-Path $catalogScript)) {
                throw "Missing build-query-catalogs.ps1 at $catalogScript"
            }
            & $catalogScript
            if ($LASTEXITCODE -ne 0) { throw "build-query-catalogs.ps1 failed" }

            $buildExtraArgs = @()
            if (-not [string]::IsNullOrWhiteSpace($resolvedFeed)) {
                $buildExtraArgs += @("--build-context", ("npon-feed=" + $resolvedFeed))
            }
            elseif (-not [string]::IsNullOrWhiteSpace($env:NPON_NUGET_TOKEN)) {
                $buildExtraArgs += @("--secret", "id=npon_nuget_token,env=NPON_NUGET_TOKEN")
                if (-not [string]::IsNullOrWhiteSpace($env:NPON_NUGET_USER)) {
                    $buildExtraArgs += @("--build-arg", ("NPON_NUGET_USER=" + $env:NPON_NUGET_USER))
                }
                if (-not [string]::IsNullOrWhiteSpace($env:NUGET_SOURCE_URL)) {
                    $buildExtraArgs += @("--build-arg", ("NUGET_SOURCE_URL=" + $env:NUGET_SOURCE_URL))
                }
            }

            $env:DOCKER_BUILDKIT = "1"
            & docker build @buildExtraArgs -f "src/Services/Account/Service/NpOn.AccountService/Dockerfile" -t npon-v3-account:latest .
            if ($LASTEXITCODE -ne 0) { throw "Failed building npon-v3-account image" }
            & docker build @buildExtraArgs -f "src/Services/Tracker/Service/NpOn.TrackerService/Dockerfile" -t npon-v3-tracker:latest .
            if ($LASTEXITCODE -ne 0) { throw "Failed building npon-v3-tracker image" }
            & docker build @buildExtraArgs -f "src/Gateways/NpOn.SSO/Dockerfile" -t npon-v3-sso:latest .
            if ($LASTEXITCODE -ne 0) { throw "Failed building npon-v3-sso image" }

            if (Get-Command k3s -ErrorAction SilentlyContinue) {
                foreach ($img in @("npon-v3-account:latest", "npon-v3-tracker:latest", "npon-v3-sso:latest")) {
                    Write-Host "[dev-up] Importing $img into k3s containerd..." -ForegroundColor Cyan
                    $useSudo = (Get-Command sudo -ErrorAction SilentlyContinue) -and ($env:USER -ne "root")
                    if ($useSudo) {
                        & docker save $img | & sudo k3s ctr images import -
                    }
                    else {
                        & docker save $img | & k3s ctr images import -
                    }
                    if ($LASTEXITCODE -ne 0) { throw "Failed importing $img into k3s containerd" }
                }
            }
        }

        $namespacesYaml = Join-Path $v3Root "deploy/kubernetes/base/00-namespaces/namespaces.yaml"
        & kubectl apply -f $namespacesYaml
        if ($LASTEXITCODE -ne 0) { throw "Failed applying namespaces from $namespacesYaml" }

        $secretMap = Read-EnvMap -EnvPath $localDevSecretsEnv
        $grafanaMap = Read-EnvMap -EnvPath $grafanaSecretsEnv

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
            Sync-K8sSecretLiterals -Namespace "npon-observability" -SecretName "grafana-secret" -Literals @{
                GF_SECURITY_ADMIN_USER     = $grafanaMap["GF_SECURITY_ADMIN_USER"]
                GF_SECURITY_ADMIN_PASSWORD = $grafanaMap["GF_SECURITY_ADMIN_PASSWORD"]
                CLICKHOUSE_USER            = $secretMap["CLICKHOUSE_USER"]
                CLICKHOUSE_PASSWORD        = $secretMap["CLICKHOUSE_PASSWORD"]
            }
        }

        if ($Overlay -eq "envoy-mesh" -or $Overlay -eq "prod-envoy-mesh") {
            $envoyDir = Join-Path $v3Root "deploy/docker/envoy"
            $envoyCertsDir = Join-Path $envoyDir "certs"
            if (-not (Test-Path (Join-Path $envoyCertsDir "k8s-account-service.crt")) -or -not (Test-Path (Join-Path $envoyCertsDir "k8s-envoy-edge-gateway.crt"))) {
                & (Join-Path $envoyDir "gen-certs.ps1") -Target "k8s"
                if ($LASTEXITCODE -ne 0) { throw "Failed generating Envoy mesh certificates" }
            }
            $caCrt = Join-Path $envoyCertsDir "ca.crt"
            Sync-MeshCertSecret -Namespace "npon-apps" -SecretName "npon-mesh-certs-edge" `
                -CaCrtPath $caCrt `
                -SvidCrtPath (Join-Path $envoyCertsDir "k8s-envoy-edge-gateway.crt") `
                -SvidKeyPath (Join-Path $envoyCertsDir "k8s-envoy-edge-gateway.key")
            Sync-MeshCertSecret -Namespace "npon-apps" -SecretName "npon-mesh-certs-sso" `
                -CaCrtPath $caCrt `
                -SvidCrtPath (Join-Path $envoyCertsDir "k8s-sso-controller.crt") `
                -SvidKeyPath (Join-Path $envoyCertsDir "k8s-sso-controller.key")
            Sync-MeshCertSecret -Namespace "npon-apps" -SecretName "npon-mesh-certs-account" `
                -CaCrtPath $caCrt `
                -SvidCrtPath (Join-Path $envoyCertsDir "k8s-account-service.crt") `
                -SvidKeyPath (Join-Path $envoyCertsDir "k8s-account-service.key")
            Sync-MeshCertSecret -Namespace "npon-apps" -SecretName "npon-mesh-certs-tracker" `
                -CaCrtPath $caCrt `
                -SvidCrtPath (Join-Path $envoyCertsDir "k8s-tracker-service.crt") `
                -SvidKeyPath (Join-Path $envoyCertsDir "k8s-tracker-service.key")
        }

        & kubectl apply -k $k8sOverlayDir
        if ($LASTEXITCODE -ne 0) { throw "kubectl apply -k failed for $k8sOverlayDir" }

        Write-Host "[dev-up] k3s secrets synced (all 7) and Kustomize overlay '$Overlay' applied." -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
