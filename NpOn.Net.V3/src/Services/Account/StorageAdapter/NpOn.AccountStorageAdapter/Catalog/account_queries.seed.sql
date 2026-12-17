-- Local Query Catalog Seed for AccountService (PostgreSQL - EDb.Postgres = 3)
-- 21 Account PG queries (17 core + 4 cold-start/catalog-sync queries)

-- 1. account_get_by_username_or_phone_number_or_email (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0004-7003-8000-000000000000',
    'account_get_by_username_or_phone_number_or_email',
    'Get accounts matching username, phone_number, or email',
    NULL,
    'SELECT *
FROM public.acc_srv_account
WHERE (LOWER(username) = LOWER(@username)
    OR LOWER(phone_number) = LOWER(@phone_number)
    OR LOWER(email) = LOWER(@email));',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0004-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0004-7003-8001-000000000001', '01960000-0004-7003-8000-000000000000', 'username', 22, 'NpgsqlDbType.Varchar', 0),
    ('01960000-0004-7003-8001-000000000002', '01960000-0004-7003-8000-000000000000', 'phone_number', 22, 'NpgsqlDbType.Varchar', 1),
    ('01960000-0004-7003-8001-000000000003', '01960000-0004-7003-8000-000000000000', 'email', 22, 'NpgsqlDbType.Varchar', 2);

-- 2. account_get_by_username_and_password (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0005-7003-8000-000000000000',
    'account_get_by_username_and_password',
    'Authenticate account by username/phone and password',
    NULL,
    'SELECT *
FROM public.acc_srv_account
WHERE ((LOWER(username) = LOWER(@username)) OR (phone_number = @username))
  AND password = @password;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0005-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0005-7003-8001-000000000001', '01960000-0005-7003-8000-000000000000', 'username', 22, 'NpgsqlDbType.Varchar', 0),
    ('01960000-0005-7003-8001-000000000002', '01960000-0005-7003-8000-000000000000', 'password', 22, 'NpgsqlDbType.Varchar', 1);

-- 3. account_login_info_get_by_refresh_token (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0011-7003-8000-000000000000',
    'account_login_info_get_by_refresh_token',
    'Get login session by refresh_token',
    NULL,
    'SELECT * FROM public.acc_srv_account_login WHERE refresh_token = @refresh_token;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0011-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0011-7003-8001-000000000001', '01960000-0011-7003-8000-000000000000', 'refresh_token', 19, 'NpgsqlDbType.Text', 0);

-- 4. account_get_by_id (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0002-7003-8000-000000000000',
    'account_get_by_id',
    'Get account by primary id',
    NULL,
    'SELECT * FROM public.acc_srv_account WHERE id = @id;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0002-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0002-7003-8001-000000000001', '01960000-0002-7003-8000-000000000000', 'id', 27, 'NpgsqlDbType.Uuid', 0);

-- 5. account_get_by_ids (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0003-7003-8000-000000000000',
    'account_get_by_ids',
    'Get accounts by list of ids',
    NULL,
    'SELECT e.*
FROM public.acc_srv_account e
JOIN (SELECT unnest(@ids::uuid[]) AS id) c ON e.id = c.id;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0003-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0003-7003-8001-000000000001', '01960000-0003-7003-8000-000000000000', 'ids', -2147483621, 'NpgsqlDbType.Array|Uuid', 0);

-- 6. account_login_info_get_by_session_id (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0010-7003-8000-000000000000',
    'account_login_info_get_by_session_id',
    'Get login session by session_id',
    NULL,
    'SELECT * FROM public.acc_srv_account_login WHERE session_id = @session_id;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0010-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0010-7003-8001-000000000001', '01960000-0010-7003-8000-000000000000', 'session_id', 22, 'NpgsqlDbType.Varchar', 0);

-- 7. account_info_active_get_by_id (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-000a-7003-8000-000000000000',
    'account_info_active_get_by_id',
    'Get active account info by account id',
    NULL,
    'SELECT * FROM public.acc_srv_account_info WHERE acc_srv_account_id = @account_id AND status = 1;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-000a-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-000a-7003-8001-000000000001', '01960000-000a-7003-8000-000000000000', 'account_id', 27, 'NpgsqlDbType.Uuid', 0);

-- 8. account_info_active_get_by_ids (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-000b-7003-8000-000000000000',
    'account_info_active_get_by_ids',
    'Get active account info by account ids',
    NULL,
    'SELECT e.*
FROM public.acc_srv_account_info e
JOIN (SELECT unnest(@account_ids::uuid[]) AS account_id) c ON e.acc_srv_account_id = c.account_id
WHERE e.status = 1;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-000b-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-000b-7003-8001-000000000001', '01960000-000b-7003-8000-000000000000', 'account_ids', -2147483621, 'NpgsqlDbType.Array|Uuid', 0);

-- 9. account_addresses_get_by_ids (db_type=3, access_mode=1)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-000d-7003-8000-000000000000',
    'account_addresses_get_by_ids',
    'Get account addresses by address ids',
    NULL,
    'SELECT e.*
FROM public.acc_srv_account_address e
JOIN (SELECT unnest(@ids::uuid[]) AS id) c ON e.id = c.id;',
    1,
    'AccountService',
    3,
    1
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-000d-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-000d-7003-8001-000000000001', '01960000-000d-7003-8000-000000000000', 'ids', -2147483621, 'NpgsqlDbType.Array|Uuid', 0);

-- 10. account_addresses_default_get_by_account_ids (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-000e-7003-8000-000000000000',
    'account_addresses_default_get_by_account_ids',
    'Get default addresses by account ids',
    NULL,
    'SELECT e.*
FROM public.acc_srv_account_address e
JOIN (SELECT unnest(@account_ids::uuid[]) AS account_id) c ON e.acc_srv_account_id = c.account_id
WHERE e.address_type = 1;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-000e-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-000e-7003-8001-000000000001', '01960000-000e-7003-8000-000000000000', 'account_ids', -2147483621, 'NpgsqlDbType.Array|Uuid', 0);

-- 11. account_exception_controller_get_by_account_id (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-001b-7003-8000-000000000000',
    'account_exception_controller_get_by_account_id',
    'Get permission exceptions by account_id',
    NULL,
    'SELECT * FROM public.acc_srv_account_permission_exception WHERE acc_srv_account_id = @account_id;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-001b-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-001b-7003-8001-000000000001', '01960000-001b-7003-8000-000000000000', 'account_id', 27, 'NpgsqlDbType.Uuid', 0);

-- 12. account_exception_controller_delete_old_version_by_host_code (db_type=3, access_mode=3)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0019-7003-8000-000000000000',
    'account_exception_controller_delete_old_version_by_host_code',
    'Delete outdated permission controllers for host_code',
    NULL,
    'DELETE FROM public.acc_srv_account_permission_controller
WHERE host_code = @host_code AND version_id <> @version_id;',
    1,
    'AccountService',
    3,
    3
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0019-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0019-7003-8001-000000000001', '01960000-0019-7003-8000-000000000000', 'host_code', 22, 'NpgsqlDbType.Varchar', 0),
    ('01960000-0019-7003-8001-000000000002', '01960000-0019-7003-8000-000000000000', 'version_id', 27, 'NpgsqlDbType.Uuid', 1);

-- 13. account_exception_controller_get_by_account_id_and_controller_codes (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-001c-7003-8000-000000000000',
    'account_exception_controller_get_by_account_id_and_controller_codes',
    'Get permission exceptions by account_id and controller_codes',
    NULL,
    'SELECT e.*
FROM public.acc_srv_account_permission_exception e
JOIN (SELECT unnest(@controller_codes::varchar[]) AS code) c ON e.acc_srv_account_permission_controller_code = c.code
WHERE e.acc_srv_account_id = @account_id;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-001c-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-001c-7003-8001-000000000001', '01960000-001c-7003-8000-000000000000', 'account_id', 27, 'NpgsqlDbType.Uuid', 0),
    ('01960000-001c-7003-8001-000000000002', '01960000-001c-7003-8000-000000000000', 'controller_codes', -2147483626, 'NpgsqlDbType.Array|Varchar', 1);

-- 14. account_permission_controller_get_by_codes (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0018-7003-8000-000000000000',
    'account_permission_controller_get_by_codes',
    'Get permission controllers by codes',
    NULL,
    'SELECT e.*
FROM public.acc_srv_account_permission_controller e
JOIN (SELECT unnest(@codes::varchar[]) AS code) c ON e.code = c.code;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0018-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0018-7003-8001-000000000001', '01960000-0018-7003-8000-000000000000', 'codes', -2147483626, 'NpgsqlDbType.Array|Varchar', 0);

-- 15. account_permission_exception_delete_orphaned (db_type=3, access_mode=3)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-001f-7003-8000-000000000000',
    'account_permission_exception_delete_orphaned',
    'Delete orphaned permission exception rows',
    NULL,
    'DELETE FROM public.acc_srv_account_permission_exception e
WHERE NOT EXISTS (
    SELECT 1 FROM public.acc_srv_account_permission_controller c
    WHERE c.code = e.acc_srv_account_permission_controller_code
);',
    1,
    'AccountService',
    3,
    3
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-001f-7003-8000-000000000000';

-- 16. account_permission_exception_reconcile (db_type=3, access_mode=3)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0020-7003-8000-000000000000',
    'account_permission_exception_reconcile',
    'Reconcile redundant permission exceptions matching controller bitmask',
    NULL,
    'DELETE FROM public.acc_srv_account_permission_exception e
USING public.acc_srv_account a, public.acc_srv_account_permission_controller c
WHERE e.acc_srv_account_id = a.id
  AND e.acc_srv_account_permission_controller_code = c.code
  AND c.code = ANY(@controller_codes::varchar[])
  AND (
      (
          (COALESCE(a.permission, 0) & c.permission) <> 0
          AND (c.required_permission IS NULL OR c.required_permission = 0 OR (COALESCE(a.permission, 0) & c.required_permission) <> 0)
          AND e.access_permission = @enable_access
      )
      OR
      (
          (
              (COALESCE(a.permission, 0) & c.permission) = 0
              OR (c.required_permission IS NOT NULL AND c.required_permission <> 0 AND (COALESCE(a.permission, 0) & c.required_permission) = 0)
          )
          AND e.access_permission = @disable_access
      )
  );',
    1,
    'AccountService',
    3,
    3
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0020-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0020-7003-8001-000000000001', '01960000-0020-7003-8000-000000000000', 'controller_codes', -2147483626, 'NpgsqlDbType.Array|Varchar', 0),
    ('01960000-0020-7003-8001-000000000002', '01960000-0020-7003-8000-000000000000', 'enable_access', 9, 'NpgsqlDbType.Integer', 1),
    ('01960000-0020-7003-8001-000000000003', '01960000-0020-7003-8000-000000000000', 'disable_access', 9, 'NpgsqlDbType.Integer', 2);

-- 17. account_group_get_by_group_ids (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0015-7003-8000-000000000000',
    'account_group_get_by_group_ids',
    'Get account groups by group_ids with paging',
    NULL,
    'SELECT e.*
FROM public.acc_srv_account_group e
JOIN (SELECT unnest(@group_ids::uuid[]) AS id) c ON e.id = c.id
ORDER BY e.id, e.created_at
LIMIT @page_size OFFSET (@page_index * @page_size);',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0015-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0015-7003-8001-000000000001', '01960000-0015-7003-8000-000000000000', 'group_ids', -2147483621, 'NpgsqlDbType.Array|Uuid', 0),
    ('01960000-0015-7003-8001-000000000002', '01960000-0015-7003-8000-000000000000', 'page_size', 9, 'NpgsqlDbType.Integer', 1),
    ('01960000-0015-7003-8001-000000000003', '01960000-0015-7003-8000-000000000000', 'page_index', 9, 'NpgsqlDbType.Integer', 2);

-- 18. account_permission_exception_get_all_active (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0021-7003-8000-000000000000',
    'account_permission_exception_get_all_active',
    'Get all permission exceptions for active accounts (cold-start snapshot fallback)',
    NULL,
    'SELECT e.*
FROM public.acc_srv_account_permission_exception e
JOIN public.acc_srv_account a ON a.id = e.acc_srv_account_id
WHERE a.status = 1;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0021-7003-8000-000000000000';

-- 19. account_get_disabled_ids (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0022-7003-8000-000000000000',
    'account_get_disabled_ids',
    'Get all disabled/inactive account IDs (cold-start snapshot fallback)',
    NULL,
    'SELECT id FROM public.acc_srv_account WHERE status <> 1;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0022-7003-8000-000000000000';

-- 20. account_permission_controller_get_all (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0023-7003-8000-000000000000',
    'account_permission_controller_get_all',
    'Get all registered permission controller definitions',
    NULL,
    'SELECT * FROM public.acc_srv_account_permission_controller;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0023-7003-8000-000000000000';

-- 21. account_permission_controller_get_by_host_code (db_type=3, access_mode=2)
INSERT OR REPLACE INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
VALUES (
    '01960000-0024-7003-8000-000000000000',
    'account_permission_controller_get_by_host_code',
    'Get permission controller definitions by host_code',
    NULL,
    'SELECT * FROM public.acc_srv_account_permission_controller WHERE host_code = @host_code;',
    1,
    'AccountService',
    3,
    2
);
DELETE FROM local_query_param WHERE catalog_id = '01960000-0024-7003-8000-000000000000';
INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
    ('01960000-0024-7003-8001-000000000001', '01960000-0024-7003-8000-000000000000', 'host_code', 22, 'NpgsqlDbType.Varchar', 0);
