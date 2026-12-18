#!/usr/bin/env bash
set -euo pipefail

BASE_URL=""
USE_ENVOY=false
USERNAME="${NPON_E2E_USERNAME:-}"
PASSWORD="${NPON_E2E_PASSWORD:-}"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --envoy)
      USE_ENVOY=true
      shift
      ;;
    --base-url)
      BASE_URL="${2:?Missing value for --base-url}"
      shift 2
      ;;
    -*)
      echo "Unknown option: $1" >&2
      exit 1
      ;;
    *)
      if [[ -z "${BASE_URL}" ]]; then
        BASE_URL="$1"
      fi
      shift
      ;;
  esac
done

if [[ -z "${BASE_URL}" ]]; then
  if [[ "${USE_ENVOY}" == "true" ]]; then
    BASE_URL="http://localhost:10000"
  else
    BASE_URL="http://localhost:14023"
  fi
fi

PASSED=0
FAILED=0

report_test() {
  local name="$1"
  local ok="$2"
  local detail="${3:-}"
  if [[ "${ok}" == "true" ]]; then
    PASSED=$((PASSED + 1))
    printf ' [PASS] %s %s\n' "${name}" "${detail}"
  else
    FAILED=$((FAILED + 1))
    printf ' [FAIL] %s %s\n' "${name}" "${detail}" >&2
  fi
}

echo "======================================================================"
echo "  NpOn.Net V3: END-TO-END GATEWAY TEST SUITE (${BASE_URL})"
echo "======================================================================"

root_res="$(curl -fsS --max-time 5 "${BASE_URL}/" || true)"
if [[ "${root_res}" == *"SSO"* ]]; then
  report_test "GET /" "true" "(${root_res})"
else
  report_test "GET /" "false" "(unexpected: ${root_res})"
fi

health_res="$(curl -fsS --max-time 5 "${BASE_URL}/healthz" || true)"
if [[ "${health_res}" == *"healthy"* ]]; then
  report_test "GET /healthz" "true"
else
  report_test "GET /healthz" "false" "(${health_res})"
fi

ping_res="$(curl -fsS --max-time 5 "${BASE_URL}/api/v3/GatewayHealth/ping" || true)"
if [[ "${ping_res}" == *"stateless-edge-gateway"* ]]; then
  report_test "GET /api/v3/GatewayHealth/ping" "true"
else
  report_test "GET /api/v3/GatewayHealth/ping" "false" "(${ping_res})"
fi

if [[ "${USE_ENVOY}" == "true" ]]; then
  v1_ping_res="$(curl -fsS --max-time 5 "${BASE_URL}/v1/GatewayHealth/ping" || true)"
  if [[ "${v1_ping_res}" == *"stateless-edge-gateway"* ]]; then
    report_test "GET /v1/GatewayHealth/ping" "true"
  else
    report_test "GET /v1/GatewayHealth/ping" "false" "(${v1_ping_res})"
  fi

  jwks_code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 "${BASE_URL}/.well-known/jwks.json" || true)"
  if [[ "${jwks_code}" == "200" ]]; then
    report_test "GET /.well-known/jwks.json (Envoy Edge mTLS -> AccountService)" "true"
  else
    report_test "GET /.well-known/jwks.json (Envoy Edge mTLS -> AccountService)" "false" "(HTTP ${jwks_code})"
  fi

  unknown_v1_code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 "${BASE_URL}/v1/nonexistent" || true)"
  if [[ "${unknown_v1_code}" == "404" ]]; then
    report_test "GET /v1/nonexistent (Envoy Edge catch-all -> 404)" "true"
  else
    report_test "GET /v1/nonexistent (Envoy Edge catch-all -> 404)" "false" "(HTTP ${unknown_v1_code})"
  fi
fi

unauth_code="$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{}' "${BASE_URL}/api/AccountInfo/GetAccountInfo" || true)"
if [[ "${unauth_code}" == "401" ]]; then
  report_test "POST /api/AccountInfo/GetAccountInfo (No token -> 401)" "true"
else
  report_test "POST /api/AccountInfo/GetAccountInfo (No token -> 401)" "false" "(HTTP ${unauth_code})"
fi

forged_code="$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Authorization: Bearer invalid.jwt.signature' -H 'Content-Type: application/json' -d '{}' "${BASE_URL}/api/AccountInfo/GetAccountInfo" || true)"
if [[ "${forged_code}" == "401" ]]; then
  report_test "POST /api/AccountInfo/GetAccountInfo (Forged token -> 401)" "true"
else
  report_test "POST /api/AccountInfo/GetAccountInfo (Forged token -> 401)" "false" "(HTTP ${forged_code})"
fi

if [[ -z "${USERNAME}" || -z "${PASSWORD}" ]]; then
  suffix="$(head -c 4 /dev/urandom | od -An -tx1 | tr -d ' \n')"
  USERNAME="e2e_${suffix}"
  PASSWORD="NpOnV3!${suffix}_Az9"
  phone_tail="$((10000000 + RANDOM % 89999999))"
  signup_body="{\"Email\":\"${USERNAME}@npon.local\",\"PhoneNumber\":\"09${phone_tail}\",\"UserName\":\"${USERNAME}\",\"Password\":\"${PASSWORD}\",\"FullName\":\"E2E Verification User\",\"AuthType\":2}"
  signup_res="$(curl -sS -X POST -H 'Content-Type: application/json' -d "${signup_body}" "${BASE_URL}/api/Account/Signup" || true)"
  if [[ "${signup_res}" == *'"status":true'* ]]; then
    report_test "POST /api/Account/Signup (Ephemeral user ${USERNAME})" "true"
  else
    report_test "POST /api/Account/Signup (Ephemeral user ${USERNAME})" "false" "(${signup_res})"
  fi
fi

login_body="{\"UserName\":\"${USERNAME}\",\"Password\":\"${PASSWORD}\",\"AuthType\":2}"
login_res="$(curl -sS -X POST -H 'Content-Type: application/json' -d "${login_body}" "${BASE_URL}/api/Account/Login" || true)"
if [[ "${login_res}" == *'"status":true'* ]]; then
  report_test "POST /api/Account/Login" "true"
else
  report_test "POST /api/Account/Login" "false" "(${login_res})"
fi

echo ""
echo "Summary: Passed=${PASSED} Failed=${FAILED}"
if [[ "${FAILED}" -gt 0 ]]; then
  exit 1
fi
