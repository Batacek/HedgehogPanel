#!/bin/sh
# Runs once, when the postgres container initialises an empty database, after 01-create.sql.
# Creates the role the panel connects as (see app-role.sql). The superuser from POSTGRES_USER
# stays for administration only.
set -eu

if [ -z "${APP_DB_USER:-}" ] || [ -z "${APP_DB_PASSWORD:-}" ]; then
  echo "APP_DB_USER and APP_DB_PASSWORD are not set; skipping the panel's database role." >&2
  exit 0
fi

if [ "$APP_DB_USER" = "$POSTGRES_USER" ]; then
  echo "APP_DB_USER is the superuser; skipping the panel's database role." >&2
  exit 0
fi

psql --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" \
  -v app_user="$APP_DB_USER" -v app_password="$APP_DB_PASSWORD" \
  -f /deploy/app-role.sql
