-- AccountService Owned PostgreSQL Schema (Sanitized V3)

CREATE TABLE IF NOT EXISTS acc_srv_account
(
    id           uuid                     DEFAULT gen_random_uuid() NOT NULL PRIMARY KEY,
    username     varchar(255)                                       NOT NULL CONSTRAINT uq_acc_srv_account_username UNIQUE,
    password     varchar(255)                                       NOT NULL,
    full_name    varchar(500),
    phone_number varchar(20),
    created_at   timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at   timestamp with time zone DEFAULT CURRENT_TIMESTAMP,
    avatar_url   text,
    permission   integer                  DEFAULT 0,
    email        varchar(200),
    status       integer                  DEFAULT 0                 NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS idx_acc_email_lower_unique
    ON acc_srv_account (lower(email::text));

CREATE INDEX IF NOT EXISTS idx_acc_phone_number
    ON acc_srv_account (phone_number);

CREATE INDEX IF NOT EXISTS idx_acc_phone_number_password
    ON acc_srv_account (phone_number, password);

CREATE INDEX IF NOT EXISTS idx_acc_username_lower
    ON acc_srv_account (lower(username::text));

CREATE INDEX IF NOT EXISTS idx_acc_username_lower_password
    ON acc_srv_account (lower(username::text), password);

CREATE TABLE IF NOT EXISTS acc_srv_account_address
(
    id                 uuid                     DEFAULT gen_random_uuid() NOT NULL PRIMARY KEY,
    acc_srv_account_id uuid                                               NOT NULL,
    country_id         uuid,
    province_id        uuid,
    district_id        uuid,
    ward_id            uuid,
    address_line       varchar(500),
    address_type       integer                  DEFAULT 0                 NOT NULL,
    created_at         timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at         timestamp with time zone DEFAULT CURRENT_TIMESTAMP,
    province_code      varchar(50)
);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_address_account_id
    ON acc_srv_account_address (acc_srv_account_id);

CREATE TABLE IF NOT EXISTS acc_srv_account_group
(
    id                        uuid                                               NOT NULL,
    acc_srv_account_leader_id uuid                                               NOT NULL,
    acc_srv_account_member    uuid                                               NOT NULL,
    group_name                varchar(500),
    group_type                integer                  DEFAULT 0,
    created_at                timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at                timestamp with time zone DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (id, acc_srv_account_leader_id, acc_srv_account_member)
);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_group_id_leader
    ON acc_srv_account_group (id, acc_srv_account_leader_id);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_group_leader_member
    ON acc_srv_account_group (acc_srv_account_leader_id, acc_srv_account_member);

CREATE TABLE IF NOT EXISTS acc_srv_account_group_permission_controller
(
    acc_srv_account_group_id                   uuid                                               NOT NULL,
    acc_srv_account_permission_controller_code varchar(200)                                       NOT NULL,
    access_permission                          integer                                            NOT NULL,
    created_at                                 timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at                                 timestamp with time zone,
    CONSTRAINT acc_srv_group_permission_controller_pkey
        PRIMARY KEY (acc_srv_account_group_id, acc_srv_account_permission_controller_code)
);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_group_permission_controller_acc_srv_group_i
    ON acc_srv_account_group_permission_controller (acc_srv_account_group_id);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_group_permission_controller_acc_srv_group_p
    ON acc_srv_account_group_permission_controller (acc_srv_account_permission_controller_code);

CREATE TABLE IF NOT EXISTS acc_srv_account_info
(
    id                    uuid      DEFAULT gen_random_uuid() NOT NULL PRIMARY KEY,
    acc_srv_account_id    uuid                                NOT NULL,
    full_name             varchar(200),
    date_of_birth         date,
    gender                integer,
    occupation            varchar(200),
    marital_status        varchar(50),
    bio                   text,
    website               varchar(200),
    social_links          text,
    identification_number varchar(50),
    passport_number       varchar(50),
    tax_code              varchar(50),
    company_name          varchar(200),
    company_address       text,
    status                integer   DEFAULT 0                 NOT NULL,
    created_at            timestamp DEFAULT CURRENT_TIMESTAMP,
    updated_at            timestamp DEFAULT CURRENT_TIMESTAMP,
    current_lang_code     varchar(5)
);

CREATE INDEX IF NOT EXISTS idx_account_info_account_id
    ON acc_srv_account_info (acc_srv_account_id);

CREATE INDEX IF NOT EXISTS idx_account_info_full_name
    ON acc_srv_account_info (full_name);

CREATE INDEX IF NOT EXISTS idx_account_info_national_id
    ON acc_srv_account_info (identification_number);

CREATE TABLE IF NOT EXISTS acc_srv_account_login
(
    id                 uuid                     DEFAULT gen_random_uuid() NOT NULL
        CONSTRAINT acc_srv_account_login_pkey_2 PRIMARY KEY,
    acc_srv_account_id uuid                                               NOT NULL,
    username           varchar(255)                                       NOT NULL,
    password           varchar(255)                                       NOT NULL,
    auth_type          integer                                            NOT NULL,
    login_type         integer                                            NOT NULL,
    full_name          varchar(500),
    phone_number       varchar(20),
    device_id          varchar(200),
    token              text,
    refresh_token      text
        CONSTRAINT uq_acc_srv_account_login_refresh_token_2 UNIQUE,
    created_at         timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at         timestamp with time zone DEFAULT CURRENT_TIMESTAMP,
    permission         integer                  DEFAULT 0,
    session_id         varchar(200),
    minute_expire      integer                  DEFAULT 0,
    token_status       integer                  DEFAULT 0,
    avatar_url         text,
    email              varchar(200)             DEFAULT NULL::character varying,
    refresh_token_date timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    last_sync_date     timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_login_last_sync_date
    ON acc_srv_account_login (last_sync_date);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_login_session_id
    ON acc_srv_account_login (session_id);

CREATE TABLE IF NOT EXISTS acc_srv_account_login_hist
(
    id                 uuid,
    acc_srv_account_id uuid,
    username           varchar(255),
    password           varchar(255),
    auth_type          integer,
    login_type         integer,
    full_name          varchar(500),
    phone_number       varchar(20),
    device_id          varchar(200),
    token              text,
    refresh_token      text,
    created_at         timestamp with time zone,
    updated_at         timestamp with time zone,
    permission         integer,
    session_id         varchar(200),
    minute_expire      integer,
    token_status       integer,
    avatar_url         text,
    email              varchar(200),
    refresh_token_date timestamp with time zone,
    last_sync_date     timestamp with time zone
);

CREATE TABLE IF NOT EXISTS acc_srv_account_mapping
(
    acc_srv_account_id        uuid                                               NOT NULL,
    parent_acc_srv_account_id uuid                                               NOT NULL,
    acc_srv_account_group_id  uuid,
    created_at                timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at                timestamp with time zone DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (acc_srv_account_id, parent_acc_srv_account_id)
);

CREATE INDEX IF NOT EXISTS idx_account_mapping_acc_srv_account_id
    ON acc_srv_account_mapping (acc_srv_account_id);

CREATE INDEX IF NOT EXISTS idx_account_mapping_parent_acc_srv_account_id
    ON acc_srv_account_mapping (parent_acc_srv_account_id);

CREATE TABLE IF NOT EXISTS acc_srv_account_menu
(
    id            uuid                     DEFAULT gen_random_uuid() NOT NULL PRIMARY KEY,
    type          integer                                            NOT NULL,
    title_key     varchar(255),
    icon          varchar(100),
    path          varchar(500),
    parent_id     uuid,
    display_order integer                  DEFAULT 0                 NOT NULL,
    disabled      boolean                  DEFAULT false             NOT NULL,
    scope         integer                                            NOT NULL,
    module        varchar(100),
    menu_status   integer                  DEFAULT 0                 NOT NULL,
    created_at    timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at    timestamp with time zone DEFAULT CURRENT_TIMESTAMP,
    CONSTRAINT acc_srv_account_menu_constraint_id_title_key UNIQUE (id, title_key)
);

CREATE TABLE IF NOT EXISTS acc_srv_account_permission_controller
(
    host_code           varchar(200)                                       NOT NULL,
    version_id          uuid                                               NOT NULL,
    code                varchar(200)                                       NOT NULL,
    permission          integer                  DEFAULT 0                 NOT NULL,
    created_at          timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at          timestamp with time zone,
    description         varchar(255),
    required_permission integer,
    PRIMARY KEY (host_code, code)
);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_permission_controller_code
    ON acc_srv_account_permission_controller (code);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_permission_controller_host_code
    ON acc_srv_account_permission_controller (host_code);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_permission_controller_host_code_and_code
    ON acc_srv_account_permission_controller (host_code, code);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_permission_controller_host_code_and_version
    ON acc_srv_account_permission_controller (host_code, version_id);

CREATE TABLE IF NOT EXISTS acc_srv_account_permission_exception
(
    acc_srv_account_id                         uuid                                               NOT NULL,
    acc_srv_account_permission_controller_code varchar(200)                                       NOT NULL,
    access_permission                          integer                                            NOT NULL,
    created_at                                 timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at                                 timestamp with time zone,
    PRIMARY KEY (acc_srv_account_id, acc_srv_account_permission_controller_code)
);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_permission_exception_acc_srv_account_id
    ON acc_srv_account_permission_exception (acc_srv_account_id);

CREATE INDEX IF NOT EXISTS idx_acc_srv_account_permission_exception_acc_srv_account_permis
    ON acc_srv_account_permission_exception (acc_srv_account_permission_controller_code);

CREATE OR REPLACE VIEW vw_account_permission_extended_stats(account_id, position, permission, total_users, priority) AS
WITH priority_1 AS (
    WITH RECURSIVE
        bit_positions AS (SELECT generate_series(0, 5) AS pos),
        active_bits AS (
            SELECT DISTINCT 1 << b.pos AS bit_value
            FROM bit_positions b
            JOIN acc_srv_account a_1
                ON (a_1.permission & (1 << b.pos)) <> 0 AND a_1.status = 1
        )
    SELECT
        NULL::uuid AS account_id,
        'Bit '::text || (ln(f.bit_value::double precision) / ln(2::double precision))::integer AS "position",
        f.bit_value AS permission,
        count(a.id)::integer AS total_users,
        1 AS priority
    FROM active_bits f
    LEFT JOIN acc_srv_account a ON (a.permission & f.bit_value) = f.bit_value
    GROUP BY f.bit_value
    ORDER BY f.bit_value
),
priority_2 AS (
    SELECT
        acc_srv_account_mapping.parent_acc_srv_account_id AS account_id,
        'Mapped Group'::text AS "position",
        0 AS permission,
        count(acc_srv_account_mapping.acc_srv_account_id)::integer AS total_users,
        2 AS priority
    FROM acc_srv_account_mapping
    GROUP BY acc_srv_account_mapping.parent_acc_srv_account_id
)
SELECT priority_1.account_id, priority_1."position", priority_1.permission, priority_1.total_users, priority_1.priority
FROM priority_1
UNION ALL
SELECT priority_2.account_id, priority_2."position", acc.permission, priority_2.total_users, priority_2.priority
FROM priority_2, acc_srv_account acc
WHERE acc.id = priority_2.account_id AND acc.status = 1;

CREATE OR REPLACE VIEW vw_account_permission_stage_stats
    (stage, start_date, end_date, account_id, position, permission, total_users, priority) AS
WITH stages AS (
    SELECT 1 AS stage, 'Current Week'::text AS stage_name, date_trunc('week'::text, CURRENT_DATE::timestamp with time zone) AS s_date, CURRENT_TIMESTAMP AS e_date
    UNION ALL
    SELECT 1 AS stage, 'Last Week'::text AS stage_name, date_trunc('week'::text, CURRENT_DATE - '7 days'::interval) AS s_date, date_trunc('week'::text, CURRENT_DATE::timestamp with time zone) - '00:00:01'::interval AS e_date
    UNION ALL
    SELECT 2 AS stage, 'Current Month'::text AS stage_name, date_trunc('month'::text, CURRENT_DATE::timestamp with time zone) AS s_date, CURRENT_TIMESTAMP AS e_date
    UNION ALL
    SELECT 2 AS stage, 'Last Month'::text AS stage_name, date_trunc('month'::text, CURRENT_DATE - '1 mon'::interval) AS s_date, date_trunc('month'::text, CURRENT_DATE::timestamp with time zone) - '00:00:01'::interval AS e_date
    UNION ALL
    SELECT 3 AS stage, 'Current Quarter'::text AS stage_name, date_trunc('quarter'::text, CURRENT_DATE::timestamp with time zone) AS s_date, CURRENT_TIMESTAMP AS e_date
    UNION ALL
    SELECT 3 AS stage, 'Last Quarter'::text AS stage_name, date_trunc('quarter'::text, CURRENT_DATE - '3 mons'::interval) AS s_date, date_trunc('quarter'::text, CURRENT_DATE::timestamp with time zone) - '00:00:01'::interval AS e_date
    UNION ALL
    SELECT 4 AS stage, 'All Time'::text AS stage_name, (SELECT min(acc_srv_account.created_at) FROM acc_srv_account) AS s_date, CURRENT_TIMESTAMP AS e_date
),
bit_positions AS (SELECT generate_series(0, 5) AS pos),
priority_1 AS (
    SELECT
        s.stage, s.s_date AS start_date, s.e_date AS end_date, NULL::uuid AS account_id,
        'Bit '::text || b.pos AS "position", 1 << b.pos AS permission, count(a.id)::integer AS total_users, 1 AS priority
    FROM stages s
    CROSS JOIN bit_positions b
    LEFT JOIN acc_srv_account a ON (a.permission & (1 << b.pos)) <> 0 AND a.status = 1
        AND a.created_at >= s.s_date AND a.created_at <= s.e_date
    GROUP BY s.stage, s.s_date, s.e_date, b.pos
),
priority_2 AS (
    SELECT
        s.stage, s.s_date AS start_date, s.e_date AS end_date, m.parent_acc_srv_account_id AS account_id,
        'Mapped Group'::text AS "position", 0 AS permission, count(m.acc_srv_account_id)::integer AS total_users, 2 AS priority
    FROM stages s
    CROSS JOIN acc_srv_account_mapping m
    JOIN acc_srv_account child ON m.acc_srv_account_id = child.id
    WHERE child.status = 1 AND child.created_at >= s.s_date AND child.created_at <= s.e_date
    GROUP BY s.stage, s.s_date, s.e_date, m.parent_acc_srv_account_id
)
SELECT p1.stage, p1.start_date, p1.end_date, p1.account_id, p1."position", p1.permission, p1.total_users, p1.priority
FROM priority_1 p1
UNION ALL
SELECT p2.stage, p2.start_date, p2.end_date, p2.account_id, p2."position", acc.permission, p2.total_users, p2.priority
FROM priority_2 p2
JOIN acc_srv_account acc ON acc.id = p2.account_id AND acc.status = 1;
