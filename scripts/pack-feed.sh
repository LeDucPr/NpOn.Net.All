#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WORKSPACE_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
cd "${WORKSPACE_ROOT}"

CONFIGURATION="Release"
VERSION=""
FEED_OVERRIDE=""
USE_TIMESTAMP=0
PUSH_URL=""
API_KEY="${NPON_NUGET_TOKEN:-}"
KEEP_VERSIONS=2
SKIP_V3_CONTRACTS=0
SKIP_PROTOS=0

usage() {
  cat <<'EOF'
Usage: ./scripts/pack-feed.sh [options]

Options:
  -c, --configuration <Release|Debug>  Build configuration (default: Release)
  -v, --version <semver>               Explicit NuGet package version
  -f, --feed <path>                    Override local feed path (default: .npon/packages or $NPON_LOCAL_FEED)
      --timestamp                      Use 3.0.0-local.<UTC_YYYYMMDDHHMMSS> instead of SHA-256 dev suffix
      --skip-v3-contracts              Skip packing the 10 NpOn.Net.V3 Shared Service Contract packages
      --skip-protos                    Skip exporting Proto3 schemas via NpOn.ProtoExporter
      --push-url <url>                 Optional remote NuGet v3 URL to push .nupkg files
      --api-key <key>                  Optional API key for --push-url (defaults to $NPON_NUGET_TOKEN)
      --keep-versions <n>              Keep newest N <semver>-dev.*/<semver>-local.* versions (default: 2)
  -h, --help                           Show this help
EOF
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    -c|--configuration)
      CONFIGURATION="${2:?Missing value for $1}"
      shift 2
      ;;
    -v|--version)
      VERSION="${2:?Missing value for $1}"
      shift 2
      ;;
    -f|--feed)
      FEED_OVERRIDE="${2:?Missing value for $1}"
      shift 2
      ;;
    --timestamp)
      USE_TIMESTAMP=1
      shift
      ;;
    --skip-v3-contracts)
      SKIP_V3_CONTRACTS=1
      shift
      ;;
    --skip-protos)
      SKIP_PROTOS=1
      shift
      ;;
    --push-url)
      PUSH_URL="${2:?Missing value for $1}"
      shift 2
      ;;
    --api-key)
      API_KEY="${2:?Missing value for $1}"
      shift 2
      ;;
    --keep-versions)
      KEEP_VERSIONS="${2:?Missing value for $1}"
      shift 2
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "ERROR: Unknown argument: $1" >&2
      usage >&2
      exit 1
      ;;
  esac
done

require_cmd() {
  if ! command -v "$1" >/dev/null 2>&1; then
    echo "ERROR: Required command '$1' was not found in PATH." >&2
    exit 1
  fi
}

require_cmd dotnet

if ! [[ "${KEEP_VERSIONS}" =~ ^[0-9]+$ ]] || [ "${KEEP_VERSIONS}" -lt 1 ]; then
  echo "ERROR: --keep-versions must be an integer >= 1 (got '${KEEP_VERSIONS}')." >&2
  exit 1
fi

normalize_slashes() {
  printf '%s' "$1" | tr '\\' '/'
}

resolve_abs_dir() {
  local raw
  raw="$(normalize_slashes "$1")"
  mkdir -p "${raw}"
  (cd "${raw}" && normalize_slashes "$(pwd)")
}

to_dotnet_path() {
  local raw="$1"
  local dotnet_bin
  dotnet_bin="$(command -v dotnet)"
  if [[ "${dotnet_bin}" == *.exe ]] && [[ "${raw}" == /* ]] && command -v wslpath >/dev/null 2>&1; then
    wslpath -m "${raw}"
  else
    printf '%s' "${raw}"
  fi
}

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

compute_content_hash8() {
  local tmp_manifest
  tmp_manifest="$(mktemp)"
  trap 'rm -f "${tmp_manifest}"' RETURN

  # Include build configuration so Debug and Release never collide in global NuGet cache.
  printf 'configuration:%s\n' "${CONFIGURATION}" >> "${tmp_manifest}"

  local repo
  for repo in NpOn.Core NpOn.Core.Infras NpOn.Platform; do
    if [ -d "${repo}" ]; then
      find "${repo}" \
        \( -name bin -o -name obj -o -name .git -o -name tests \) -prune -o \
        -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' -o -name '*.targets' -o -name '*.slnx' -o -name '*.sql' -o -name 'README.md' \) -print
    fi
  done | LC_ALL=C sort | while IFS= read -r file; do
    local fhash
    fhash="$(compute_sha256_file "${file}")"
    printf '%s:%s\n' "${file}" "${fhash}" >> "${tmp_manifest}"
  done

  local total_hash
  total_hash="$(compute_sha256_file "${tmp_manifest}")"
  printf '%s' "${total_hash:0:8}"
}

compute_v3_contract_hash8() {
  local tmp_manifest
  tmp_manifest="$(mktemp)"
  trap 'rm -f "${tmp_manifest}"' RETURN

  # Include build configuration so Debug and Release never collide in global NuGet cache.
  printf 'configuration:%s\n' "${CONFIGURATION}" >> "${tmp_manifest}"

  {
    if [ -f "NpOn.Net.V3/README.md" ]; then
      printf '%s\n' "NpOn.Net.V3/README.md"
    fi
    if [ -d "NpOn.Net.V3" ]; then
      find "NpOn.Net.V3" -maxdepth 1 -type f \( -name 'Directory.Build.*' -o -name 'Directory.Packages.props' \) -print
    fi
    local svc_dir
    for svc_dir in NpOn.Net.V3/src/Services/*; do
      [ -d "${svc_dir}" ] || continue
      if [ -d "${svc_dir}/Contract" ]; then
        find "${svc_dir}/Contract" \
          \( -name bin -o -name obj -o -name .git -o -name tests -o -name '*ServiceDomain' \) -prune -o \
          -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' -o -name '*.targets' -o -name '*.slnx' -o -name '*.sql' -o -name 'README.md' \) -print
      fi
      if [ -d "${svc_dir}/Definitions" ]; then
        find "${svc_dir}/Definitions" \
          \( -name bin -o -name obj -o -name .git -o -name tests \) -prune -o \
          -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' -o -name '*.targets' -o -name '*.slnx' -o -name '*.sql' -o -name 'README.md' \) -print
      fi
      if [ -d "${svc_dir}/Service" ]; then
        local iface_dir
        for iface_dir in "${svc_dir}/Service"/NpOn.I*Service; do
          [ -d "${iface_dir}" ] || continue
          find "${iface_dir}" \
            \( -name bin -o -name obj -o -name .git -o -name tests \) -prune -o \
            -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' -o -name '*.targets' -o -name '*.slnx' -o -name '*.sql' -o -name 'README.md' \) -print
        done
      fi
    done
  } | LC_ALL=C sort -u | while IFS= read -r file; do
    local fhash
    fhash="$(compute_sha256_file "${file}")"
    printf '%s:%s\n' "${file}" "${fhash}" >> "${tmp_manifest}"
  done

  local total_hash
  total_hash="$(compute_sha256_file "${tmp_manifest}")"
  printf '%s' "${total_hash:0:8}"
}

DEFAULT_FEED_DIR="$(resolve_abs_dir "${WORKSPACE_ROOT}/.npon/packages")"
if [ -n "${FEED_OVERRIDE}" ]; then
  FEED_DIR="$(resolve_abs_dir "${FEED_OVERRIDE}")"
elif [ -n "${NPON_LOCAL_FEED:-}" ]; then
  FEED_DIR="$(resolve_abs_dir "${NPON_LOCAL_FEED}")"
else
  FEED_DIR="${DEFAULT_FEED_DIR}"
fi

for sln in "NpOn.Core/NpOn.Core.slnx" "NpOn.Core.Infras/NpOn.Core.Infras.slnx" "NpOn.Platform/NpOn.Platform.slnx"; do
  if [ ! -f "${sln}" ]; then
    echo "ERROR: Missing expected solution file '${sln}'." >&2
    exit 1
  fi
done

V3_CONTRACT_VERSION=""
if [ -z "${VERSION}" ]; then
  if [ "${USE_TIMESTAMP}" -eq 1 ]; then
    TS_SUFFIX="$(date -u +%Y%m%d%H%M%S)"
    VERSION="3.0.0-local.${TS_SUFFIX}"
    V3_CONTRACT_VERSION="${VERSION}"
  else
    SHA8="$(compute_content_hash8)"
    VERSION="3.0.0-dev.${SHA8}"
    if [ "${SKIP_V3_CONTRACTS}" -eq 0 ] || [ "${SKIP_PROTOS}" -eq 0 ]; then
      V3_SHA8="$(compute_v3_contract_hash8)"
      V3_CONTRACT_VERSION="3.0.0-dev.${V3_SHA8}"
    fi
  fi
else
  V3_CONTRACT_VERSION="${VERSION}"
fi

FEED_CLI_PATH="$(to_dotnet_path "${FEED_DIR}")"

# Always emit a self-contained nuget.feed.config inside the feed directory so standalone
# per-repo restores (Directory.Build.targets RestoreConfigFile) resolve NpOn.* cleanly
# with <packageSourceMapping> active on Linux, macOS, and Windows.
cat > "${FEED_DIR}/nuget.feed.config" <<'EOF'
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
EOF

CONFIG_FILE="NuGet.Config"
if [ "${FEED_DIR}" != "${DEFAULT_FEED_DIR}" ]; then
  mkdir -p ".npon"
  CONFIG_FILE=".npon/nuget.local.config"
  cat > "${CONFIG_FILE}" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="npon-local" value="${FEED_CLI_PATH}" />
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
EOF
else
  rm -f ".npon/nuget.local.config"
fi

echo "==> Packing NpOn.* packages (Version=${VERSION}, Configuration=${CONFIGURATION}, Feed=${FEED_DIR})"

echo "[1/4] Restoring & packing NpOn.Core..."
dotnet restore "NpOn.Core/NpOn.Core.slnx" \
  --configfile "${CONFIG_FILE}" \
  -p:UseLocalProjectReferences=false

dotnet pack "NpOn.Core/NpOn.Core.slnx" \
  -c "${CONFIGURATION}" \
  --no-restore \
  -o "${FEED_CLI_PATH}" \
  -p:UseLocalProjectReferences=false \
  -p:Version="${VERSION}" \
  -p:PackageVersion="${VERSION}"

echo "[2/4] Restoring & packing NpOn.Core.Infras against local feed..."
dotnet restore "NpOn.Core.Infras/NpOn.Core.Infras.slnx" \
  --configfile "${CONFIG_FILE}" \
  --no-http-cache \
  -p:UseLocalProjectReferences=false \
  -p:NpOnCoreVersion="${VERSION}"

dotnet pack "NpOn.Core.Infras/NpOn.Core.Infras.slnx" \
  -c "${CONFIGURATION}" \
  --no-restore \
  -o "${FEED_CLI_PATH}" \
  -p:UseLocalProjectReferences=false \
  -p:Version="${VERSION}" \
  -p:PackageVersion="${VERSION}" \
  -p:NpOnCoreVersion="${VERSION}"

echo "[3/4] Restoring & packing NpOn.Platform against local feed..."
dotnet restore "NpOn.Platform/NpOn.Platform.slnx" \
  --configfile "${CONFIG_FILE}" \
  --no-http-cache \
  -p:UseLocalProjectReferences=false \
  -p:NpOnCoreVersion="${VERSION}"

dotnet pack "NpOn.Platform/NpOn.Platform.slnx" \
  -c "${CONFIGURATION}" \
  --no-restore \
  -o "${FEED_CLI_PATH}" \
  -p:UseLocalProjectReferences=false \
  -p:Version="${VERSION}" \
  -p:PackageVersion="${VERSION}" \
  -p:NpOnCoreVersion="${VERSION}"

printf '%s\n' "${VERSION}" > "${FEED_DIR}/.npon-feed-version"
echo "==> Packed upstream version ${VERSION} into ${FEED_DIR}"

if [ "${SKIP_V3_CONTRACTS}" -eq 0 ] || [ "${SKIP_PROTOS}" -eq 0 ]; then
  if [ ! -f "NpOn.Net.V3/NpOn.Net.V3.slnx" ]; then
    echo "ERROR: Missing expected solution file 'NpOn.Net.V3/NpOn.Net.V3.slnx'." >&2
    exit 1
  fi

  echo "[4/4] Restoring NpOn.Net.V3 against local feed (V3ContractVersion=${V3_CONTRACT_VERSION})..."
  dotnet restore "NpOn.Net.V3/NpOn.Net.V3.slnx" \
    --configfile "${CONFIG_FILE}" \
    --no-http-cache \
    -p:UseLocalProjectReferences=false \
    -p:NpOnCoreVersion="${VERSION}" \
    -p:NpOnCoreInfrasVersion="${VERSION}" \
    -p:NpOnPlatformVersion="${VERSION}"

  if [ "${SKIP_V3_CONTRACTS}" -eq 0 ]; then
    echo "[4/4] Packing NpOn.Net.V3 Shared Service Contracts (${V3_CONTRACT_VERSION})..."
    dotnet pack "NpOn.Net.V3/NpOn.Net.V3.slnx" \
      -c "${CONFIGURATION}" \
      --no-restore \
      -o "${FEED_CLI_PATH}" \
      -p:UseLocalProjectReferences=false \
      -p:Version="${V3_CONTRACT_VERSION}" \
      -p:PackageVersion="${V3_CONTRACT_VERSION}" \
      -p:NpOnCoreVersion="${VERSION}" \
      -p:NpOnCoreInfrasVersion="${VERSION}" \
      -p:NpOnPlatformVersion="${VERSION}"

    printf '%s\n' "${V3_CONTRACT_VERSION}" > "${FEED_DIR}/.npon-v3-contracts-version"
    echo "==> Packed V3 Shared Contracts version ${V3_CONTRACT_VERSION} into ${FEED_DIR}"
  else
    echo "[4/4] Skipping V3 Shared Contract packing (--skip-v3-contracts)."
  fi

  if [ "${SKIP_PROTOS}" -eq 0 ]; then
    PROTO_EXPORTER_PROJ="NpOn.Net.V3/tools/NpOn.ProtoExporter/NpOn.ProtoExporter.csproj"
    if [ ! -f "${PROTO_EXPORTER_PROJ}" ]; then
      echo "ERROR: Proto exporter project not found: '${PROTO_EXPORTER_PROJ}'." >&2
      exit 1
    fi
    PROTO_OUT_DIR="$(resolve_abs_dir "${WORKSPACE_ROOT}/.npon/protos")"
    PROTO_CLI_PATH="$(to_dotnet_path "${PROTO_OUT_DIR}")"
    echo "[4/4] Exporting Proto3 schemas to ${PROTO_OUT_DIR}..."
    dotnet run --project "${PROTO_EXPORTER_PROJ}" \
      -c "${CONFIGURATION}" \
      --no-restore \
      -p:UseLocalProjectReferences=false \
      -p:NpOnCoreVersion="${VERSION}" \
      -p:NpOnCoreInfrasVersion="${VERSION}" \
      -p:NpOnPlatformVersion="${VERSION}" \
      -- --out "${PROTO_CLI_PATH}" --version "${V3_CONTRACT_VERSION}" --check
  else
    echo "[4/4] Skipping Proto3 schema export (--skip-protos)."
  fi
else
  echo "[4/4] Skipping NpOn.Net.V3 contracts & Proto3 export (--skip-v3-contracts --skip-protos)."
fi

prune_old_feed_versions() {
  local keep="$1"
  local feed_dir="$2"
  shift 2
  local pinned_vers=("$@")
  local tmp_list
  tmp_list="$(mktemp)"

  shopt -s nullglob
  local pkg_files=("${feed_dir}"/*.nupkg "${feed_dir}"/*.snupkg)
  shopt -u nullglob
  if [ "${#pkg_files[@]}" -eq 0 ]; then
    rm -f "${tmp_list}"
    return 0
  fi

  local f base ver mtime
  for f in "${pkg_files[@]}"; do
    base="$(basename "${f}")"
    if [[ "${base}" =~ ^.+\.([0-9]+\.[0-9]+\.[0-9]+-(dev|local)\.[0-9A-Za-z.-]+)\.(nupkg|snupkg)$ ]]; then
      ver="${BASH_REMATCH[1]}"
      mtime="$(stat -c '%Y' "${f}" 2>/dev/null || stat -f '%m' "${f}" 2>/dev/null || echo 0)"
      printf '%s\t%s\t%s\n' "${mtime}" "${ver}" "${f}" >> "${tmp_list}"
    fi
  done

  if [ ! -s "${tmp_list}" ]; then
    rm -f "${tmp_list}"
    return 0
  fi

  local keep_vers=()
  local pv
  for pv in "${pinned_vers[@]+"${pinned_vers[@]}"}"; do
    [ -z "${pv}" ] && continue
    if grep -qF $'\t'"${pv}"$'\t' "${tmp_list}"; then
      local dup=0
      local kv
      for kv in "${keep_vers[@]+"${keep_vers[@]}"}"; do
        if [ "${kv}" = "${pv}" ]; then
          dup=1
          break
        fi
      done
      if [ "${dup}" -eq 0 ]; then
        keep_vers+=("${pv}")
      fi
    fi
  done

  while IFS= read -r ver; do
    [ -z "${ver}" ] && continue
    local already=0
    local kv
    for kv in "${keep_vers[@]+"${keep_vers[@]}"}"; do
      if [ "${kv}" = "${ver}" ]; then
        already=1
        break
      fi
    done
    if [ "${already}" -eq 0 ] && [ "${#keep_vers[@]}" -lt "${keep}" ]; then
      keep_vers+=("${ver}")
    fi
  done < <(LC_ALL=C sort -t $'\t' -k1,1nr "${tmp_list}" | awk -F '\t' '!seen[$2]++ {print $2}')

  local pruned_files=0
  while IFS=$'\t' read -r _mtime ver filepath; do
    local should_keep=0
    local kv
    for kv in "${keep_vers[@]+"${keep_vers[@]}"}"; do
      if [ "${kv}" = "${ver}" ]; then
        should_keep=1
        break
      fi
    done
    if [ "${should_keep}" -eq 0 ]; then
      rm -f "${filepath}"
      pruned_files=$((pruned_files + 1))
    fi
  done < "${tmp_list}"

  rm -f "${tmp_list}"
  if [ "${pruned_files}" -gt 0 ]; then
    echo "==> Retention pruning: removed ${pruned_files} old package file(s), kept ${#keep_vers[@]} version(s)."
  fi
}

if [ "${SKIP_V3_CONTRACTS}" -eq 0 ]; then
  prune_old_feed_versions "${KEEP_VERSIONS}" "${FEED_DIR}" "${VERSION}" "${V3_CONTRACT_VERSION}"
else
  prune_old_feed_versions "${KEEP_VERSIONS}" "${FEED_DIR}" "${VERSION}"
fi

if [ -n "${PUSH_URL}" ]; then
  if [ -z "${API_KEY}" ]; then
    echo "ERROR: --push-url requires --api-key or NPON_NUGET_TOKEN." >&2
    exit 1
  fi
  shopt -s nullglob
  pkgs=("${FEED_DIR}"/*."${VERSION}".nupkg)
  if [ "${SKIP_V3_CONTRACTS}" -eq 0 ] && [ "${V3_CONTRACT_VERSION}" != "${VERSION}" ]; then
    pkgs+=("${FEED_DIR}"/*."${V3_CONTRACT_VERSION}".nupkg)
  fi
  shopt -u nullglob
  if [ "${#pkgs[@]}" -eq 0 ]; then
    echo "ERROR: No .nupkg files matching version ${VERSION} (or ${V3_CONTRACT_VERSION}) found in ${FEED_DIR}." >&2
    exit 1
  fi
  for pkg in "${pkgs[@]}"; do
    echo "Pushing ${pkg} -> ${PUSH_URL}"
    dotnet nuget push "$(to_dotnet_path "${pkg}")" \
      --source "${PUSH_URL}" \
      --api-key "${API_KEY}" \
      --skip-duplicate
  done
fi
