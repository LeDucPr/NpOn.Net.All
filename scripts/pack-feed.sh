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

usage() {
  cat <<'EOF'
Usage: ./scripts/pack-feed.sh [options]

Options:
  -c, --configuration <Release|Debug>  Build configuration (default: Release)
  -v, --version <semver>               Explicit NuGet package version
  -f, --feed <path>                    Override local feed path (default: .npon/packages or $NPON_LOCAL_FEED)
      --timestamp                      Use 3.0.0-local.<UTC_YYYYMMDDHHMMSS> instead of SHA-256 dev suffix
      --push-url <url>                 Optional remote NuGet v3 URL to push .nupkg files
      --api-key <key>                  Optional API key for --push-url (defaults to $NPON_NUGET_TOKEN)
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
    --push-url)
      PUSH_URL="${2:?Missing value for $1}"
      shift 2
      ;;
    --api-key)
      API_KEY="${2:?Missing value for $1}"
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

normalize_slashes() {
  printf '%s' "$1" | tr '\\' '/'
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

  local repo
  for repo in NpOn.Core NpOn.Core.Infras NpOn.Platform; do
    if [ -d "${repo}" ]; then
      find "${repo}" \
        \( -name bin -o -name obj -o -name .git \) -prune -o \
        -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' -o -name '*.targets' -o -name '*.slnx' -o -name '*.sql' \) -print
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

if [ -n "${FEED_OVERRIDE}" ]; then
  FEED_DIR="$(normalize_slashes "${FEED_OVERRIDE}")"
elif [ -n "${NPON_LOCAL_FEED:-}" ]; then
  FEED_DIR="$(normalize_slashes "${NPON_LOCAL_FEED}")"
else
  FEED_DIR=".npon/packages"
fi

for sln in "NpOn.Core/NpOn.Core.slnx" "NpOn.Core.Infras/NpOn.Core.Infras.slnx" "NpOn.Platform/NpOn.Platform.slnx"; do
  if [ ! -f "${sln}" ]; then
    echo "ERROR: Missing expected solution file '${sln}'." >&2
    exit 1
  fi
done

if [ -z "${VERSION}" ]; then
  if [ "${USE_TIMESTAMP}" -eq 1 ]; then
    VERSION="3.0.0-local.$(date -u +%Y%m%d%H%M%S)"
  else
    SHA8="$(compute_content_hash8)"
    VERSION="3.0.0-dev.${SHA8}"
  fi
fi

mkdir -p "${FEED_DIR}"
FEED_CLI_PATH="$(to_dotnet_path "${FEED_DIR}")"

CONFIG_FILE="NuGet.Config"
if [ "${FEED_DIR}" != ".npon/packages" ]; then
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
fi

echo "==> Packing NpOn.* packages (Version=${VERSION}, Configuration=${CONFIGURATION}, Feed=${FEED_DIR})"

echo "[1/3] Restoring & packing NpOn.Core..."
dotnet restore "NpOn.Core/NpOn.Core.slnx" \
  --configfile "${CONFIG_FILE}" \
  -p:UseLocalProjectReferences=false

dotnet pack "NpOn.Core/NpOn.Core.slnx" \
  -c "${CONFIGURATION}" \
  --no-restore \
  -o "${FEED_CLI_PATH}" \
  -p:UseLocalProjectReferences=false \
  -p:Version="${VERSION}" \
  -p:PackageVersion="${VERSION}" \
  -p:NpOnPackageVersion="${VERSION}" \
  -p:NpOnCoreVersion="${VERSION}"

echo "[2/3] Restoring & packing NpOn.Core.Infras against local feed..."
dotnet restore "NpOn.Core.Infras/NpOn.Core.Infras.slnx" \
  --configfile "${CONFIG_FILE}" \
  --no-http-cache \
  -p:UseLocalProjectReferences=false \
  -p:NpOnPackageVersion="${VERSION}" \
  -p:NpOnCoreVersion="${VERSION}"

dotnet pack "NpOn.Core.Infras/NpOn.Core.Infras.slnx" \
  -c "${CONFIGURATION}" \
  --no-restore \
  -o "${FEED_CLI_PATH}" \
  -p:UseLocalProjectReferences=false \
  -p:Version="${VERSION}" \
  -p:PackageVersion="${VERSION}" \
  -p:NpOnPackageVersion="${VERSION}" \
  -p:NpOnCoreVersion="${VERSION}" \
  -p:NpOnCoreInfrasVersion="${VERSION}"

echo "[3/3] Restoring & packing NpOn.Platform against local feed..."
dotnet restore "NpOn.Platform/NpOn.Platform.slnx" \
  --configfile "${CONFIG_FILE}" \
  --no-http-cache \
  -p:UseLocalProjectReferences=false \
  -p:NpOnPackageVersion="${VERSION}" \
  -p:NpOnCoreVersion="${VERSION}"

dotnet pack "NpOn.Platform/NpOn.Platform.slnx" \
  -c "${CONFIGURATION}" \
  --no-restore \
  -o "${FEED_CLI_PATH}" \
  -p:UseLocalProjectReferences=false \
  -p:Version="${VERSION}" \
  -p:PackageVersion="${VERSION}" \
  -p:NpOnPackageVersion="${VERSION}" \
  -p:NpOnCoreVersion="${VERSION}" \
  -p:NpOnPlatformVersion="${VERSION}"

printf '%s\n' "${VERSION}" > "${FEED_DIR}/.npon-feed-version"
echo "==> Packed version ${VERSION} into ${FEED_DIR}"

if [ -n "${PUSH_URL}" ]; then
  if [ -z "${API_KEY}" ]; then
    echo "ERROR: --push-url requires --api-key or NPON_NUGET_TOKEN." >&2
    exit 1
  fi
  shopt -s nullglob
  pkgs=("${FEED_DIR}"/*."${VERSION}".nupkg)
  if [ "${#pkgs[@]}" -eq 0 ]; then
    echo "ERROR: No .nupkg files matching version ${VERSION} found in ${FEED_DIR}." >&2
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
