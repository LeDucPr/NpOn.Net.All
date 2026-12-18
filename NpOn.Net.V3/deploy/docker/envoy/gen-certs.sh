#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]:-$0}")" && pwd)"
CERTS_DIR="${SCRIPT_DIR}/certs"
TRUST_DOMAIN="${TRUST_DOMAIN:-cluster.local}"
NAMESPACE="${NAMESPACE:-default}"
K8S_NAMESPACE="${K8S_NAMESPACE:-npon-apps}"
TARGET="${TARGET:-all}"
DAYS="${DAYS:-365}"

while [ "$#" -gt 0 ]; do
  case "$1" in
    --target)
      TARGET="${2:?Missing value for --target}"
      shift 2
      ;;
    --k8s-namespace)
      K8S_NAMESPACE="${2:?Missing value for --k8s-namespace}"
      shift 2
      ;;
    --namespace)
      NAMESPACE="${2:?Missing value for --namespace}"
      shift 2
      ;;
    --trust-domain)
      TRUST_DOMAIN="${2:?Missing value for --trust-domain}"
      shift 2
      ;;
    --days)
      DAYS="${2:?Missing value for --days}"
      shift 2
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 1
      ;;
  esac
done

mkdir -p "${CERTS_DIR}"

if [ ! -f "${CERTS_DIR}/ca.key" ] || [ ! -f "${CERTS_DIR}/ca.crt" ]; then
  echo "[ENVOY CERTS] Generating shared Root CA in ${CERTS_DIR}..."
  openssl req -x509 -newkey rsa:4096 -nodes -sha256 -days 3650 \
    -keyout "${CERTS_DIR}/ca.key" \
    -out "${CERTS_DIR}/ca.crt" \
    -subj "/CN=NpOn-ServiceMesh-CA" \
    -addext "basicConstraints=critical,CA:TRUE" \
    -addext "keyUsage=critical,keyCertSign,cRLSign"
fi

issue_svid() {
  local prefix="$1"
  local sa="$2"
  local ns="$3"
  local extra_dns_csv="$4"
  local spiffe="spiffe://${TRUST_DOMAIN}/ns/${ns}/sa/${sa}"
  local ext_file="${CERTS_DIR}/${prefix}.ext"
  local csr_file="${CERTS_DIR}/${prefix}.csr"
  local san="URI:${spiffe},DNS:${sa}"

  if [ -n "${extra_dns_csv}" ]; then
    local IFS=','
    for dns_name in ${extra_dns_csv}; do
      if [ -n "${dns_name}" ]; then
        san="${san},DNS:${dns_name}"
      fi
    done
  fi
  san="${san},DNS:localhost,IP:127.0.0.1"

  cat > "${ext_file}" <<EOF
basicConstraints=CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth,clientAuth
subjectAltName=${san}
EOF

  openssl req -new -newkey rsa:2048 -nodes \
    -keyout "${CERTS_DIR}/${prefix}.key" \
    -out "${csr_file}" \
    -subj "/CN=${sa}"

  openssl x509 -req -in "${csr_file}" \
    -CA "${CERTS_DIR}/ca.crt" -CAkey "${CERTS_DIR}/ca.key" -CAcreateserial \
    -out "${CERTS_DIR}/${prefix}.crt" -days "${DAYS}" -sha256 -extfile "${ext_file}"

  rm -f "${ext_file}" "${csr_file}"
  echo "  -> Issued ${prefix} (${spiffe})"
}

if [ "${TARGET}" = "all" ] || [ "${TARGET}" = "docker" ]; then
  issue_svid "envoy-edge" "envoy-edge" "${NAMESPACE}" "npon-v3-envoy-edge"
  issue_svid "sso" "sso" "${NAMESPACE}" "envoy-sso"
  issue_svid "accountservice" "accountservice" "${NAMESPACE}" "envoy-account"
  issue_svid "trackerservice" "trackerservice" "${NAMESPACE}" "envoy-tracker"
fi

if [ "${TARGET}" = "all" ] || [ "${TARGET}" = "k8s" ]; then
  issue_svid "k8s-envoy-edge-gateway" "envoy-edge-gateway" "${K8S_NAMESPACE}" "envoy-edge-gateway.${K8S_NAMESPACE}.svc.cluster.local,envoy-edge"
  issue_svid "k8s-sso-controller" "sso-controller" "${K8S_NAMESPACE}" "sso-controller.${K8S_NAMESPACE}.svc.cluster.local,sso-controller-headless,sso-controller-headless.${K8S_NAMESPACE}.svc.cluster.local"
  issue_svid "k8s-account-service" "account-service" "${K8S_NAMESPACE}" "account-service.${K8S_NAMESPACE}.svc.cluster.local,account-service-headless,account-service-headless.${K8S_NAMESPACE}.svc.cluster.local"
  issue_svid "k8s-tracker-service" "tracker-service" "${K8S_NAMESPACE}" "tracker-service.${K8S_NAMESPACE}.svc.cluster.local,tracker-service-headless,tracker-service-headless.${K8S_NAMESPACE}.svc.cluster.local"
fi

rm -f "${CERTS_DIR}/ca.srl"
# Keep CA private key owner-only; leaf SVID keys must be readable by non-root container UIDs (e.g. Envoy su-exec).
chmod 644 "${CERTS_DIR}"/*.crt "${CERTS_DIR}"/*.key || true
chmod 600 "${CERTS_DIR}/ca.key" || true
echo "[ENVOY CERTS] Complete."
