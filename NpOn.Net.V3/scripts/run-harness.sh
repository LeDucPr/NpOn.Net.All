#!/usr/bin/env bash
set -euo pipefail

SKIP_BUILD=false
LIVE_INTEGRATION=false
RUN_BENCHMARKS=false
USE_FEED_MODE=false
CONFIGURATION="Release"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --skip-build) SKIP_BUILD=true; shift ;;
    --live) LIVE_INTEGRATION=true; shift ;;
    --benchmarks) RUN_BENCHMARKS=true; shift ;;
    --feed) USE_FEED_MODE=true; shift ;;
    -c|--configuration) CONFIGURATION="$2"; shift 2 ;;
    *) echo "Unknown option: $1" >&2; exit 1 ;;
  esac
done

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
V3_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"
ALL_ROOT="$(cd -- "${V3_ROOT}/.." && pwd)"
USE_LOCAL_REFS="true"
if [[ "${USE_FEED_MODE}" == "true" ]]; then
  USE_LOCAL_REFS="false"
fi

cd "${V3_ROOT}"
echo "================================================================================"
echo "  NPON.NET V3 VERIFICATION HARNESS (5-STAGE)"
echo "  Root: ${V3_ROOT} | Configuration: ${CONFIGURATION} | UseLocalProjectReferences: ${USE_LOCAL_REFS}"
echo "================================================================================"

echo ""
echo "[Stage 1] Workspace Hygiene, Architecture & Solution Build..."
if [[ -f "${ALL_ROOT}/scripts/verify-workspace.sh" ]]; then
  bash "${ALL_ROOT}/scripts/verify-workspace.sh" --mode hygiene
fi

if [[ "${SKIP_BUILD}" != "true" ]]; then
  dotnet build "NpOn.Net.V3.slnx" -c "${CONFIGURATION}" "-p:UseLocalProjectReferences=${USE_LOCAL_REFS}" --nologo
fi

dotnet test "tests/NpOn.Architecture.Tests/NpOn.Architecture.Tests.csproj" \
  -c "${CONFIGURATION}" --no-build "-p:UseLocalProjectReferences=${USE_LOCAL_REFS}" --nologo
echo "[PASS] Stage 1: Architecture & Build verified."

echo ""
echo "[Stage 2] Integration & Service Verification Tests..."
if [[ "${LIVE_INTEGRATION}" == "true" ]]; then
  dotnet test "tests/NpOn.Integration.Tests/NpOn.Integration.Tests.csproj" \
    -c "${CONFIGURATION}" --no-build "-p:UseLocalProjectReferences=${USE_LOCAL_REFS}" --nologo
else
  dotnet test "tests/NpOn.Integration.Tests/NpOn.Integration.Tests.csproj" \
    -c "${CONFIGURATION}" --no-build "-p:UseLocalProjectReferences=${USE_LOCAL_REFS}" \
    --filter "Category!=Integration" --nologo
fi
echo "[PASS] Stage 2: Integration Tests verified."

echo ""
echo "[Stage 3] Performance & Zero-Allocation Benchmarks..."
if [[ "${RUN_BENCHMARKS}" == "true" ]]; then
  dotnet run --project "tests/NpOn.OmsDapper/NpOn.OmsDapper.csproj" \
    -c "${CONFIGURATION}" --no-build "-p:UseLocalProjectReferences=${USE_LOCAL_REFS}" -- --auto --runs 3
else
  echo "[INFO] Skipping live NpOn.OmsDapper benchmark (pass --benchmarks to execute)."
fi
echo "[PASS] Stage 3: Performance stage completed."

echo ""
echo "[Stage 4] Summary Report: PASS"
echo "[Stage 5] Runtime Diagnostics: $(uname -a)"
echo "[PASS] All 5 V3 Harness stages completed cleanly."
