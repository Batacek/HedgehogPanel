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
  Version:          1.3.0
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
                       created_at TIMESTAMP DEFAULT now()
);

-- Groups
CREATE TABLE groups (
                        uuid UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                        name VARCHAR NOT NULL UNIQUE, -- looked up by name; "admin" grants the Admin role
                        description TEXT,
                        created_at TIMESTAMP DEFAULT now()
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
                           CHECK (status IN ('Unknown', 'Unpaired', 'Online', 'Offline', 'Incompatible', 'KeyMismatch'))
);

-- Certificate authorities whose certificates the panel accepts from daemons, besides pinned keys
CREATE TABLE daemon_certificate_authorities (
                       uuid UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                       name VARCHAR NOT NULL,
                       certificate TEXT NOT NULL, -- PEM
                       fingerprint VARCHAR(64) NOT NULL UNIQUE,
                       created_at TIMESTAMP DEFAULT now()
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
                         FOREIGN KEY (node_uuid) REFERENCES nodes(uuid) ON DELETE SET NULL
);

-- Services
CREATE TABLE services (
                          uuid UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                          server_uuid UUID NOT NULL,
                          name VARCHAR NOT NULL,
                          type SMALLINT NOT NULL, -- small integer for service type
                          description TEXT,
                          created_at TIMESTAMP DEFAULT now(),
                          FOREIGN KEY (server_uuid) REFERENCES servers(uuid) ON DELETE CASCADE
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


-- The schema version this file describes. The panel applies newer migrations itself, or
-- `dotnet HedgehogPanel.dll migrate` does with a role that may change the schema.
CREATE TABLE schema_migrations (
                       version INT PRIMARY KEY,
                       description TEXT NOT NULL,
                       applied_at TIMESTAMPTZ NOT NULL DEFAULT now()
);
INSERT INTO schema_migrations (version, description)
VALUES (1, 'TLS to daemons: pinned daemon keys, the key-mismatch status and trusted certificate authorities');

-- Groups the panel relies on: membership in "admin" grants the Admin role.
INSERT INTO groups (name, description, created_at)
VALUES ('admin', 'Administrators', NOW()),
       ('default', 'Default users', NOW());

-- No accounts or servers are seeded here. A production panel asks for its first
-- administrator in the first-run setup; a demo panel creates the demo accounts and
-- sample servers itself when it starts (see DefaultAccounts in the panel).
