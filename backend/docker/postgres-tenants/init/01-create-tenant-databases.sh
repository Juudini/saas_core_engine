#!/bin/bash
# Runs once, on first container initialization, against the "postgres-tenants"
# Postgres instance. Creates one physical database per seeded tenant
# (see Catalog.Admin/Infrastructure/CatalogSeeder.cs) and enables the citext
# extension each of them needs for case-insensitive columns (e.g. Customer.Email).
#
# Adding a new tenant in production does NOT go through this script - it is
# only for bootstrapping the two demo tenants (acme, globex) that ship with
# this repo. See docs/README section "Add a new tenant" for the real
# provisioning flow (manual CREATE DATABASE + Tools.DbMigrator).
set -e

for db in tenant_acme tenant_globex; do
  echo "Creating database '$db' if it does not exist..."
  psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" <<-EOSQL
    SELECT 'CREATE DATABASE $db'
    WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = '$db')\gexec
EOSQL

  echo "Enabling citext extension on '$db'..."
  psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$db" <<-EOSQL
    CREATE EXTENSION IF NOT EXISTS citext;
EOSQL
done
