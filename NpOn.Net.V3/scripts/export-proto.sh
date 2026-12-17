#!/usr/bin/env bash
set -euo pipefail

OUTPUT_DIR="${1:-artifacts/proto}"
CONFIGURATION="${2:-Release}"
USE_LOCAL_REFS="${NPON_USE_LOCAL_REFS:-true}"

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
V3_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"
if [[ "${OUTPUT_DIR}" = /* ]]; then
  TARGET_DIR="${OUTPUT_DIR}"
else
  TARGET_DIR="${V3_ROOT}/${OUTPUT_DIR}"
fi

mkdir -p "${TARGET_DIR}"
cd "${V3_ROOT}"

echo "[export-proto] Running Code-First Proto3 schema export tests (UseLocalProjectReferences=${USE_LOCAL_REFS})..."
dotnet test "${V3_ROOT}/tests/NpOn.Architecture.Tests/NpOn.Architecture.Tests.csproj" \
  -c "${CONFIGURATION}" \
  "-p:UseLocalProjectReferences=${USE_LOCAL_REFS}" \
  --filter "FullyQualifiedName~CodeFirst|FullyQualifiedName~Proto" \
  --nologo

for svc_proto in \
  "${V3_ROOT}/src/Gateways/NpOn.SSO/bin/${CONFIGURATION}/net10.0/proto" \
  "${V3_ROOT}/src/Services/Account/Service/NpOn.AccountService/bin/${CONFIGURATION}/net10.0/proto" \
  "${V3_ROOT}/src/Services/Tracker/Service/NpOn.TrackerService/bin/${CONFIGURATION}/net10.0/proto"; do
  if [[ -d "${svc_proto}" ]]; then
    cp -R "${svc_proto}/." "${TARGET_DIR}/"
  fi
done

proto_count="$(find "${TARGET_DIR}" -type f -name '*.proto' | wc -l | tr -d ' ')"
echo "[export-proto] Export complete. Proto files in ${TARGET_DIR}: ${proto_count}"
