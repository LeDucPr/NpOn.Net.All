#!/usr/bin/env bash
set -euo pipefail

VERIFY_ONLY=0
FORCE=0

usage() {
  cat <<'EOF'
Usage: ./NpOn.Net.V3/scripts/build-query-catalogs.sh [options]

Options:
  --verify-only   Verify existing SQLite query catalogs without rebuilding
  --force         Force rebuild even when seed SHA-256 and counts match
  -h, --help      Show this help
EOF
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --verify-only)
      VERIFY_ONLY=1
      shift
      ;;
    --force)
      FORCE=1
      shift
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

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
V3_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"

PYTHON_BIN=""
for cand in python3 python; do
  if command -v "${cand}" >/dev/null 2>&1; then
    if "${cand}" -c "import sqlite3, hashlib" >/dev/null 2>&1; then
      PYTHON_BIN="${cand}"
      break
    fi
  fi
done

if [ -z "${PYTHON_BIN}" ] && ! command -v sqlite3 >/dev/null 2>&1; then
  echo "ERROR: Neither python3/python (with sqlite3) nor 'sqlite3' CLI was found in PATH." >&2
  exit 1
fi

run_catalog_python() {
  local name="$1"
  local seed_path="$2"
  local db_path="$3"
  local expected_count="$4"
  local expected_db_type="$5"

  "${PYTHON_BIN}" - "$name" "$seed_path" "$db_path" "$expected_count" "$expected_db_type" "$VERIFY_ONLY" "$FORCE" <<'PYEOF'
import datetime
import hashlib
import os
import shutil
import sqlite3
import sys

SCHEMA_SQL = '''
CREATE TABLE IF NOT EXISTS local_query_catalog (
    id           TEXT PRIMARY KEY,
    code         TEXT NOT NULL,
    description  TEXT,
    exec_func    TEXT,
    query        TEXT NOT NULL,
    exec_type    INTEGER NOT NULL,
    service_name TEXT NOT NULL,
    db_type      INTEGER NOT NULL,
    access_mode  INTEGER NOT NULL,
    UNIQUE(code, db_type)
);
CREATE TABLE IF NOT EXISTS local_query_param (
    id                TEXT PRIMARY KEY,
    catalog_id        TEXT NOT NULL,
    field_name        TEXT NOT NULL,
    field_type        INTEGER NOT NULL,
    field_type_string TEXT,
    order_sort        INTEGER NOT NULL DEFAULT 0,
    FOREIGN KEY(catalog_id) REFERENCES local_query_catalog(id) ON DELETE CASCADE
);
CREATE TABLE IF NOT EXISTS catalog_metadata (
    schema_version TEXT PRIMARY KEY,
    seed_sha256    TEXT NOT NULL,
    built_utc      TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_lqc_code_db ON local_query_catalog(code, db_type);
CREATE INDEX IF NOT EXISTS idx_lqp_catalog_order ON local_query_param(catalog_id, order_sort);
'''

def sha256_file(path):
    with open(path, 'rb') as f:
        return hashlib.sha256(f.read()).hexdigest().lower()

def verify_db(db_path, expected_sha, expected_count, expected_db_type):
    if not os.path.isfile(db_path):
        return False, f"Database file does not exist: {db_path}"
    conn = sqlite3.connect(f"file:{db_path}?mode=ro", uri=True)
    try:
        cur = conn.cursor()
        jm = cur.execute("PRAGMA journal_mode;").fetchone()
        if not jm or str(jm[0]).lower() != "delete":
            return False, f"Expected journal_mode=delete, got {jm}"
        ic = cur.execute("PRAGMA integrity_check;").fetchone()
        if not ic or str(ic[0]).lower() != "ok":
            return False, f"PRAGMA integrity_check failed: {ic}"
        meta = cur.execute("SELECT seed_sha256, built_utc FROM catalog_metadata WHERE schema_version = '1';").fetchone()
        if not meta:
            return False, "Missing catalog_metadata row for schema_version='1'"
        if str(meta[0]).lower() != expected_sha:
            return False, f"seed_sha256 mismatch (db={meta[0]}, seed={expected_sha})"
        cnt = cur.execute("SELECT COUNT(*) FROM local_query_catalog WHERE db_type = ?;", (expected_db_type,)).fetchone()[0]
        total_cnt = cur.execute("SELECT COUNT(*) FROM local_query_catalog;").fetchone()[0]
        if cnt != expected_count or total_cnt != expected_count:
            return False, f"Expected {expected_count} queries (db_type={expected_db_type}), got typed={cnt}, total={total_cnt}"
        return True, f"sha256={expected_sha[:12]}.. queries={cnt} built_utc={meta[1]}"
    except Exception as exc:
        return False, str(exc)
    finally:
        conn.close()

def main():
    name, seed_path, db_path, expected_count_s, expected_db_type_s, verify_only_s, force_s = sys.argv[1:8]
    expected_count = int(expected_count_s)
    expected_db_type = int(expected_db_type_s)
    verify_only = verify_only_s == "1"
    force = force_s == "1"

    if not os.path.isfile(seed_path):
        print(f"ERROR: Missing seed SQL file: {seed_path}", file=sys.stderr)
        return 1

    expected_sha = sha256_file(seed_path)

    if verify_only:
        ok, msg = verify_db(db_path, expected_sha, expected_count, expected_db_type)
        if not ok:
            print(f"[FAIL] {name}: {msg}", file=sys.stderr)
            return 1
        print(f"[OK] {name}: verified ({msg})")
        return 0

    if not force and os.path.isfile(db_path):
        ok, msg = verify_db(db_path, expected_sha, expected_count, expected_db_type)
        if ok:
            print(f"[OK] {name}: up-to-date ({msg})")
            return 0

    os.makedirs(os.path.dirname(db_path), exist_ok=True)
    tmp_db = db_path + ".tmp"
    for suffix in ("", "-wal", "-shm", "-journal"):
        for base in (tmp_db, db_path):
            p = base + suffix
            if suffix != "" and os.path.exists(p):
                os.remove(p)
            elif base == tmp_db and os.path.exists(p):
                os.remove(p)

    with open(seed_path, 'r', encoding='utf-8') as f:
        seed_sql = f.read()

    built_utc = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ")
    # Atomicity is guaranteed by building into tmp_db and moving only after verify_db() succeeds.
    conn = sqlite3.connect(tmp_db, isolation_level=None)
    try:
        conn.execute("PRAGMA foreign_keys = ON;")
        conn.execute("PRAGMA journal_mode = DELETE;")
        conn.executescript(SCHEMA_SQL)
        conn.executescript(seed_sql)
        conn.execute(
            "INSERT OR REPLACE INTO catalog_metadata (schema_version, seed_sha256, built_utc) VALUES ('1', ?, ?);",
            (expected_sha, built_utc)
        )
    finally:
        conn.close()

    ok, msg = verify_db(tmp_db, expected_sha, expected_count, expected_db_type)
    if not ok:
        if os.path.exists(tmp_db):
            os.remove(tmp_db)
        print(f"[FAIL] {name}: post-build verification failed: {msg}", file=sys.stderr)
        return 1

    shutil.move(tmp_db, db_path)
    for suffix in ("-wal", "-shm", "-journal"):
        p = db_path + suffix
        if os.path.exists(p):
            os.remove(p)

    print(f"[BUILT] {name}: {db_path} ({msg})")
    return 0

if __name__ == "__main__":
    sys.exit(main())
PYEOF
}

run_catalog_sqlite3_cli() {
  local name="$1"
  local seed_path="$2"
  local db_path="$3"
  local expected_count="$4"
  local expected_db_type="$5"

  if [ ! -f "${seed_path}" ]; then
    echo "ERROR: Missing seed SQL file: ${seed_path}" >&2
    exit 1
  fi

  local seed_sha
  if command -v sha256sum >/dev/null 2>&1; then
    seed_sha="$(sha256sum "${seed_path}" | awk '{print $1}' | tr '[:upper:]' '[:lower:]')"
  else
    seed_sha="$(shasum -a 256 "${seed_path}" | awk '{print $1}' | tr '[:upper:]' '[:lower:]')"
  fi

  if [ "${VERIFY_ONLY}" -eq 0 ]; then
    mkdir -p "$(dirname "${db_path}")"
    local tmp_db="${db_path}.tmp"
    rm -f "${tmp_db}" "${tmp_db}-wal" "${tmp_db}-shm" "${tmp_db}-journal"
    local built_utc
    built_utc="$(date -u +%Y-%m-%dT%H:%M:%SZ)"

    sqlite3 "${tmp_db}" <<'SQL'
PRAGMA foreign_keys = ON;
PRAGMA journal_mode = DELETE;
CREATE TABLE IF NOT EXISTS local_query_catalog (
    id TEXT PRIMARY KEY, code TEXT NOT NULL, description TEXT, exec_func TEXT,
    query TEXT NOT NULL, exec_type INTEGER NOT NULL, service_name TEXT NOT NULL,
    db_type INTEGER NOT NULL, access_mode INTEGER NOT NULL, UNIQUE(code, db_type)
);
CREATE TABLE IF NOT EXISTS local_query_param (
    id TEXT PRIMARY KEY, catalog_id TEXT NOT NULL, field_name TEXT NOT NULL,
    field_type INTEGER NOT NULL, field_type_string TEXT, order_sort INTEGER NOT NULL DEFAULT 0,
    FOREIGN KEY(catalog_id) REFERENCES local_query_catalog(id) ON DELETE CASCADE
);
CREATE TABLE IF NOT EXISTS catalog_metadata (
    schema_version TEXT PRIMARY KEY, seed_sha256 TEXT NOT NULL, built_utc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_lqc_code_db ON local_query_catalog(code, db_type);
CREATE INDEX IF NOT EXISTS idx_lqp_catalog_order ON local_query_param(catalog_id, order_sort);
SQL
    sqlite3 "${tmp_db}" < "${seed_path}"
    sqlite3 "${tmp_db}" "INSERT OR REPLACE INTO catalog_metadata (schema_version, seed_sha256, built_utc) VALUES ('1', '${seed_sha}', '${built_utc}');"
    mv "${tmp_db}" "${db_path}"
  fi

  local jm ic db_sha cnt
  jm="$(sqlite3 "${db_path}" "PRAGMA journal_mode;" | tr '[:upper:]' '[:lower:]' | tr -d '[:space:]')"
  ic="$(sqlite3 "${db_path}" "PRAGMA integrity_check;" | tr '[:upper:]' '[:lower:]' | tr -d '[:space:]')"
  db_sha="$(sqlite3 "${db_path}" "SELECT seed_sha256 FROM catalog_metadata WHERE schema_version = '1';" | tr '[:upper:]' '[:lower:]' | tr -d '[:space:]')"
  cnt="$(sqlite3 "${db_path}" "SELECT COUNT(*) FROM local_query_catalog WHERE db_type = ${expected_db_type};" | tr -d '[:space:]')"

  if [ "${jm}" != "delete" ] || [ "${ic}" != "ok" ] || [ "${db_sha}" != "${seed_sha}" ] || [ "${cnt}" != "${expected_count}" ]; then
    echo "[FAIL] ${name}: journal_mode=${jm} integrity=${ic} sha=${db_sha} count=${cnt} (expected=${expected_count})" >&2
    exit 1
  fi
  echo "[OK] ${name}: ${db_path} (sha256=${seed_sha:0:12}.. queries=${cnt})"
}

run_catalog() {
  if [ -n "${PYTHON_BIN}" ]; then
    run_catalog_python "$@"
  else
    run_catalog_sqlite3_cli "$@"
  fi
}

# Expected catalog baselines (EDb enum values from NpOn.Core: Postgres=3, ClickHouse=9).
# Update these constants whenever queries are added/removed in the corresponding *.seed.sql file.
readonly DB_TYPE_POSTGRES=3
readonly DB_TYPE_CLICKHOUSE=9
readonly EXPECTED_ACCOUNT_QUERY_COUNT=21
readonly EXPECTED_TRACKER_QUERY_COUNT=3

run_catalog \
  "AccountService" \
  "${V3_ROOT}/src/Services/Account/StorageAdapter/NpOn.AccountStorageAdapter/Catalog/account_queries.seed.sql" \
  "${V3_ROOT}/src/Services/Account/StorageAdapter/NpOn.AccountStorageAdapter/Catalog/account_queries.db" \
  "${EXPECTED_ACCOUNT_QUERY_COUNT}" \
  "${DB_TYPE_POSTGRES}"

run_catalog \
  "TrackerService" \
  "${V3_ROOT}/src/Services/Tracker/StorageAdapter/NpOn.TrackerStorageAdapter/Catalog/tracker_queries.seed.sql" \
  "${V3_ROOT}/src/Services/Tracker/StorageAdapter/NpOn.TrackerStorageAdapter/Catalog/tracker_queries.db" \
  "${EXPECTED_TRACKER_QUERY_COUNT}" \
  "${DB_TYPE_CLICKHOUSE}"
