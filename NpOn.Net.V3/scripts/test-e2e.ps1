[CmdletBinding()]
param(
    [string]$BaseUrl = "",
    [switch]$Envoy,
    [string]$UserName = $env:NPON_E2E_USERNAME,
    [string]$Password = $env:NPON_E2E_PASSWORD
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($BaseUrl)) {
    $BaseUrl = if ($Envoy.IsPresent) { "http://localhost:10000" } else { "http://localhost:14023" }
}
$passed = 0
$failed = 0

function Write-Result {
    param([string]$Name, [bool]$Ok, [string]$Detail = "")
    if ($Ok) {
        $script:passed++
        Write-Host " [PASS] $Name" -ForegroundColor Green -NoNewline
        if ($Detail) { Write-Host " - $Detail" -ForegroundColor Gray } else { Write-Host "" }
    }
    else {
        $script:failed++
        Write-Host " [FAIL] $Name" -ForegroundColor Red -NoNewline
        if ($Detail) { Write-Host " - $Detail" -ForegroundColor Yellow } else { Write-Host "" }
    }
}

function Invoke-Api {
    param(
        [string]$Method,
        [string]$Uri,
        [hashtable]$Headers = @{},
        [string]$Body = ""
    )
    $params = @{
        Uri = $Uri
        Method = $Method
        TimeoutSec = 10
    }
    if ($Headers.Count -gt 0) { $params["Headers"] = $Headers }
    if (-not [string]::IsNullOrEmpty($Body)) {
        $params["ContentType"] = "application/json; charset=utf-8"
        $params["Body"] = [System.Text.Encoding]::UTF8.GetBytes($Body)
    }
    return Invoke-RestMethod @params
}

function Get-HttpStatusCode {
    param($ErrorRecord)
    try {
        if ($ErrorRecord.Exception.Response) {
            return [int]$ErrorRecord.Exception.Response.StatusCode
        }
    }
    catch {}
    return 0
}

Write-Host "======================================================================" -ForegroundColor Cyan
Write-Host "  NpOn.Net V3: END-TO-END GATEWAY TEST SUITE ($BaseUrl)" -ForegroundColor Cyan
Write-Host "======================================================================" -ForegroundColor Cyan

# 1. Health & Anonymous Endpoints
try {
    $rootRes = Invoke-Api -Method "Get" -Uri "$BaseUrl/"
    Write-Result "GET /" ($rootRes -match "SSO") "$rootRes"
}
catch {
    Write-Result "GET /" $false $_.Exception.Message
}

try {
    $healthRes = Invoke-Api -Method "Get" -Uri "$BaseUrl/healthz"
    Write-Result "GET /healthz" ($healthRes.status -eq "healthy") "$($healthRes.service)"
}
catch {
    Write-Result "GET /healthz" $false $_.Exception.Message
}

try {
    $pingRes = Invoke-Api -Method "Get" -Uri "$BaseUrl/api/v3/GatewayHealth/ping"
    Write-Result "GET /api/v3/GatewayHealth/ping" ($pingRes.status -eq "ok") "$($pingRes.mode)"
}
catch {
    Write-Result "GET /api/v3/GatewayHealth/ping" $false $_.Exception.Message
}

if ($Envoy.IsPresent) {
    try {
        $v1PingRes = Invoke-Api -Method "Get" -Uri "$BaseUrl/v1/GatewayHealth/ping"
        Write-Result "GET /v1/GatewayHealth/ping" ($v1PingRes.status -eq "ok") "$($v1PingRes.mode)"
    }
    catch {
        Write-Result "GET /v1/GatewayHealth/ping" $false $_.Exception.Message
    }

    try {
        $jwksRes = Invoke-Api -Method "Get" -Uri "$BaseUrl/.well-known/jwks.json"
        Write-Result "GET /.well-known/jwks.json (Envoy Edge mTLS -> AccountService)" ($null -ne $jwksRes.keys)
    }
    catch {
        Write-Result "GET /.well-known/jwks.json (Envoy Edge mTLS -> AccountService)" $false $_.Exception.Message
    }

    try {
        $null = Invoke-Api -Method "Get" -Uri "$BaseUrl/v1/nonexistent"
        Write-Result "GET /v1/nonexistent (Envoy Edge catch-all -> 404)" $false "Expected 404"
    }
    catch {
        $code = Get-HttpStatusCode $_
        Write-Result "GET /v1/nonexistent (Envoy Edge catch-all -> 404)" ($code -eq 404 -or $_.Exception.Message -match "404") "HTTP $code"
    }
}

# 2. Ephemeral Signup (when credentials are not provided via env)
$token = $null
$refreshToken = $null
$accountId = $null

if ([string]::IsNullOrWhiteSpace($UserName) -or [string]::IsNullOrWhiteSpace($Password)) {
    $suffix = [System.Guid]::NewGuid().ToString("N").Substring(0, 8)
    $UserName = "e2e_$suffix"
    $Password = "NpOnV3!${suffix}_Az9"
    $signupPayload = @{
        Email = "$UserName@npon.local"
        PhoneNumber = "09" + ((Get-Random -Minimum 10000000 -Maximum 99999999).ToString())
        UserName = $UserName
        Password = $Password
        FullName = "E2E Verification User"
        AuthType = 2
    } | ConvertTo-Json

    try {
        $signupRes = Invoke-Api -Method "Post" -Uri "$BaseUrl/api/Account/Signup" -Body $signupPayload
        $ok = ($signupRes.status -eq $true) -and ($null -ne $signupRes.data.model.token)
        if ($ok) {
            $token = $signupRes.data.model.token
            $refreshToken = $signupRes.data.model.refreshToken
            $accountId = $signupRes.data.model.accountId
        }
        Write-Result "POST /api/Account/Signup (Ephemeral user $UserName)" $ok
    }
    catch {
        Write-Result "POST /api/Account/Signup (Ephemeral user $UserName)" $false $_.Exception.Message
    }
}

# 3. Login & Fault Rejection
$loginPayload = @{ UserName = $UserName; Password = $Password; AuthType = 2 } | ConvertTo-Json
try {
    $loginRes = Invoke-Api -Method "Post" -Uri "$BaseUrl/api/Account/Login" -Body $loginPayload
    $ok = ($loginRes.status -eq $true) -and ($null -ne $loginRes.data.model.token)
    if ($ok) {
        $token = $loginRes.data.model.token
        $refreshToken = $loginRes.data.model.refreshToken
        $accountId = $loginRes.data.model.accountId
    }
    Write-Result "POST /api/Account/Login (Valid user)" $ok
}
catch {
    Write-Result "POST /api/Account/Login (Valid user)" $false $_.Exception.Message
}

# 4. Fail-Closed 401 Checks
try {
    $null = Invoke-Api -Method "Post" -Uri "$BaseUrl/api/AccountInfo/GetAccountInfo" -Body "{}"
    Write-Result "POST /api/AccountInfo/GetAccountInfo (No token -> 401)" $false "Expected 401"
}
catch {
    $code = Get-HttpStatusCode $_
    Write-Result "POST /api/AccountInfo/GetAccountInfo (No token -> 401)" ($code -eq 401 -or $_.Exception.Message -match "401") "HTTP $code"
}

try {
    $fakeHdr = @{ Authorization = "Bearer invalid.jwt.signature" }
    $null = Invoke-Api -Method "Post" -Uri "$BaseUrl/api/AccountInfo/GetAccountInfo" -Headers $fakeHdr -Body "{}"
    Write-Result "POST /api/AccountInfo/GetAccountInfo (Forged token -> 401)" $false "Expected 401"
}
catch {
    $code = Get-HttpStatusCode $_
    Write-Result "POST /api/AccountInfo/GetAccountInfo (Forged token -> 401)" ($code -eq 401 -or $_.Exception.Message -match "401") "HTTP $code"
}

# 5. Authenticated Endpoints & RefreshToken & Logout Push Revocation
if (-not [string]::IsNullOrWhiteSpace($token)) {
    $authHdr = @{ Authorization = "Bearer $token" }
    try {
        $infoRes = Invoke-Api -Method "Post" -Uri "$BaseUrl/api/AccountInfo/GetAccountInfo" -Headers $authHdr -Body "{}"
        Write-Result "POST /api/AccountInfo/GetAccountInfo (Authorized)" ($infoRes.status -eq $true)
    }
    catch {
        Write-Result "POST /api/AccountInfo/GetAccountInfo (Authorized)" $false $_.Exception.Message
    }

    if (-not [string]::IsNullOrWhiteSpace($refreshToken)) {
        $refreshBody = @{ RefreshToken = $refreshToken; AuthType = 2; DeviceInfo = "V3-E2E" } | ConvertTo-Json
        try {
            $refRes = Invoke-Api -Method "Post" -Uri "$BaseUrl/api/Account/RefreshToken" -Headers $authHdr -Body $refreshBody
            $ok = ($refRes.status -eq $true) -and ($null -ne $refRes.data.model.token)
            if ($ok) {
                $token = $refRes.data.model.token
                $authHdr = @{ Authorization = "Bearer $token" }
            }
            Write-Result "POST /api/Account/RefreshToken" $ok
        }
        catch {
            Write-Result "POST /api/Account/RefreshToken" $false $_.Exception.Message
        }
    }

    try {
        $logoutRes = Invoke-Api -Method "Post" -Uri "$BaseUrl/api/Account/Logout" -Headers $authHdr -Body "{}"
        Write-Result "POST /api/Account/Logout" ($logoutRes.status -eq $true)
    }
    catch {
        Write-Result "POST /api/Account/Logout" $false $_.Exception.Message
    }
}

Write-Host "`nSummary: Passed=$passed Failed=$failed" -ForegroundColor $(if ($failed -eq 0) { "Green" } else { "Red" })
if ($failed -gt 0) { exit 1 }
