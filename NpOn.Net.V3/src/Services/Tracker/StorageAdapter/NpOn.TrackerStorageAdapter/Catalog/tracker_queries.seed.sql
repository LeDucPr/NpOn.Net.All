-- Local Query Catalog Seed for TrackerService (ClickHouse - EDb.ClickHouse = 9)
-- Exact 3 Tracker ClickHouse queries migrated from V2 general_tracker_queries.sql
-- Parameter FieldType values map to Common.Extensions.NpOn.CommonEnums.DatabaseEnums.EClickHouseDbType:
--   3  = EClickHouseDbType.Int32
--   12 = EClickHouseDbType.String
--   17 = EClickHouseDbType.DateTime64

-- 1. tracker_system_log_search_by_severity
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0000-7000-8000-000000000101',
    'tracker_system_log_search_by_severity',
    'Search ClickHouse system_log entries partitioned by severity_bucket and time range',
    NULL,
    'SELECT
    id,
    created_at,
    event_date,
    level,
    log_type,
    source,
    message,
    process_uid,
    trace_id,
    correlation_id,
    service_name,
    action_name,
    category,
    severity_bucket,
    is_success,
    has_warning,
    status_code,
    duration_ms,
    query_code,
    error_code,
    error_message,
    input_payload,
    output_summary,
    client_ip,
    account_id,
    span_id,
    parent_span_id,
    target_service,
    target_endpoint,
    attributes_json
FROM system_log
WHERE severity_bucket = @severity_bucket
  AND created_at >= @from_utc
  AND created_at <= @to_utc
  AND (@service_name = '''' OR service_name = @service_name)
ORDER BY created_at DESC
LIMIT @limit OFFSET @offset',
    1,
    'TrackerService',
    9,
    1
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0000-7000-8000-000000000101';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0000-7000-8001-000000000101', '01960000-0000-7000-8000-000000000101', 'severity_bucket', 3, 'EClickHouseDbType.Int32', 0),
    ('01960000-0000-7000-8001-000000000102', '01960000-0000-7000-8000-000000000101', 'from_utc', 17, 'EClickHouseDbType.DateTime64', 1),
    ('01960000-0000-7000-8001-000000000103', '01960000-0000-7000-8000-000000000101', 'to_utc', 17, 'EClickHouseDbType.DateTime64', 2),
    ('01960000-0000-7000-8001-000000000104', '01960000-0000-7000-8000-000000000101', 'service_name', 12, 'EClickHouseDbType.String', 3),
    ('01960000-0000-7000-8001-000000000105', '01960000-0000-7000-8000-000000000101', 'limit', 3, 'EClickHouseDbType.Int32', 4),
    ('01960000-0000-7000-8001-000000000106', '01960000-0000-7000-8000-000000000101', 'offset', 3, 'EClickHouseDbType.Int32', 5);

-- 2. tracker_system_log_search_by_trace
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0000-7000-8000-000000000102',
    'tracker_system_log_search_by_trace',
    'Search ClickHouse system_log entries by distributed trace_id',
    NULL,
    'SELECT
    id,
    created_at,
    event_date,
    level,
    log_type,
    source,
    message,
    process_uid,
    trace_id,
    correlation_id,
    service_name,
    action_name,
    category,
    severity_bucket,
    is_success,
    has_warning,
    status_code,
    duration_ms,
    query_code,
    error_code,
    error_message,
    input_payload,
    output_summary,
    client_ip,
    account_id,
    span_id,
    parent_span_id,
    target_service,
    target_endpoint,
    attributes_json
FROM system_log
WHERE trace_id = @trace_id
ORDER BY created_at ASC',
    1,
    'TrackerService',
    9,
    1
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0000-7000-8000-000000000102';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0000-7000-8001-000000000201', '01960000-0000-7000-8000-000000000102', 'trace_id', 12, 'EClickHouseDbType.String', 0);

-- 3. tracker_system_log_stats_by_minute
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0000-7000-8000-000000000103',
    'tracker_system_log_stats_by_minute',
    'Aggregate 1-minute system_log statistics from mv_system_log_1m_stats',
    NULL,
    'SELECT
    bucket_minute,
    severity_bucket,
    service_name,
    category,
    sum(total_count) AS total_count,
    sum(error_count) AS error_count,
    sum(warning_count) AS warning_count,
    sum(total_duration_ms) AS total_duration_ms
FROM mv_system_log_1m_stats
WHERE bucket_minute >= @from_utc
  AND bucket_minute <= @to_utc
  AND (@severity_bucket = 0 OR severity_bucket = @severity_bucket)
  AND (@service_name = '''' OR service_name = @service_name)
GROUP BY bucket_minute, severity_bucket, service_name, category
ORDER BY bucket_minute DESC',
    1,
    'TrackerService',
    9,
    1
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0000-7000-8000-000000000103';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0000-7000-8001-000000000301', '01960000-0000-7000-8000-000000000103', 'from_utc', 17, 'EClickHouseDbType.DateTime64', 0),
    ('01960000-0000-7000-8001-000000000302', '01960000-0000-7000-8000-000000000103', 'to_utc', 17, 'EClickHouseDbType.DateTime64', 1),
    ('01960000-0000-7000-8001-000000000303', '01960000-0000-7000-8000-000000000103', 'severity_bucket', 3, 'EClickHouseDbType.Int32', 2),
    ('01960000-0000-7000-8001-000000000304', '01960000-0000-7000-8000-000000000103', 'service_name', 12, 'EClickHouseDbType.String', 3);
