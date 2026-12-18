#!/usr/bin/env bash
set -euo pipefail

MODE="docker"
OVERLAY="local-dev"
WITH_INFRA=false
NO_BUILD=false
WITH_ENVOY=false

while [[ $# -gt 0 ]]; do
  case "$1" in
    docker|k3s|down|status)
      MODE="$1"
      shift
      ;;
    --overlay)
      OVERLAY="$2"
      shift 2
      ;;
    --with-infra)
      WITH_INFRA=true
      shift
      ;;
    --no-build)
      NO_BUILD=true
      shift
      ;;
    --envoy)
      WITH_ENVOY=true
      shift
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 1
      ;;
  esac
done

case "${OVERLAY}" in
  local-dev|optional-providers|envoy-mesh|prod|prod-envoy-mesh|kafka-redpanda) ;;
  *)
    echo "Unsupported overlay '${OVERLAY}'. Expected: local-dev|optional-providers|envoy-mesh|prod|prod-envoy-mesh|kafka-redpanda" >&2
    exit 1
    ;;
esac

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
V3_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"
ALL_ROOT="$(cd -- "${V3_ROOT}/.." && pwd)"
DOCKER_DIR="${V3_ROOT}/deploy/docker"
K8S_OVERLAY_DIR="${V3_ROOT}/deploy/kubernetes/overlays/${OVERLAY}"
LOCAL_FEED_DIR="${ALL_ROOT}/.npon/packages"
RESOLVED_LOCAL_FEED=""
IS_MONOREPO=false
if [[ -d "${ALL_ROOT}/NpOn.Core" && -d "${ALL_ROOT}/NpOn.Core.Infras" && -d "${ALL_ROOT}/NpOn.Platform" && -f "${ALL_ROOT}/scripts/pack-feed.sh" ]]; then
  IS_MONOREPO=true
fi

compute_sha256_file() {
  local f="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$f" | awk '{print $1}' | tr '[:upper:]' '[:lower:]'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$f" | awk '{print $1}' | tr '[:upper:]' '[:lower:]'
  else
    openssl dgst -sha256 "$f" | awk '{print $NF}' | tr '[:upper:]' '[:lower:]'
  fi
}

compute_upstream_content_hash8() {
  local build_cfg="${1:-Release}"
  local tmp_manifest
  tmp_manifest="$(mktemp)"
  trap 'rm -f "${tmp_manifest}"' RETURN

  # Must match scripts/pack-feed.sh manifest format (configuration + non-test source files + README.md).
  printf 'configuration:%s\n' "${build_cfg}" >> "${tmp_manifest}"

  (
    cd "${ALL_ROOT}"
    local repo
    for repo in NpOn.Core NpOn.Core.Infras NpOn.Platform; do
      if [[ -d "${repo}" ]]; then
        find "${repo}" \
          \( -name bin -o -name obj -o -name .git -o -name tests \) -prune -o \
          -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' -o -name '*.targets' -o -name '*.slnx' -o -name '*.sql' -o -name 'README.md' \) -print
      fi
    done | LC_ALL=C sort | while IFS= read -r file; do
      local fhash
      fhash="$(compute_sha256_file "${file}")"
      printf '%s:%s\n' "${file}" "${fhash}" >> "${tmp_manifest}"
    done
  )

  local total_hash
  total_hash="$(compute_sha256_file "${tmp_manifest}")"
  printf '%s' "${total_hash:0:8}"
}

resolve_nuget_feed() {
  if [[ "${IS_MONOREPO}" == "true" ]]; then
    local expected_sha8 expected_ver marker_path current_ver=""
    expected_sha8="$(compute_upstream_content_hash8 Release)"
    expected_ver="3.0.0-dev.${expected_sha8}"
    marker_path="${LOCAL_FEED_DIR}/.npon-feed-version"
    if [[ -f "${marker_path}" ]]; then
      current_ver="$(tr -d '[:space:]' < "${marker_path}")"
    fi

    if [[ "${current_ver}" == "${expected_ver}" ]]; then
      echo "[dev-up] Monorepo local NuGet feed up-to-date (${current_ver})."
    else
      echo "[dev-up] Packing monorepo local NuGet feed (${expected_ver}, previous='${current_ver}')..."
      bash "${ALL_ROOT}/scripts/pack-feed.sh" --configuration Release --feed "${LOCAL_FEED_DIR}" --version "${expected_ver}"
    fi
    RESOLVED_LOCAL_FEED="${LOCAL_FEED_DIR}"
    export NPON_LOCAL_FEED="${RESOLVED_LOCAL_FEED}"
    return
  fi

  if [[ -n "${NPON_LOCAL_FEED:-}" ]] && [[ -d "${NPON_LOCAL_FEED}" ]] && ls "${NPON_LOCAL_FEED}"/*.nupkg >/dev/null 2>&1; then
    RESOLVED_LOCAL_FEED="${NPON_LOCAL_FEED}"
    echo "[dev-up] Standalone mode: using local NuGet feed at ${RESOLVED_LOCAL_FEED}."
    return
  fi

  RESOLVED_LOCAL_FEED=""
  if [[ -n "${NPON_NUGET_TOKEN:-}" ]]; then
    echo "[dev-up] Standalone mode: using authenticated npon-github NuGet feed via BuildKit secret."
  else
    echo "[dev-up] Standalone mode: no sibling repos or NPON_LOCAL_FEED found; building against npon-github (set NPON_NUGET_TOKEN or NPON_LOCAL_FEED if private packages are required)."
  fi
}

resolve_host_ip() {
  if command -v ip >/dev/null 2>&1; then
    local route_ip
    route_ip="$(ip route get 1.1.1.1 2>/dev/null | awk '{for(i=1;i<=NF;i++) if($i=="src"){print $(i+1); exit}}' || true)"
    if [[ -n "${route_ip}" ]]; then
      printf '%s' "${route_ip}"
      return
    fi
  fi
  if command -v hostname >/dev/null 2>&1; then
    local first_ip
    first_ip="$(hostname -I 2>/dev/null | awk '{print $1}' || true)"
    if [[ -n "${first_ip}" ]]; then
      printf '%s' "${first_ip}"
      return
    fi
  fi
  printf '127.0.0.1'
}

rand_hex() {
  if command -v openssl >/dev/null 2>&1; then
    openssl rand -hex 24
  else
    head -c 24 /dev/urandom | od -An -tx1 | tr -d ' \n'
  fi
}

ensure_env_file() {
  local template_path="$1"
  local target_path="$2"
  local host_ip="$3"

  if [[ -f "${target_path}" ]]; then
    return
  fi
  if [[ ! -f "${template_path}" ]]; then
    echo "Missing template file: ${template_path}" >&2
    exit 1
  fi

  : > "${target_path}"
  while IFS= read -r line || [[ -n "${line}" ]]; do
    line="${line%$'\r'}"
    if [[ "${line}" == HOST_IP=* ]]; then
      printf 'HOST_IP=%s\n' "${host_ip}" >> "${target_path}"
    elif [[ "${line}" =~ ^([A-Z0-9_]+)=CHANGE_ME_ ]]; then
      printf '%s=%s\n' "${BASH_REMATCH[1]}" "$(rand_hex)" >> "${target_path}"
    else
      printf '%s\n' "${line}" >> "${target_path}"
    fi
  done < "${template_path}"
  echo "[dev-up] Generated dev secrets file: ${target_path}"
}

sync_k8s_secret_literals() {
  local namespace="$1"
  local secret_name="$2"
  shift 2
  kubectl -n "${namespace}" create secret generic "${secret_name}" "$@" \
    --dry-run=client -o yaml | kubectl apply -f - >/dev/null
}

HOST_IP="$(resolve_host_ip)"
export HOST_IP
echo "[dev-up] Mode=${MODE} Overlay=${OVERLAY} HostIP=${HOST_IP}"

DOCKER_ENV="${DOCKER_DIR}/.env"
ensure_env_file "${DOCKER_DIR}/.env.example" "${DOCKER_ENV}" "${HOST_IP}"

LOCAL_DEV_ENV="${V3_ROOT}/deploy/kubernetes/overlays/local-dev/.env.local-dev"
ensure_env_file "${V3_ROOT}/deploy/kubernetes/overlays/local-dev/secrets/npon-apps/.env.example" "${LOCAL_DEV_ENV}" "${HOST_IP}"

GRAFANA_DEV_ENV="${V3_ROOT}/deploy/kubernetes/overlays/local-dev/.env.grafana.local-dev"
ensure_env_file "${V3_ROOT}/deploy/kubernetes/overlays/local-dev/secrets/grafana/.env.example" "${GRAFANA_DEV_ENV}" "${HOST_IP}"

cd "${V3_ROOT}"

case "${MODE}" in
  down)
    if command -v docker >/dev/null 2>&1; then
      down_compose_files=("-f" "${DOCKER_DIR}/compose.yaml")
      if [[ "${WITH_ENVOY}" == "true" ]]; then
        down_compose_files+=("-f" "${DOCKER_DIR}/compose.envoy.yaml")
      fi
      docker compose --env-file "${DOCKER_ENV}" "${down_compose_files[@]}" down || true
    fi
    if command -v kubectl >/dev/null 2>&1; then
      kubectl delete -k "${K8S_OVERLAY_DIR}" --ignore-not-found=true || true
    fi
    ;;
  status)
    if command -v docker >/dev/null 2>&1; then
      status_compose_files=("-f" "${DOCKER_DIR}/compose.yaml")
      if [[ "${WITH_ENVOY}" == "true" ]]; then
        status_compose_files+=("-f" "${DOCKER_DIR}/compose.envoy.yaml")
      fi
      docker compose --env-file "${DOCKER_ENV}" "${status_compose_files[@]}" ps || true
    fi
    if command -v kubectl >/dev/null 2>&1; then
      kubectl get pods,svc -n npon-apps || true
    fi
    ;;
  docker)
    if [[ "${WITH_INFRA}" == "true" ]]; then
      for infra in postgres clickhouse dragonfly rabbitmq; do
        infra_compose="${DOCKER_DIR}/infra/${infra}/compose.yaml"
        if [[ -f "${infra_compose}" ]]; then
          docker compose --env-file "${DOCKER_ENV}" -f "${infra_compose}" up -d
        fi
      done
    fi
    envoy_compose_args=()
    if [[ "${WITH_ENVOY}" == "true" ]]; then
      ENVOY_DIR="${DOCKER_DIR}/envoy"
      ENVOY_CERTS_DIR="${ENVOY_DIR}/certs"
      if [[ ! -f "${ENVOY_CERTS_DIR}/envoy-edge.crt" || ! -f "${ENVOY_CERTS_DIR}/sso.crt" || ! -f "${ENVOY_CERTS_DIR}/accountservice.crt" || ! -f "${ENVOY_CERTS_DIR}/trackerservice.crt" ]]; then
        bash "${ENVOY_DIR}/gen-certs.sh" --target docker
      fi
      envoy_compose_args=("-f" "${DOCKER_DIR}/compose.envoy.yaml")
    fi
    if [[ "${NO_BUILD}" == "true" ]]; then
      docker compose --env-file "${DOCKER_ENV}" -f "${DOCKER_DIR}/compose.yaml" "${envoy_compose_args[@]}" up -d
    else
      resolve_nuget_feed
      bash "${SCRIPT_DIR}/build-query-catalogs.sh"
      compose_files=("-f" "${DOCKER_DIR}/compose.yaml")
      if [[ -n "${RESOLVED_LOCAL_FEED}" ]]; then
        compose_files+=("-f" "${DOCKER_DIR}/compose.local-feed.yaml")
      elif [[ -n "${NPON_NUGET_TOKEN:-}" && -f "${DOCKER_DIR}/compose.github-feed.yaml" ]]; then
        compose_files+=("-f" "${DOCKER_DIR}/compose.github-feed.yaml")
      fi
      if [[ ${#envoy_compose_args[@]} -gt 0 ]]; then
        compose_files+=("${envoy_compose_args[@]}")
      fi
      DOCKER_BUILDKIT=1 docker compose --env-file "${DOCKER_ENV}" "${compose_files[@]}" up -d --build
    fi
    echo "[dev-up] Docker Compose stack started."
    ;;
  k3s)
    if [[ "${NO_BUILD}" != "true" ]]; then
      resolve_nuget_feed
      bash "${SCRIPT_DIR}/build-query-catalogs.sh"

      docker_build_args=()
      if [[ -n "${RESOLVED_LOCAL_FEED}" ]]; then
        docker_build_args+=("--build-context" "npon-feed=${RESOLVED_LOCAL_FEED}")
      elif [[ -n "${NPON_NUGET_TOKEN:-}" ]]; then
        docker_build_args+=("--secret" "id=npon_nuget_token,env=NPON_NUGET_TOKEN")
        if [[ -n "${NPON_NUGET_USER:-}" ]]; then
          docker_build_args+=("--build-arg" "NPON_NUGET_USER=${NPON_NUGET_USER}")
        fi
        if [[ -n "${NUGET_SOURCE_URL:-}" ]]; then
          docker_build_args+=("--build-arg" "NUGET_SOURCE_URL=${NUGET_SOURCE_URL}")
        fi
      fi

      DOCKER_BUILDKIT=1 docker build "${docker_build_args[@]}" -f "src/Services/Account/Service/NpOn.AccountService/Dockerfile" -t npon-v3-account:latest .
      DOCKER_BUILDKIT=1 docker build "${docker_build_args[@]}" -f "src/Services/Tracker/Service/NpOn.TrackerService/Dockerfile" -t npon-v3-tracker:latest .
      DOCKER_BUILDKIT=1 docker build "${docker_build_args[@]}" -f "src/Gateways/NpOn.SSO/Dockerfile" -t npon-v3-sso:latest .

      if command -v k3s >/dev/null 2>&1; then
        for img in npon-v3-account:latest npon-v3-tracker:latest npon-v3-sso:latest; do
          echo "[dev-up] Importing ${img} into k3s containerd..."
          if [[ "$(id -u)" -eq 0 ]]; then
            docker save "${img}" | k3s ctr images import -
          else
            docker save "${img}" | sudo k3s ctr images import -
          fi
        done
      fi
    fi

    kubectl apply -f "${V3_ROOT}/deploy/kubernetes/base/00-namespaces/namespaces.yaml"

    declare -A SECRETS_MAP=()
    while IFS='=' read -r k v; do
      [[ -z "${k}" || "${k}" == \#* ]] && continue
      SECRETS_MAP["${k}"]="${v}"
    done < "${LOCAL_DEV_ENV}"

    declare -A GRAFANA_MAP=()
    while IFS='=' read -r k v; do
      [[ -z "${k}" || "${k}" == \#* ]] && continue
      GRAFANA_MAP["${k}"]="${v}"
    done < "${GRAFANA_DEV_ENV}"

    kubectl -n npon-apps create secret generic npon-interservice-secret \
      --from-env-file="${LOCAL_DEV_ENV}" \
      --dry-run=client -o yaml | kubectl apply -f -

    sync_k8s_secret_literals "npon-data" "postgres-secret" \
      "--from-literal=POSTGRES_USER=${SECRETS_MAP[POSTGRES_USER]}" \
      "--from-literal=POSTGRES_PASSWORD=${SECRETS_MAP[POSTGRES_PASSWORD]}"
    sync_k8s_secret_literals "npon-data" "clickhouse-secret" \
      "--from-literal=CLICKHOUSE_USER=${SECRETS_MAP[CLICKHOUSE_USER]}" \
      "--from-literal=CLICKHOUSE_PASSWORD=${SECRETS_MAP[CLICKHOUSE_PASSWORD]}"
    sync_k8s_secret_literals "npon-messaging" "dragonfly-secret" \
      "--from-literal=REDIS_PASSWORD=${SECRETS_MAP[REDIS_PASSWORD]}"
    sync_k8s_secret_literals "npon-messaging" "rabbitmq-secret" \
      "--from-literal=RABBITMQ_DEFAULT_USER=${SECRETS_MAP[RABBITMQ_USER]}" \
      "--from-literal=RABBITMQ_DEFAULT_PASS=${SECRETS_MAP[RABBITMQ_PASSWORD]}"
    sync_k8s_secret_literals "npon-messaging" "redpanda-secret" \
      "--from-literal=REDPANDA_ADMIN_USER=${SECRETS_MAP[KAFKA_SASL_USERNAME]}" \
      "--from-literal=REDPANDA_ADMIN_PASSWORD=${SECRETS_MAP[KAFKA_SASL_PASSWORD]}"
    sync_k8s_secret_literals "npon-observability" "grafana-secret" \
      "--from-literal=GF_SECURITY_ADMIN_USER=${GRAFANA_MAP[GF_SECURITY_ADMIN_USER]}" \
      "--from-literal=GF_SECURITY_ADMIN_PASSWORD=${GRAFANA_MAP[GF_SECURITY_ADMIN_PASSWORD]}" \
      "--from-literal=CLICKHOUSE_USER=${SECRETS_MAP[CLICKHOUSE_USER]}" \
      "--from-literal=CLICKHOUSE_PASSWORD=${SECRETS_MAP[CLICKHOUSE_PASSWORD]}"

    if [[ "${OVERLAY}" == "envoy-mesh" || "${OVERLAY}" == "prod-envoy-mesh" ]]; then
      ENVOY_DIR="${V3_ROOT}/deploy/docker/envoy"
      ENVOY_CERTS_DIR="${ENVOY_DIR}/certs"
      if [[ ! -f "${ENVOY_CERTS_DIR}/k8s-account-service.crt" || ! -f "${ENVOY_CERTS_DIR}/k8s-envoy-edge-gateway.crt" ]]; then
        bash "${ENVOY_DIR}/gen-certs.sh" --target k8s
      fi
      sync_k8s_secret_literals "npon-apps" "npon-mesh-certs-edge" \
        "--from-file=ca.crt=${ENVOY_CERTS_DIR}/ca.crt" \
        "--from-file=svid.crt=${ENVOY_CERTS_DIR}/k8s-envoy-edge-gateway.crt" \
        "--from-file=svid.key=${ENVOY_CERTS_DIR}/k8s-envoy-edge-gateway.key"
      sync_k8s_secret_literals "npon-apps" "npon-mesh-certs-sso" \
        "--from-file=ca.crt=${ENVOY_CERTS_DIR}/ca.crt" \
        "--from-file=svid.crt=${ENVOY_CERTS_DIR}/k8s-sso-controller.crt" \
        "--from-file=svid.key=${ENVOY_CERTS_DIR}/k8s-sso-controller.key"
      sync_k8s_secret_literals "npon-apps" "npon-mesh-certs-account" \
        "--from-file=ca.crt=${ENVOY_CERTS_DIR}/ca.crt" \
        "--from-file=svid.crt=${ENVOY_CERTS_DIR}/k8s-account-service.crt" \
        "--from-file=svid.key=${ENVOY_CERTS_DIR}/k8s-account-service.key"
      sync_k8s_secret_literals "npon-apps" "npon-mesh-certs-tracker" \
        "--from-file=ca.crt=${ENVOY_CERTS_DIR}/ca.crt" \
        "--from-file=svid.crt=${ENVOY_CERTS_DIR}/k8s-tracker-service.crt" \
        "--from-file=svid.key=${ENVOY_CERTS_DIR}/k8s-tracker-service.key"
    fi

    kubectl apply -k "${K8S_OVERLAY_DIR}"

    echo "[dev-up] k3s secrets synced (all 7) and Kustomize overlay '${OVERLAY}' applied."
    ;;
esac
