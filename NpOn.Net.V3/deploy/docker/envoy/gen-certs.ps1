param(
    [string]$TrustDomain = "cluster.local",
    [string]$Namespace = "default",
    [string]$K8sNamespace = "npon-apps",
    [ValidateSet("all", "docker", "k8s")]
    [string]$Target = "all",
    [int]$Days = 365
)

$ErrorActionPreference = "Stop"
$certsDir = Join-Path $PSScriptRoot "certs"
if (-not (Test-Path $certsDir)) {
    New-Item -ItemType Directory -Path $certsDir -Force | Out-Null
}

function Resolve-OpenSsl {
    $cmd = Get-Command openssl -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    if ($env:ProgramFiles) {
        $gitOpenSsl = Join-Path $env:ProgramFiles "Git/usr/bin/openssl.exe"
        if (Test-Path $gitOpenSsl) { return $gitOpenSsl }
    }
    return $null
}

$opensslPath = Resolve-OpenSsl
if ($opensslPath) {
    Write-Host "[ENVOY CERTS] Generating SPIFFE mTLS certificates using OpenSSL: $opensslPath" -ForegroundColor Cyan
    $caKey = Join-Path $certsDir "ca.key"
    $caCrt = Join-Path $certsDir "ca.crt"
    $tmpCnf = Join-Path $certsDir "openssl_tmp.cnf"

    @"
[req]
distinguished_name = req_distinguished_name
prompt = no

[req_distinguished_name]
CN = NpOn-ServiceMesh
"@ | Set-Content -Path $tmpCnf -Encoding Ascii

    try {
        if (-not (Test-Path $caKey) -or -not (Test-Path $caCrt)) {
            & $opensslPath req -x509 -newkey rsa:4096 -nodes -sha256 -days 3650 `
                -config $tmpCnf -keyout $caKey -out $caCrt -subj "/CN=NpOn-ServiceMesh-CA" `
                -addext "basicConstraints=critical,CA:TRUE" `
                -addext "keyUsage=critical,keyCertSign,cRLSign"
            if ($LASTEXITCODE -ne 0) { throw "Failed to generate CA certificate." }
        }

        function Issue-MeshSvid {
            param(
                [string]$FilePrefix,
                [string]$ServiceAccount,
                [string]$Ns,
                [string[]]$ExtraDns
            )
            $spiffe = "spiffe://$TrustDomain/ns/$Ns/sa/$ServiceAccount"
            $extFile = Join-Path $certsDir "$FilePrefix.ext"
            $csrFile = Join-Path $certsDir "$FilePrefix.csr"
            $keyFile = Join-Path $certsDir "$FilePrefix.key"
            $crtFile = Join-Path $certsDir "$FilePrefix.crt"

            $sanParts = New-Object System.Collections.Generic.List[string]
            $sanParts.Add("URI:$spiffe")
            $sanParts.Add("DNS:$ServiceAccount")
            foreach ($d in $ExtraDns) {
                if (-not [string]::IsNullOrWhiteSpace($d)) {
                    $sanParts.Add("DNS:$d")
                }
            }
            $sanParts.Add("DNS:localhost")
            $sanParts.Add("IP:127.0.0.1")

            @"
basicConstraints=CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth,clientAuth
subjectAltName=$($sanParts -join ",")
"@ | Set-Content -Path $extFile -Encoding Ascii

            & $opensslPath req -new -newkey rsa:2048 -nodes -config $tmpCnf -keyout $keyFile -out $csrFile -subj "/CN=$ServiceAccount"
            if ($LASTEXITCODE -ne 0) { throw "Failed to create CSR for $FilePrefix" }

            & $opensslPath x509 -req -in $csrFile -CA $caCrt -CAkey $caKey -CAcreateserial `
                -out $crtFile -days $Days -sha256 -extfile $extFile
            if ($LASTEXITCODE -ne 0) { throw "Failed to sign certificate for $FilePrefix" }

            Remove-Item $extFile, $csrFile -Force -ErrorAction SilentlyContinue
            Write-Host "  -> Issued $FilePrefix ($spiffe)" -ForegroundColor Green
        }

        if ($Target -eq "all" -or $Target -eq "docker") {
            Issue-MeshSvid -FilePrefix "envoy-edge" -ServiceAccount "envoy-edge" -Ns $Namespace -ExtraDns @("npon-v3-envoy-edge")
            Issue-MeshSvid -FilePrefix "sso" -ServiceAccount "sso" -Ns $Namespace -ExtraDns @("envoy-sso")
            Issue-MeshSvid -FilePrefix "accountservice" -ServiceAccount "accountservice" -Ns $Namespace -ExtraDns @("envoy-account")
            Issue-MeshSvid -FilePrefix "trackerservice" -ServiceAccount "trackerservice" -Ns $Namespace -ExtraDns @("envoy-tracker")
        }

        if ($Target -eq "all" -or $Target -eq "k8s") {
            Issue-MeshSvid -FilePrefix "k8s-envoy-edge-gateway" -ServiceAccount "envoy-edge-gateway" -Ns $K8sNamespace -ExtraDns @("envoy-edge-gateway.$K8sNamespace.svc.cluster.local", "envoy-edge")
            Issue-MeshSvid -FilePrefix "k8s-sso-controller" -ServiceAccount "sso-controller" -Ns $K8sNamespace -ExtraDns @("sso-controller.$K8sNamespace.svc.cluster.local", "sso-controller-headless", "sso-controller-headless.$K8sNamespace.svc.cluster.local")
            Issue-MeshSvid -FilePrefix "k8s-account-service" -ServiceAccount "account-service" -Ns $K8sNamespace -ExtraDns @("account-service.$K8sNamespace.svc.cluster.local", "account-service-headless", "account-service-headless.$K8sNamespace.svc.cluster.local")
            Issue-MeshSvid -FilePrefix "k8s-tracker-service" -ServiceAccount "tracker-service" -Ns $K8sNamespace -ExtraDns @("tracker-service.$K8sNamespace.svc.cluster.local", "tracker-service-headless", "tracker-service-headless.$K8sNamespace.svc.cluster.local")
        }
    }
    finally {
        Remove-Item $tmpCnf, (Join-Path $certsDir "ca.srl") -Force -ErrorAction SilentlyContinue
    }
}
else {
    Write-Host "[ENVOY CERTS] Local openssl not found; falling back to Docker alpine/openssl..." -ForegroundColor Yellow
    docker run --rm -v "${PSScriptRoot}:/work" -w /work -e TRUST_DOMAIN="$TrustDomain" -e NAMESPACE="$Namespace" -e K8S_NAMESPACE="$K8sNamespace" -e TARGET="$Target" -e DAYS="$Days" alpine/openssl sh -c "apk add --no-cache bash >/dev/null && bash /work/gen-certs.sh"
    if ($LASTEXITCODE -ne 0) { throw "Docker alpine/openssl certificate generation failed." }
}

Write-Host "[ENVOY CERTS] Done. Certificates stored in $certsDir" -ForegroundColor Green
