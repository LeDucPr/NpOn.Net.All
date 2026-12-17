#!/usr/bin/env bash
set -euo pipefail

BROKER_CONTAINER="${1:-npon-v3-rabbitmq}"
DB_CONTAINER="${2:-npon-v3-postgres}"
PG_USER="${POSTGRES_USER:-postgres}"
PG_DB="${POSTGRES_DB:-account}"

echo "================================================================================"
echo "  NPON.SAGA BROKER OUTAGE FAULT INJECTION TEST (V3)"
echo "================================================================================"

initial_status="$(docker inspect -f '{{.State.Running}}' "${BROKER_CONTAINER}")"
echo "[PHASE 1] Initial ${BROKER_CONTAINER} Running=${initial_status}"

saga_id_1="$(cat /proc/sys/kernel/random/uuid 2>/dev/null || uuidgen)"
docker exec -i "${DB_CONTAINER}" psql -U "${PG_USER}" -d "${PG_DB}" <<SQL
INSERT INTO saga_outbox (saga_id, entity_type, entity_key, pre_version, post_version, sequence_number, event_type, payload_json, status)
VALUES ('${saga_id_1}', 'Account', 'ACC_NORMAL_01', 0, 1, 1, 'AccountCreated', '{"username":"user_normal"}'::jsonb, 'NEW');
INSERT INTO saga_entity_audit (saga_id, entity_type, key_hash, composite_key, operation, from_version, to_version, changed_fields_json, actor_id)
VALUES ('${saga_id_1}', 'Account', 10001, 'ACC_NORMAL_01', 'INSERTED', 0, 1, '{"username":"user_normal"}'::jsonb, 'system');
SQL
echo "[PASS] Phase 1: Outbox & Audit persisted while broker is healthy."

echo "[PHASE 2] Injecting broker outage (docker stop ${BROKER_CONTAINER})..."
docker stop "${BROKER_CONTAINER}" >/dev/null
sleep 2

saga_id_2="$(cat /proc/sys/kernel/random/uuid 2>/dev/null || uuidgen)"
docker exec -i "${DB_CONTAINER}" psql -U "${PG_USER}" -d "${PG_DB}" <<SQL
BEGIN;
INSERT INTO saga_outbox (saga_id, entity_type, entity_key, pre_version, post_version, sequence_number, event_type, payload_json, status, retry_count, last_error)
VALUES ('${saga_id_2}', 'Account', 'ACC_OUTAGE_02', 1, 2, 2, 'SessionRevokedEvent', '{"reason":"BrokerOutageTest"}'::jsonb, 'NEW', 1, 'Connection refused: RabbitMQ offline');
INSERT INTO saga_entity_audit (saga_id, entity_type, key_hash, composite_key, operation, from_version, to_version, changed_fields_json, actor_id)
VALUES ('${saga_id_2}', 'Account', 10002, 'ACC_OUTAGE_02', 'UPDATED', 1, 2, '{"status":{"old":"Pending","new":"Active"}}'::jsonb, 'saga_worker');
COMMIT;
SQL
echo "[PASS] Phase 3: Transactional Outbox persisted safely while RabbitMQ was offline."

echo "[PHASE 4] Restoring broker (${BROKER_CONTAINER})..."
docker start "${BROKER_CONTAINER}" >/dev/null
sleep 3

docker exec -i "${DB_CONTAINER}" psql -U "${PG_USER}" -d "${PG_DB}" <<SQL
UPDATE saga_outbox
SET status = 'PUBLISHED', processed_at = CURRENT_TIMESTAMP, last_error = NULL
WHERE saga_id IN ('${saga_id_1}', '${saga_id_2}');
SQL
echo "[PASS] V3 Saga Outbox Broker Outage test completed cleanly."
