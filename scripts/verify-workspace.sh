#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WORKSPACE_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
cd "${WORKSPACE_ROOT}"

MODE="all"
CONFIGURATION="Release"
VERSION=""
FEED_OVERRIDE=""
SKIP_PACK=0
TEST_FILTER=""

usage() {
  cat <<'EOF'
Usage: ./scripts/verify-workspace.sh [options]

Options:
  -m, --mode <all|feed|project|hygiene>  Verification mode (default: all)
  -c, --configuration <Release|Debug>    Build configuration (default: Release)
  -v, --version <semver>                 Explicit version for NuGet feed mode
  -f, --feed <path>                      Override local NuGet feed path
      --skip-pack                        Skip pack-feed step in feed mode
      --filter <expr>                    Optional dotnet test --filter expression
  -h, --help                             Show this help
EOF
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    -m|--mode)
      MODE="${2:?Missing value for $1}"
      shift 2
      ;;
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
    --skip-pack)
      SKIP_PACK=1
      shift
      ;;
    --filter)
      TEST_FILTER="${2:?Missing value for $1}"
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

case "${MODE}" in
  all|feed|project|hygiene) ;;
  *)
    echo "ERROR: Invalid mode '${MODE}'. Expected all|feed|project|hygiene." >&2
    exit 1
    ;;
esac

normalize_slashes() {
  printf '%s' "$1" | tr '\\' '/'
}

resolve_abs_dir() {
  local raw
  raw="$(normalize_slashes "$1")"
  if [[ "${raw}" != /* ]] && [[ ! "${raw}" =~ ^[A-Za-z]:/ ]]; then
    raw="${WORKSPACE_ROOT}/${raw}"
  fi
  if [ -d "${raw}" ]; then
    (cd "${raw}" && normalize_slashes "$(pwd)")
  else
    # Normalize trailing slashes and /./ segments without creating directories.
    raw="$(printf '%s' "${raw}" | sed -e 's#/\./#/#g' -e 's#//*#/#g' -e 's#/$##')"
    printf '%s' "${raw}"
  fi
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

DEFAULT_FEED_DIR="$(resolve_abs_dir "${WORKSPACE_ROOT}/.npon/packages")"
if [ -n "${FEED_OVERRIDE}" ]; then
  FEED_DIR="$(resolve_abs_dir "${FEED_OVERRIDE}")"
elif [ -n "${NPON_LOCAL_FEED:-}" ]; then
  FEED_DIR="$(resolve_abs_dir "${NPON_LOCAL_FEED}")"
else
  FEED_DIR="${DEFAULT_FEED_DIR}"
fi

REPOS=(
  "NpOn.Core/NpOn.Core.slnx"
  "NpOn.Core.Infras/NpOn.Core.Infras.slnx"
  "NpOn.Platform/NpOn.Platform.slnx"
  "NpOn.Net.V3/NpOn.Net.V3.slnx"
)

EXPECTED_PLATFORM_PACKAGES=(
  "NpOn.Grpc"
  "NpOn.Hosting.AspNetCore"
  "NpOn.Observability.Tracker"
  "NpOn.Security.Jwt"
  "NpOn.Security.Grpc"
  "NpOn.Security.EdgeSync"
)

EXPECTED_V3_CONTRACT_PACKAGES=(
  "NpOn.AccountServiceCommand"
  "NpOn.AccountServiceReadModel"
  "NpOn.AccountEnum"
  "NpOn.ShareAccountConstant"
  "NpOn.IAccountService"
  "NpOn.TrackerServiceCommand"
  "NpOn.TrackerServiceReadModel"
  "NpOn.TrackerConstant"
  "NpOn.TrackerEnum"
  "NpOn.ITrackerService"
)

FORBIDDEN_PACKED_TOKENS=(
  "StorageAdapter"
  "ServiceDomain"
  "LocalQueryCatalog"
  "EdgeAuth"
  "ProtoExporter"
)

run_hygiene() {
  echo "==> [Hygiene] Checking workspace root MSBuild isolation, LF endings, syntax & path rules..."

  for forbidden_root in "Directory.Build.props" "Directory.Build.targets" "Directory.Packages.props"; do
    if [ -e "${forbidden_root}" ]; then
      echo "ERROR: Root MSBuild file '${forbidden_root}' must not exist (shadows standalone repos)." >&2
      exit 1
    fi
  done

  local sh_files=()
  while IFS= read -r f; do
    sh_files+=("${f}")
  done < <(find scripts -maxdepth 1 -type f -name '*.sh' 2>/dev/null | LC_ALL=C sort)

  if [ -d "NpOn.Net.V3/scripts" ]; then
    while IFS= read -r f; do
      sh_files+=("${f}")
    done < <(find "NpOn.Net.V3/scripts" -maxdepth 1 -type f -name '*.sh' 2>/dev/null | LC_ALL=C sort)
  fi

  if [ -f ".githooks/pre-push" ]; then
    sh_files+=(".githooks/pre-push")
  fi

  for f in "${sh_files[@]}"; do
    if LC_ALL=C grep -q $'\r' "${f}"; then
      echo "ERROR: CRLF detected in '${f}' (must be LF)." >&2
      exit 1
    fi
    bash -n "${f}"
  done

  local banned_cmd="Get-Net""IPAddress"
  local banned_ps="powershell"".exe"
  local scan_targets=()
  for f in "${sh_files[@]}"; do
    scan_targets+=("${f}")
  done
  while IFS= read -r f; do
    scan_targets+=("${f}")
  done < <(find scripts -maxdepth 1 -type f -name '*.ps1' 2>/dev/null | LC_ALL=C sort)

  if [ -d "NpOn.Net.V3/scripts" ]; then
    while IFS= read -r f; do
      scan_targets+=("${f}")
    done < <(find "NpOn.Net.V3/scripts" -maxdepth 1 -type f -name '*.ps1' 2>/dev/null | LC_ALL=C sort)
  fi

  local repo
  for repo in NpOn.Core NpOn.Core.Infras NpOn.Platform NpOn.Net.V3; do
    if [ -d "${repo}" ]; then
      while IFS= read -r f; do
        scan_targets+=("${f}")
      done < <(find "${repo}" \( -name bin -o -name obj -o -name .git \) -prune -o -type f \( -name '*.csproj' -o -name '*.props' -o -name '*.targets' -o -name '*.slnx' \) -print | LC_ALL=C sort)
    fi
  done

  for f in "${scan_targets[@]}"; do
    if grep -qF "${banned_cmd}" "${f}" || grep -qF "${banned_ps}" "${f}"; then
      echo "ERROR: Banned Windows-only token found in '${f}'." >&2
      exit 1
    fi
    if grep -qE '(^|[^A-Za-z0-9_])[CD]:\\' "${f}"; then
      echo "ERROR: Hardcoded Windows drive path found in '${f}'." >&2
      exit 1
    fi
  done

  for sln in "${REPOS[@]}"; do
    if [ ! -f "${sln}" ]; then
      echo "ERROR: Missing expected solution '${sln}'." >&2
      exit 1
    fi
  done

  echo "==> [Hygiene] PASS"
}

run_feed_mode() {
  echo "==> [Feed Mode] Verifying UseLocalProjectReferences=false across all 4 repos..."

  if [ "${SKIP_PACK}" -eq 0 ]; then
    local pack_args=(--configuration "${CONFIGURATION}" --feed "${FEED_DIR}")
    if [ -n "${VERSION}" ]; then
      pack_args+=(--version "${VERSION}")
    fi
    bash ./scripts/pack-feed.sh "${pack_args[@]}"
  fi

  local resolved_version="${VERSION}"
  if [ -z "${resolved_version}" ] && [ -f "${FEED_DIR}/.npon-feed-version" ]; then
    resolved_version="$(tr -d '\r\n' < "${FEED_DIR}/.npon-feed-version")"
  fi
  if [ -z "${resolved_version}" ]; then
    echo "ERROR: Unable to determine packed NpOn.* version. Pass --version or run without --skip-pack." >&2
    exit 1
  fi

  # Verify all 6 NpOn.Platform packages are present in the feed (including NpOn.Security.Grpc & NpOn.Security.EdgeSync).
  local plat_pkg
  for plat_pkg in "${EXPECTED_PLATFORM_PACKAGES[@]}"; do
    local expected_nupkg="${FEED_DIR}/${plat_pkg}.${resolved_version}.nupkg"
    if [ ! -f "${expected_nupkg}" ]; then
      echo "ERROR: Expected packed Platform package missing: ${expected_nupkg}" >&2
      exit 1
    fi
  done

  # Verify all 10 V3 Shared Contract .nupkg + .snupkg packages (and exact 42 active .nupkg total: 5+21+6+10).
  local resolved_v3_version="${VERSION}"
  if [ -z "${resolved_v3_version}" ] && [ -f "${FEED_DIR}/.npon-v3-contracts-version" ]; then
    resolved_v3_version="$(tr -d '\r\n' < "${FEED_DIR}/.npon-v3-contracts-version")"
  fi
  if [ -z "${resolved_v3_version}" ]; then
    echo "ERROR: Unable to determine packed V3 Shared Contracts version (.npon-v3-contracts-version missing). Run without --skip-pack." >&2
    exit 1
  fi

  local v3_pkg
  for v3_pkg in "${EXPECTED_V3_CONTRACT_PACKAGES[@]}"; do
    if [ ! -f "${FEED_DIR}/${v3_pkg}.${resolved_v3_version}.nupkg" ]; then
      echo "ERROR: Expected packed V3 Contract package missing: ${FEED_DIR}/${v3_pkg}.${resolved_v3_version}.nupkg" >&2
      exit 1
    fi
    if [ ! -f "${FEED_DIR}/${v3_pkg}.${resolved_v3_version}.snupkg" ]; then
      echo "ERROR: Expected packed V3 Contract symbol package missing: ${FEED_DIR}/${v3_pkg}.${resolved_v3_version}.snupkg" >&2
      exit 1
    fi
  done

  shopt -s nullglob
  local upstream_nupkgs=("${FEED_DIR}"/*."${resolved_version}".nupkg)
  local v3_nupkgs=("${FEED_DIR}"/*."${resolved_v3_version}".nupkg)
  local all_feed_pkgs=("${FEED_DIR}"/*.nupkg "${FEED_DIR}"/*.snupkg)
  shopt -u nullglob

  local total_expected_nupkgs=42
  local actual_total_nupkgs
  if [ "${resolved_v3_version}" = "${resolved_version}" ]; then
    actual_total_nupkgs="${#upstream_nupkgs[@]}"
  else
    actual_total_nupkgs=$(( ${#upstream_nupkgs[@]} + ${#v3_nupkgs[@]} ))
  fi
  if [ "${actual_total_nupkgs}" -ne "${total_expected_nupkgs}" ]; then
    echo "ERROR: Expected exactly ${total_expected_nupkgs} active .nupkg files (5 Core + 21 Infras + 6 Platform + 10 V3 Contracts), found ${actual_total_nupkgs}." >&2
    exit 1
  fi

  local f base forbidden_tok
  for f in "${all_feed_pkgs[@]}"; do
    base="$(basename "${f}")"
    for forbidden_tok in "${FORBIDDEN_PACKED_TOKENS[@]}"; do
      if [[ "${base}" == *"${forbidden_tok}"* ]]; then
        echo "ERROR: Forbidden internal package packed in feed: '${base}' (matched '${forbidden_tok}')." >&2
        exit 1
      fi
    done
  done

  # Verify exported Proto3 contract artifacts exist in .npon/protos.
  if [ ! -f ".npon/protos/proto-manifest.json" ]; then
    echo "ERROR: Missing exported Proto3 manifest '.npon/protos/proto-manifest.json'." >&2
    exit 1
  fi
  local proto_count
  proto_count="$(find ".npon/protos" -type f -name '*.proto' | wc -l | tr -d ' ')"
  if [ "${proto_count}" -lt 1 ]; then
    echo "ERROR: Expected at least 1 exported .proto file under '.npon/protos', found 0." >&2
    exit 1
  fi
  echo "--> [Feed Mode] Verified ${actual_total_nupkgs} active .nupkg (10 V3 Contracts @ ${resolved_v3_version}) and ${proto_count} exported .proto file(s)."

  local feed_cli_path
  feed_cli_path="$(to_dotnet_path "${FEED_DIR}")"

  # Ensure nuget.feed.config exists in FEED_DIR even with --skip-pack -f <custom>.
  if [ -d "${FEED_DIR}" ] && [ ! -f "${FEED_DIR}/nuget.feed.config" ]; then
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
  fi

  local config_file="NuGet.Config"
  if [ "${FEED_DIR}" != "${DEFAULT_FEED_DIR}" ]; then
    mkdir -p ".npon"
    config_file=".npon/nuget.local.config"
    cat > "${config_file}" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="npon-local" value="${feed_cli_path}" />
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

  # Standalone per-repo restore check (WITHOUT --configfile ../NuGet.Config):
  # Proves per-repo Directory.Build.targets RestoreConfigFile + <packageSourceMapping> works directly inside each repo.
  echo "--> [Feed Mode] Standalone per-repo restore check (without --configfile)..."
  local standalone_repo
  for standalone_repo in "NpOn.Core.Infras" "NpOn.Platform" "NpOn.Net.V3"; do
    echo "    -> cd ${standalone_repo} && dotnet restore ${standalone_repo}.slnx (no --configfile)"
    if [ "${FEED_DIR}" != "${DEFAULT_FEED_DIR}" ]; then
      (cd "${standalone_repo}" && NPON_LOCAL_FEED="${feed_cli_path}" dotnet restore "${standalone_repo}.slnx" --no-http-cache -p:UseLocalProjectReferences=false -p:NpOnCoreVersion="${resolved_version}" -p:NpOnCoreInfrasVersion="${resolved_version}" -p:NpOnPlatformVersion="${resolved_version}")
    else
      (cd "${standalone_repo}" && unset NPON_LOCAL_FEED && dotnet restore "${standalone_repo}.slnx" --no-http-cache -p:UseLocalProjectReferences=false -p:NpOnCoreVersion="${resolved_version}" -p:NpOnCoreInfrasVersion="${resolved_version}" -p:NpOnPlatformVersion="${resolved_version}")
    fi
  done

  local props=(
    "-p:UseLocalProjectReferences=false"
    "-p:NpOnCoreVersion=${resolved_version}"
    "-p:NpOnCoreInfrasVersion=${resolved_version}"
    "-p:NpOnPlatformVersion=${resolved_version}"
  )

  for sln in "${REPOS[@]}"; do
    echo "--> [Feed Mode] Restore, Build & Test: ${sln} (Upstream=${resolved_version})"
    dotnet restore "${sln}" --configfile "${config_file}" --no-http-cache "${props[@]}"
    dotnet build "${sln}" -c "${CONFIGURATION}" --no-restore "${props[@]}"
    if [ -n "${TEST_FILTER}" ]; then
      dotnet test "${sln}" -c "${CONFIGURATION}" --no-build "${props[@]}" --filter "${TEST_FILTER}"
    else
      dotnet test "${sln}" -c "${CONFIGURATION}" --no-build "${props[@]}"
    fi
  done

  echo "==> [Feed Mode] PASS"
}

run_project_mode() {
  echo "==> [ProjectRef Mode] Verifying UseLocalProjectReferences=true across all 4 repos..."

  for sln in "${REPOS[@]}"; do
    echo "--> [ProjectRef Mode] Restore, Build & Test: ${sln}"
    dotnet restore "${sln}" -p:UseLocalProjectReferences=true
    dotnet build "${sln}" -c "${CONFIGURATION}" --no-restore -p:UseLocalProjectReferences=true
    if [ -n "${TEST_FILTER}" ]; then
      dotnet test "${sln}" -c "${CONFIGURATION}" --no-build -p:UseLocalProjectReferences=true --filter "${TEST_FILTER}"
    else
      dotnet test "${sln}" -c "${CONFIGURATION}" --no-build -p:UseLocalProjectReferences=true
    fi
  done

  echo "==> [ProjectRef Mode] PASS"
}

run_hygiene

case "${MODE}" in
  hygiene)
    ;;
  feed)
    run_feed_mode
    ;;
  project)
    run_project_mode
    ;;
  all)
    run_feed_mode
    run_project_mode
    ;;
esac

echo "==> Workspace verification (${MODE}) completed successfully."
