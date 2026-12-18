[CmdletBinding()]
param(
    [switch]$VerifyOnly,
    [switch]$Force,
    [switch]$Help
)

$ErrorActionPreference = "Stop"

if ($Help.IsPresent) {
    Write-Host "Usage: ./NpOn.Net.V3/scripts/build-query-catalogs.ps1 [-VerifyOnly] [-Force] [-Help]"
    return
}

function Resolve-PythonSqlite {
    $candidates = @(
        @{ Exe = "python"; Prefix = @() },
        @{ Exe = "python3"; Prefix = @() },
        @{ Exe = "py"; Prefix = @("-3") }
    )
    foreach ($cand in $candidates) {
        $cmd = Get-Command $cand.Exe -ErrorAction SilentlyContinue
        if ($null -eq $cmd) { continue }
        try {
            $args = @($cand.Prefix + @("-c", "import sqlite3, hashlib; print('ok')"))
            $out = & $cmd.Source @args 2>$null
            if ($LASTEXITCODE -eq 0 -and ($out -join "") -match "ok") {
                return @{
                    Exe = $cmd.Source
                    Prefix = $cand.Prefix
                }
            }
        }
        catch {
            # Ignore non-functional shims (e.g. Windows Store alias)
        }
    }
    return $null
}

# Expected catalog baselines (EDb enum values from NpOn.Core: Postgres=3, ClickHouse=9).
# Update these constants whenever queries are added/removed in the corresponding *.seed.sql file.
$dbTypePostgres = 3
$dbTypeClickHouse = 9
$expectedAccountQueryCount = 21
$expectedTrackerQueryCount = 3

$v3Root = Split-Path -Parent $PSScriptRoot
$catalogs = @(
    @{
        Name = "AccountService"
        Seed = [System.IO.Path]::Combine($v3Root, "src/Services/Account/StorageAdapter/NpOn.AccountStorageAdapter/Catalog/account_queries.seed.sql")
        Db = [System.IO.Path]::Combine($v3Root, "src/Services/Account/StorageAdapter/NpOn.AccountStorageAdapter/Catalog/account_queries.db")
        ExpectedCount = $expectedAccountQueryCount
        ExpectedDbType = $dbTypePostgres
    },
    @{
        Name = "TrackerService"
        Seed = [System.IO.Path]::Combine($v3Root, "src/Services/Tracker/StorageAdapter/NpOn.TrackerStorageAdapter/Catalog/tracker_queries.seed.sql")
        Db = [System.IO.Path]::Combine($v3Root, "src/Services/Tracker/StorageAdapter/NpOn.TrackerStorageAdapter/Catalog/tracker_queries.db")
        ExpectedCount = $expectedTrackerQueryCount
        ExpectedDbType = $dbTypeClickHouse
    }
)

$pythonCmd = Resolve-PythonSqlite
$sqliteCli = Get-Command sqlite3 -ErrorAction SilentlyContinue

if ($null -eq $pythonCmd -and $null -eq $sqliteCli) {
    throw "Neither Python (with sqlite3) nor 'sqlite3' CLI was found in PATH."
}

$pyWorker = @"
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
"@

if ($null -ne $pythonCmd) {
    $tempPy = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), ("npon_build_catalog_" + [System.Guid]::NewGuid().ToString("N") + ".py"))
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($tempPy, $pyWorker.Replace("`r`n", "`n"), $utf8NoBom)
    try {
        foreach ($cat in $catalogs) {
            $verifyFlag = if ($VerifyOnly.IsPresent) { "1" } else { "0" }
            $forceFlag = if ($Force.IsPresent) { "1" } else { "0" }
            $args = @($pythonCmd.Prefix + @($tempPy, $cat.Name, $cat.Seed, $cat.Db, $cat.ExpectedCount.ToString(), $cat.ExpectedDbType.ToString(), $verifyFlag, $forceFlag))
            & $pythonCmd.Exe @args
            if ($LASTEXITCODE -ne 0) {
                throw ("Query catalog build/verification failed for " + $cat.Name)
            }
        }
    }
    finally {
        Remove-Item -Path $tempPy -Force -ErrorAction SilentlyContinue
    }
}
else {
    foreach ($cat in $catalogs) {
        if (-not [System.IO.File]::Exists($cat.Seed)) {
            throw ("Missing seed SQL file: " + $cat.Seed)
        }
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try {
            $seedBytes = [System.IO.File]::ReadAllBytes($cat.Seed)
            $seedSha = ([System.BitConverter]::ToString($sha.ComputeHash($seedBytes))).Replace("-", "").ToLowerInvariant()
        }
        finally {
            $sha.Dispose()
        }

        if (-not $VerifyOnly.IsPresent) {
            $dir = [System.IO.Path]::GetDirectoryName($cat.Db)
            $null = [System.IO.Directory]::CreateDirectory($dir)
            $tmpDb = $cat.Db + ".tmp"
            if ([System.IO.File]::Exists($tmpDb)) { [System.IO.File]::Delete($tmpDb) }
            $builtUtc = [System.DateTime]::UtcNow.ToString("O", [System.Globalization.CultureInfo]::InvariantCulture)
            $ddl = @"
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
"@
            $ddl | & $sqliteCli.Source $tmpDb
            if ($LASTEXITCODE -ne 0) { throw ("sqlite3 schema creation failed for " + $cat.Name) }
            Get-Content -Raw -Path $cat.Seed | & $sqliteCli.Source $tmpDb
            if ($LASTEXITCODE -ne 0) { throw ("sqlite3 seed load failed for " + $cat.Name) }
            "INSERT OR REPLACE INTO catalog_metadata (schema_version, seed_sha256, built_utc) VALUES ('1', '$seedSha', '$builtUtc');" | & $sqliteCli.Source $tmpDb
            if ($LASTEXITCODE -ne 0) { throw ("sqlite3 metadata insert failed for " + $cat.Name) }
            Move-Item -Path $tmpDb -Destination $cat.Db -Force
        }

        $jm = (& $sqliteCli.Source $cat.Db "PRAGMA journal_mode;").Trim().ToLowerInvariant()
        $ic = (& $sqliteCli.Source $cat.Db "PRAGMA integrity_check;").Trim().ToLowerInvariant()
        $dbSha = (& $sqliteCli.Source $cat.Db "SELECT seed_sha256 FROM catalog_metadata WHERE schema_version = '1';").Trim().ToLowerInvariant()
        $cnt = [int](& $sqliteCli.Source $cat.Db "SELECT COUNT(*) FROM local_query_catalog WHERE db_type = $($cat.ExpectedDbType);").Trim()
        if ($jm -ne "delete" -or $ic -ne "ok" -or $dbSha -ne $seedSha -or $cnt -ne $cat.ExpectedCount) {
            throw ("Verification failed for $($cat.Name): journal_mode=$jm integrity=$ic sha=$dbSha count=$cnt")
        }
        Write-Host ("[OK] {0}: {1} (sha256={2}.. queries={3})" -f $cat.Name, $cat.Db, $seedSha.Substring(0, 12), $cnt) -ForegroundColor Green
    }
}
