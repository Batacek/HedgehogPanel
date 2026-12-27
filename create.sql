/*
============================================================================
  ██╗  ██╗███████╗██████╗  ██████╗ ███████╗██╗  ██╗ ██████╗  ██████╗ 
  ██║  ██║██╔════╝██╔══██╗██╔════╝ ██╔════╝██║  ██║██╔═══██╗██╔════╝ 
  ███████║█████╗  ██║  ██║██║  ███╗█████╗  ███████║██║   ██║██║  ███╗
  ██╔══██║██╔══╝  ██║  ██║██║   ██║██╔══╝  ██╔══██║██║   ██║██║   ██║
  ██║  ██║███████╗██████╔╝╚██████╔╝███████╗██║  ██║╚██████╔╝╚██████╔╝
  ╚═╝  ╚═╝╚══════╝╚═════╝  ╚═════╝ ╚══════╝╚═╝  ╚═╝ ╚═════╝  ╚═════╝ 
                                                                       
  ██████╗  █████╗ ████████╗ █████╗ ██████╗  █████╗ ███████╗███████╗
  ██╔══██╗██╔══██╗╚══██╔══╝██╔══██╗██╔══██╗██╔══██╗██╔════╝██╔════╝
  ██║  ██║███████║   ██║   ███████║██████╔╝███████║███████╗█████╗  
  ██║  ██║██╔══██║   ██║   ██╔══██║██╔══██╗██╔══██║╚════██║██╔══╝  
  ██████╔╝██║  ██║   ██║   ██║  ██║██████╔╝██║  ██║███████║███████╗
  ╚═════╝ ╚═╝  ╚═╝   ╚═╝   ╚═╝  ╚═╝╚═════╝ ╚═╝  ╚═╝╚══════╝╚══════╝

  Database Name:    hedgehogdb
  Version:          1.4.0
  Created:          2026
  
  Description:      Database for Server Management System

  Copyright:        © 2026 batacek.eu
  License:          Apache-2.0 license (Check LICENSE file)

  Database Engine:  PostgreSQL
  Extension Used:   pgcrypto (UUID generation)

============================================================================
*/

-- Enable pgcrypto extension for UUID generation
CREATE EXTENSION IF NOT EXISTS "pgcrypto";

-- Drop tables if they exist to start fresh
/*
DROP TABLE IF EXISTS service_owners CASCADE;
DROP TABLE IF EXISTS server_owners CASCADE;
DROP TABLE IF EXISTS services CASCADE;
DROP TABLE IF EXISTS servers CASCADE;
DROP TABLE IF EXISTS nodes CASCADE;
DROP TABLE IF EXISTS user_groups CASCADE;
DROP TABLE IF EXISTS groups CASCADE;
DROP TABLE IF EXISTS users CASCADE; 
DROP TABLE IF EXISTS user_security_events CASCADE;
DROP TABLE IF EXISTS daemon_certificate_authorities CASCADE;
DROP TABLE IF EXISTS schema_migrations CASCADE;
DROP TABLE IF EXISTS service_local_ids CASCADE;
DROP TABLE IF EXISTS server_local_ids CASCADE;
DROP TABLE IF EXISTS user_local_ids CASCADE;
DROP TABLE IF EXISTS local_id_cursors CASCADE;
DROP TABLE IF EXISTS panel_settings CASCADE;
DROP TABLE IF EXISTS user_sessions CASCADE;
DROP TABLE IF EXISTS user_known_addresses CASCADE;
DROP TABLE IF EXISTS user_totp CASCADE;
DROP TABLE IF EXISTS user_recovery_codes CASCADE;
DROP TABLE IF EXISTS user_wrong_codes CASCADE;
*/

-- Users
CREATE TABLE users (
                       uuid UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                       username VARCHAR NOT NULL UNIQUE,
                       email VARCHAR NOT NULL UNIQUE,
                       firstname VARCHAR,
                       middlename VARCHAR,
                       lastname VARCHAR,
                       password_hash VARCHAR NOT NULL, -- bcrypt hash made by the panel, or a locked$ marker for a locked account
                       created_at TIMESTAMP DEFAULT now(),
                       stay_signed_in_denied BOOLEAN NOT NULL DEFAULT false, -- may not keep a session after the browser closes
                       -- The panel checks the same limits before it stores anything, here and in the tables below.
                       CONSTRAINT users_email_length_check CHECK (char_length(email) <= 254),
                       CONSTRAINT users_firstname_length_check CHECK (char_length(firstname) <= 100),
                       CONSTRAINT users_middlename_length_check CHECK (char_length(middlename) <= 100),
                       CONSTRAINT users_lastname_length_check CHECK (char_length(lastname) <= 100)
);

-- Groups
CREATE TABLE groups (
                        uuid UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                        name VARCHAR NOT NULL UNIQUE, -- looked up by name; "admin" grants the Admin role
                        description TEXT,
                        created_at TIMESTAMP DEFAULT now(),
                        stay_signed_in_denied BOOLEAN NOT NULL DEFAULT false, -- members may not keep a session after the browser closes
                        CONSTRAINT groups_name_length_check CHECK (char_length(name) <= 64),
                        CONSTRAINT groups_description_length_check CHECK (char_length(description) <= 500)
);

-- Users <-> Groups (many-to-many)
CREATE TABLE user_groups (
                             user_uuid UUID NOT NULL,
                             group_uuid UUID NOT NULL,
                             priority INT NOT NULL DEFAULT 0,
                             assigned_at TIMESTAMP DEFAULT now(),
                             PRIMARY KEY (user_uuid, group_uuid),
                             FOREIGN KEY (user_uuid) REFERENCES users(uuid) ON DELETE CASCADE,
                             FOREIGN KEY (group_uuid) REFERENCES groups(uuid) ON DELETE CASCADE
);

-- Nodes (Daemons)
CREATE TABLE nodes (
                       uuid UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                       name VARCHAR NOT NULL UNIQUE,
                       ip_address VARCHAR NOT NULL,
                       port INT NOT NULL,
                       description TEXT,
                       status VARCHAR NOT NULL DEFAULT 'Unpaired',
                       daemon_uuid UUID UNIQUE,
                       daemon_version VARCHAR,
                       protocol_version VARCHAR,
                       daemon_token VARCHAR,
                       last_error TEXT,
                       last_seen TIMESTAMP,
                       created_at TIMESTAMP DEFAULT now(),
                       daemon_key_pin VARCHAR(64), -- SHA-256 of the daemon's TLS public key, Base64
                       CONSTRAINT nodes_status_check
                           CHECK (status IN ('Unknown', 'Unpaired', 'Online', 'Offline', 'Incompatible', 'KeyMismatch')),
                       CONSTRAINT nodes_name_length_check CHECK (char_length(name) <= 64),
                       CONSTRAINT nodes_ip_address_length_check CHECK (char_length(ip_address) <= 253),
                       CONSTRAINT nodes_description_length_check CHECK (char_length(description) <= 500)
);

-- Certificate authorities whose certificates the panel accepts from daemons, besides pinned keys
CREATE TABLE daemon_certificate_authorities (
                       uuid UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                       name VARCHAR NOT NULL,
                       certificate TEXT NOT NULL, -- PEM
                       fingerprint VARCHAR(64) NOT NULL UNIQUE,
                       created_at TIMESTAMP DEFAULT now(),
                       CONSTRAINT daemon_certificate_authorities_name_length_check CHECK (char_length(name) <= 100)
);

-- Servers
CREATE TABLE servers (
                         uuid UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                         name VARCHAR NOT NULL,
                         hostname VARCHAR NOT NULL,
                         daemon_port int not null,
                         description TEXT,
                         node_uuid UUID,
                         created_at TIMESTAMP DEFAULT now(),
                         FOREIGN KEY (node_uuid) REFERENCES nodes(uuid) ON DELETE SET NULL,
                         CONSTRAINT servers_name_length_check CHECK (char_length(name) <= 100),
                         CONSTRAINT servers_description_length_check CHECK (char_length(description) <= 500)
);

-- Services
CREATE TABLE services (
                          uuid UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                          server_uuid UUID NOT NULL,
                          name VARCHAR NOT NULL,
                          type SMALLINT NOT NULL, -- small integer for service type
                          description TEXT,
                          created_at TIMESTAMP DEFAULT now(),
                          FOREIGN KEY (server_uuid) REFERENCES servers(uuid) ON DELETE CASCADE,
                          CONSTRAINT services_uuid_server_uniq UNIQUE (uuid, server_uuid) -- lets service_local_ids name both
);

-- Server owners (many-to-many: users & groups)
CREATE TABLE server_owners (
                               server_uuid UUID NOT NULL,
                               user_uuid UUID,
                               group_uuid UUID,
                               assigned_at TIMESTAMP DEFAULT now(),
                               FOREIGN KEY (server_uuid) REFERENCES servers(uuid) ON DELETE CASCADE,
                               FOREIGN KEY (user_uuid) REFERENCES users(uuid) ON DELETE CASCADE,
                               FOREIGN KEY (group_uuid) REFERENCES groups(uuid) ON DELETE CASCADE,
                               CHECK (
                                   (user_uuid IS NOT NULL AND group_uuid IS NULL)
                                       OR (user_uuid IS NULL AND group_uuid IS NOT NULL)
                                   )
);

-- Partial unique indexes for server_owners
CREATE UNIQUE INDEX server_owners_user_uniq ON server_owners(server_uuid, user_uuid) WHERE user_uuid IS NOT NULL;
CREATE UNIQUE INDEX server_owners_group_uniq ON server_owners(server_uuid, group_uuid) WHERE group_uuid IS NOT NULL;


-- Service owners (many-to-many: users & groups)
CREATE TABLE service_owners (
                                service_uuid UUID NOT NULL,
                                user_uuid UUID,
                                group_uuid UUID,
                                assigned_at TIMESTAMP DEFAULT now(),
                                FOREIGN KEY (service_uuid) REFERENCES services(uuid) ON DELETE CASCADE,
                                FOREIGN KEY (user_uuid) REFERENCES users(uuid) ON DELETE CASCADE,
                                FOREIGN KEY (group_uuid) REFERENCES groups(uuid) ON DELETE CASCADE,
                                CHECK (
                                    (user_uuid IS NOT NULL AND group_uuid IS NULL)
                                        OR (user_uuid IS NULL AND group_uuid IS NOT NULL)
                                    )
);

-- Partial unique indexes for service_owners
CREATE UNIQUE INDEX service_owners_user_uniq ON service_owners(service_uuid, user_uuid) WHERE user_uuid IS NOT NULL;
CREATE UNIQUE INDEX service_owners_group_uniq ON service_owners(service_uuid, group_uuid) WHERE group_uuid IS NOT NULL;

-- Indexes for user_groups table (for performance)
CREATE INDEX idx_user_groups_user ON user_groups(user_uuid);
CREATE INDEX idx_user_groups_group ON user_groups(group_uuid);
CREATE INDEX idx_user_groups_user_priority ON user_groups(user_uuid, priority DESC);

-- Indexes on foreign keys for performance
CREATE INDEX idx_server_owners_user ON server_owners(user_uuid);
CREATE INDEX idx_server_owners_group ON server_owners(group_uuid);
CREATE INDEX idx_service_owners_user ON service_owners(user_uuid);
CREATE INDEX idx_service_owners_group ON service_owners(group_uuid);
CREATE INDEX idx_services_server ON services(server_uuid);
CREATE INDEX idx_servers_node ON servers(node_uuid);

CREATE TABLE user_security_events (
                                      id               UUID PRIMARY KEY,
                                      user_id           UUID NULL,
                                      actor_user_id     UUID NULL,

                                      event_type        VARCHAR(100) NOT NULL,
                                      occurred_at_utc   TIMESTAMPTZ NOT NULL,

                                      ip_address        VARCHAR(45) NOT NULL,
                                      user_agent        TEXT NULL,

                                      success           BOOLEAN NOT NULL,
                                      metadata          JSONB NULL
);

CREATE INDEX idx_user_security_events_user_time
    ON user_security_events (user_id, occurred_at_utc DESC);

CREATE INDEX idx_user_security_events_event_time
    ON user_security_events (event_type, occurred_at_utc DESC);

CREATE INDEX idx_user_security_events_actor_time
    ON user_security_events (actor_user_id, occurred_at_utc DESC);

-- The audit log lists events newest first, a page at a time; the id orders events of the same instant.
CREATE INDEX idx_user_security_events_time
    ON user_security_events (occurred_at_utc DESC, id DESC);

-- Events that name a user who may not exist, such as a failed sign-in, keep the name in the metadata.
CREATE INDEX idx_user_security_events_username_time
    ON user_security_events ((metadata->>'username'), occurred_at_utc DESC);

CREATE INDEX idx_user_security_events_ip_time
    ON user_security_events (ip_address, occurred_at_utc DESC);


-- Short addresses: the local numbers (1-254, as in 1.22.3) and DNS-style labels (as in
-- web.db1.alice) of users, servers and services. A user's number and label are global; a server's
-- are in the list of one user, a service's in that user's entry for its server. Entries of owners
-- are made by the panel; an alias is an entry someone made for a server or service they can see.
CREATE TABLE user_local_ids (
                       user_uuid UUID PRIMARY KEY REFERENCES users(uuid) ON DELETE CASCADE,
                       local_id SMALLINT UNIQUE CHECK (local_id BETWEEN 1 AND 254), -- none once all are taken
                       local_dn VARCHAR(63) NOT NULL UNIQUE
                           CHECK (local_dn ~ '^[a-z0-9]([a-z0-9-]*[a-z0-9])?$' AND local_dn ~ '[a-z]')
);

CREATE TABLE server_local_ids (
                       user_uuid UUID NOT NULL REFERENCES users(uuid) ON DELETE CASCADE,
                       server_uuid UUID NOT NULL REFERENCES servers(uuid) ON DELETE CASCADE,
                       local_id SMALLINT CHECK (local_id BETWEEN 1 AND 254),
                       local_dn VARCHAR(63) NOT NULL
                           CHECK (local_dn ~ '^[a-z0-9]([a-z0-9-]*[a-z0-9])?$' AND local_dn ~ '[a-z]'),
                       is_alias BOOLEAN NOT NULL DEFAULT false,
                       PRIMARY KEY (user_uuid, server_uuid),
                       UNIQUE (user_uuid, local_id),
                       UNIQUE (user_uuid, local_dn)
);
CREATE INDEX idx_server_local_ids_server ON server_local_ids(server_uuid);

CREATE TABLE service_local_ids (
                       user_uuid UUID NOT NULL,
                       server_uuid UUID NOT NULL,
                       service_uuid UUID NOT NULL,
                       local_id SMALLINT CHECK (local_id BETWEEN 1 AND 254),
                       local_dn VARCHAR(63) NOT NULL
                           CHECK (local_dn ~ '^[a-z0-9]([a-z0-9-]*[a-z0-9])?$' AND local_dn ~ '[a-z]'),
                       is_alias BOOLEAN NOT NULL DEFAULT false,
                       PRIMARY KEY (user_uuid, service_uuid),
                       UNIQUE (user_uuid, server_uuid, local_id),
                       UNIQUE (user_uuid, server_uuid, local_dn),
                       FOREIGN KEY (user_uuid, server_uuid) REFERENCES server_local_ids(user_uuid, server_uuid) ON DELETE CASCADE,
                       FOREIGN KEY (service_uuid, server_uuid) REFERENCES services(uuid, server_uuid) ON DELETE CASCADE
);
CREATE INDEX idx_service_local_ids_service ON service_local_ids(service_uuid);

-- The number given out last in each list. The next one is the next free number after it, so a
-- number that was freed comes back only after the others, the way process IDs do.
CREATE TABLE local_id_cursors (
                       scope VARCHAR(100) PRIMARY KEY,
                       last_id SMALLINT NOT NULL DEFAULT 0
);

-- Settings administrators change in the panel, one row per setting. A setting without a row
-- has its default; updated_by is the administrator who changed it last.
CREATE TABLE panel_settings (
                       key VARCHAR(100) PRIMARY KEY,
                       value TEXT NOT NULL,
                       updated_at TIMESTAMPTZ NOT NULL DEFAULT now(),
                       updated_by UUID NULL
);

-- One row per sign-in. A session cookie works only while its row is here and not revoked, so
-- signing out ends the session itself, not just the browser's copy of the cookie. Rows are deleted
-- once their session would be over anyway. The uuid is not hashed: it is no credential, because a
-- cookie that carries it cannot be made without the panel's keys.
CREATE TABLE user_sessions (
                       uuid UUID PRIMARY KEY,
                       user_uuid UUID NOT NULL REFERENCES users(uuid) ON DELETE CASCADE,
                       started_at TIMESTAMPTZ NOT NULL,
                       last_seen_at TIMESTAMPTZ NOT NULL, -- to about a minute
                       persistent BOOLEAN NOT NULL, -- stays signed in after the browser closes
                       ip_address VARCHAR(45) NOT NULL, -- at sign-in, like the user agent
                       user_agent TEXT NULL, -- cut to 512 characters
                       revoked_at TIMESTAMPTZ NULL, -- ended before its time, and why
                       revoked_reason VARCHAR(100) NULL
);
CREATE INDEX idx_user_sessions_user ON user_sessions(user_uuid);
CREATE INDEX idx_user_sessions_started ON user_sessions(started_at);

-- The addresses an account signed in from lately. Failed sign-ins from elsewhere do not lock the
-- account for them. A row counts for a time set in the panel and is deleted after it, as are all
-- rows of an account that gets another password.
CREATE TABLE user_known_addresses (
                       user_uuid UUID NOT NULL REFERENCES users(uuid) ON DELETE CASCADE,
                       client VARCHAR(64) NOT NULL, -- an address, or an IPv6 network where those count as one client
                       last_signed_in_at TIMESTAMPTZ NOT NULL,
                       PRIMARY KEY (user_uuid, client)
);
CREATE INDEX idx_user_known_addresses_last ON user_known_addresses(last_signed_in_at);

-- Two-factor authentication with an authenticator app: a row for each account that has it on.
CREATE TABLE user_totp (
                       user_uuid UUID PRIMARY KEY REFERENCES users(uuid) ON DELETE CASCADE,
                       uuid UUID NOT NULL, -- another one each time it is turned on, so what depended on the last time ends
                       secret TEXT NOT NULL, -- encrypted by the panel for this account, with a key kept outside the database
                       last_step BIGINT NOT NULL, -- the 30 seconds the last accepted code was for; only later ones count
                       enabled_at TIMESTAMPTZ NOT NULL
);

-- Codes for signing in without the second factor, each deleted when it is used.
CREATE TABLE user_recovery_codes (
                       user_uuid UUID NOT NULL REFERENCES users(uuid) ON DELETE CASCADE,
                       code_hash VARCHAR(64) NOT NULL, -- SHA-256; the codes are random and too long to be guessed
                       PRIMARY KEY (user_uuid, code_hash)
);

-- Wrong codes of the last 30 days. Whoever typed one knew the password. They are kept here, not in
-- memory, so that a restart does not give anyone new attempts.
CREATE TABLE user_wrong_codes (
                       uuid UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                       user_uuid UUID NOT NULL REFERENCES users(uuid) ON DELETE CASCADE,
                       allowance VARCHAR(80) NOT NULL, -- what it counts against: a known browser, a known address, or all others
                       client VARCHAR(64) NOT NULL, -- as in user_known_addresses
                       failed_at TIMESTAMPTZ NOT NULL,
                       with_old_password BOOLEAN NOT NULL DEFAULT false -- the account has got another password since
);
CREATE INDEX idx_user_wrong_codes_user ON user_wrong_codes(user_uuid, failed_at);

-- The schema version this file describes. The panel applies newer migrations itself, or
-- `dotnet HedgehogPanel.dll migrate` does with a role that may change the schema.
CREATE TABLE schema_migrations (
                       version INT PRIMARY KEY,
                       description TEXT NOT NULL,
                       applied_at TIMESTAMPTZ NOT NULL DEFAULT now()
);
INSERT INTO schema_migrations (version, description)
VALUES (1, 'TLS to daemons: pinned daemon keys, the key-mismatch status and trusted certificate authorities'),
       (2, 'Short addresses: local numbers and labels of users, servers and services'),
       (3, 'Audit log: indexes for listing security events newest first, by username and by address'),
       (4, 'Panel settings that administrators change in the panel'),
       (5, 'Sessions: users and groups that may not stay signed in'),
       (6, 'Sessions: one row per sign-in, so that signing out ends the session itself'),
       (7, 'Limits for the length of names, e-mails, descriptions and node addresses'),
       (8, 'Accounts: the addresses each one signed in from, which a lockout of the account leaves alone'),
       (9, 'Two-factor authentication: secrets of authenticator apps, recovery codes and wrong codes');

-- Groups the panel relies on: membership in "admin" grants the Admin role.
INSERT INTO groups (name, description, created_at)
VALUES ('admin', 'Administrators', NOW()),
       ('default', 'Default users', NOW());

-- No accounts or servers are seeded here. A production panel asks for its first
-- administrator in the first-run setup; a demo panel creates the demo accounts and
-- sample servers itself when it starts (see DefaultAccounts in the panel).
