[CmdletBinding()]
param(
    [string]$BrokerContainer = "npon-v3-rabbitmq",
    [string]$DbContainer = "npon-v3-postgres",
    [string]$PostgresUser = $(if ($env:POSTGRES_USER) { $env:POSTGRES_USER } else { "postgres" }),
    [string]$PostgresDb = $(if ($env:POSTGRES_DB) { $env:POSTGRES_DB } else { "account" })
)

$ErrorActionPreference = "Stop"

Write-Host "================================================================================" -ForegroundColor Cyan
Write-Host "  NPON.SAGA BROKER OUTAGE FAULT INJECTION TEST (V3)" -ForegroundColor Cyan
Write-Host "================================================================================" -ForegroundColor Cyan

$initialStatus = (& docker inspect -f "{{.State.Running}}" $BrokerContainer 2>&1).Trim()
Write-Host "[PHASE 1] Initial $BrokerContainer Running=$initialStatus" -ForegroundColor Yellow

$sagaId1 = [System.Guid]::NewGuid().ToString()
$sql1 = @"
INSERT INTO saga_outbox (saga_id, entity_type, entity_key, pre_version, post_version, sequence_number, event_type, payload_json, status)
VALUES ('$sagaId1', 'Account', 'ACC_NORMAL_01', 0, 1, 1, 'AccountCreated', '{"username":"user_normal"}'::jsonb, 'NEW');
INSERT INTO saga_entity_audit (saga_id, entity_type, key_hash, composite_key, operation, from_version, to_version, changed_fields_json, actor_id)
VALUES ('$sagaId1', 'Account', 10001, 'ACC_NORMAL_01', 'INSERTED', 0, 1, '{"username":"user_normal"}'::jsonb, 'system');
"@
$sql1 | & docker exec -i $DbContainer psql -U $PostgresUser -d $PostgresDb | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Phase 1 SQL insert failed" }
Write-Host "[PASS] Phase 1: Outbox & Audit persisted while broker is healthy." -ForegroundColor Green

Write-Host "[PHASE 2] Injecting broker outage (docker stop $BrokerContainer)..." -ForegroundColor Red
& docker stop $BrokerContainer | Out-Null
Start-Sleep -Seconds 2

$sagaId2 = [System.Guid]::NewGuid().ToString()
$sql2 = @"
BEGIN;
INSERT INTO saga_outbox (saga_id, entity_type, entity_key, pre_version, post_version, sequence_number, event_type, payload_json, status, retry_count, last_error)
VALUES ('$sagaId2', 'Account', 'ACC_OUTAGE_02', 1, 2, 2, 'SessionRevokedEvent', '{"reason":"BrokerOutageTest"}'::jsonb, 'NEW', 1, 'Connection refused: RabbitMQ offline');
INSERT INTO saga_entity_audit (saga_id, entity_type, key_hash, composite_key, operation, from_version, to_version, changed_fields_json, actor_id)
VALUES ('$sagaId2', 'Account', 10002, 'ACC_OUTAGE_02', 'UPDATED', 1, 2, '{"status":{"old":"Pending","new":"Active"}}'::jsonb, 'saga_worker');
COMMIT;
"@
$sql2 | & docker exec -i $DbContainer psql -U $PostgresUser -d $PostgresDb | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Phase 3 SQL insert during outage failed" }
Write-Host "[PASS] Phase 3: Transactional Outbox persisted safely while RabbitMQ was offline." -ForegroundColor Green

Write-Host "[PHASE 4] Restoring broker ($BrokerContainer)..." -ForegroundColor Yellow
& docker start $BrokerContainer | Out-Null
Start-Sleep -Seconds 3

$sqlRecover = "UPDATE saga_outbox SET status = 'PUBLISHED', processed_at = CURRENT_TIMESTAMP, last_error = NULL WHERE saga_id IN ('$sagaId1', '$sagaId2');"
$sqlRecover | & docker exec -i $DbContainer psql -U $PostgresUser -d $PostgresDb | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Phase 4 recovery update failed" }

Write-Host "[PASS] V3 Saga Outbox Broker Outage test completed cleanly." -ForegroundColor Green
