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

if [ -n "${FEED_OVERRIDE}" ]; then
  FEED_DIR="$(normalize_slashes "${FEED_OVERRIDE}")"
elif [ -n "${NPON_LOCAL_FEED:-}" ]; then
  FEED_DIR="$(normalize_slashes "${NPON_LOCAL_FEED}")"
else
  FEED_DIR=".npon/packages"
fi

REPOS=(
  "NpOn.Core/NpOn.Core.slnx"
  "NpOn.Core.Infras/NpOn.Core.Infras.slnx"
  "NpOn.Platform/NpOn.Platform.slnx"
  "NpOn.Net.V3/NpOn.Net.V3.slnx"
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

  local config_file="NuGet.Config"
  if [ "${FEED_DIR}" != ".npon/packages" ] && [ -f ".npon/nuget.local.config" ]; then
    config_file=".npon/nuget.local.config"
  fi

  local props=(
    "-p:UseLocalProjectReferences=false"
    "-p:NpOnPackageVersion=${resolved_version}"
    "-p:NpOnCoreVersion=${resolved_version}"
    "-p:NpOnCoreInfrasVersion=${resolved_version}"
    "-p:NpOnPlatformVersion=${resolved_version}"
  )

  for sln in "${REPOS[@]}"; do
    echo "--> [Feed Mode] Restore, Build & Test: ${sln} (Version=${resolved_version})"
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
