# Concept: per-level SQL logins, database discovery and settings migration

## Goal

Database access is managed in SQL Server only. Each access level has its own SQL login.
A database is available at a level when that level's login can access it
(`HAS_DBACCESS`). Granting a database therefore means mapping the login to it in SQL
Server; `appsettings.json` is not touched. Queries run under the login of the resolved
level, so SQL Server permissions enforce the level in addition to the application guards.

The static grant lists (`SqlToAi:Databases:*`) and the single per-server credential pair
are removed. Existing user settings are migrated automatically at startup. The settings
template lists every option with its default.

## Settings model

```json
{
  "SqlToAi": {
    "Logins": {
      "SchemaOnly":          { "Enabled": true, "UserId": "", "Password": "", "IntegratedSecurity": false },
      "ReadOnlyAnonymized":  { "Enabled": true, "UserId": "", "Password": "", "IntegratedSecurity": false },
      "ReadOnly":            { "Enabled": true, "UserId": "", "Password": "", "IntegratedSecurity": false },
      "ReadWriteAnonymized": { "Enabled": true, "UserId": "", "Password": "", "IntegratedSecurity": false },
      "ReadWrite":           { "Enabled": true, "UserId": "", "Password": "", "IntegratedSecurity": false, "AllowServerAdmin": false }
    },
    "Discovery": { "CacheTtlSeconds": 60, "CommandTimeoutSeconds": 30 },
    "Servers": {
      "primary": {
        "Server": "",
        "TrustServerCertificate": false,
        "ConnectTimeoutSeconds": 30,
        "ExcludedDatabases": [ "master", "model", "msdb", "tempdb" ],
        "Logins": { "<same five entries as above>": { "AllowServerAdmin": false } },
        "MetadataProvider": { "...": "unchanged" },
        "AnonymizationRules": { "...": "unchanged, CacheTtlSeconds default 30" }
      }
    }
  }
}
```

- `SqlToAi:Logins` holds defaults shared by all servers. `Servers.<alias>.Logins.<Level>`
  overrides the default for one server.
- A login entry is *configured* when `Enabled` is true and either `UserId` is non-empty
  or `IntegratedSecurity` is true. SQL authentication requires `UserId` and `Password`
  (same validation as today's server credentials).
- Effective login per server and level: the server entry if it is configured or explicitly
  `Enabled=false`; otherwise the global entry. An empty server entry (as written by the
  template/migration) therefore inherits. `Enabled=false` on the server switches a level off
  for that server even when a global default exists.
- Only levels with an effective configured login grant anything. No configured login on a
  server means every database on it resolves to `None` (default-deny).
- `UserId`, `Password` support `%VARIABLE%` expansion and environment overrides like other
  fields (`SqlToAi__Logins__ReadOnly__Password`, `SqlToAi__Servers__<alias>__Logins__ReadOnly__Password`).
- Removed: `Servers.<alias>.UserId`, `.Password`, `.IntegratedSecurity`, the whole
  `Databases` section (including the unused `Databases.CacheTtlSeconds`).
- `ExcludedDatabases` keeps its glob semantics and overrides discovery. Its code default and
  template default become `master`, `model`, `msdb`, `tempdb` (these are reachable through
  `guest` for every login). An explicitly configured list replaces the default.
- `MetadataProviderOptions.Enabled` code default becomes `false` to match template and docs.
- `AnonymizationRules.CacheTtlSeconds` default 30 (done in slice A).

## Discovery and effective access level

New singleton service, e.g. `IDatabaseAccessCatalog` (name is the implementer's choice):

- `Task<Result<TargetAccess>> GetAccessAsync(DatabaseTargetContext target, CancellationToken ct)`
  returning the effective `AccessLevel` and the effective login for that level.
- `Task<Result<DatabaseListing>> ListDatabasesAsync(string alias, CancellationToken ct)`
  (names plus an optional note) for `sql_list_databases` / `sql_search_databases`.
- Implements the refresh abstraction from slice A, so `sql_refresh` clears it (all servers
  or one alias).

Per server alias, a snapshot is loaded and cached for `Discovery.CacheTtlSeconds` (reuse
`TtlCache`; concurrent callers share one load):

1. For each level with an effective configured login, open a catalog connection with that
   login (no initial catalog) and run
   `SELECT name FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1`
   plus `IS_SRVROLEMEMBER('sysadmin')`.
2. A login that is a `sysadmin` or holds `CONTROL SERVER` (`IS_SRVROLEMEMBER` or
   `HAS_PERMS_BY_NAME`) cannot represent a restricted level. Unless the effective login entry
   sets `AllowServerAdmin: true`, the level counts as failed (fail-closed, see below) and the
   error names the settings path, never credentials. A warning is logged once per alias and
   level and process, in both cases. With the opt-in the login is used.
3. Each database collects the set of levels whose login can access it. The effective level
   uses the existing restrictive precedence: `SchemaOnly` > `ReadOnlyAnonymized` >
   `ReadOnly` > `ReadWriteAnonymized` > `ReadWrite`, and `ReadOnly` together with
   `ReadWriteAnonymized` yields `ReadOnlyAnonymized` as the policy level. That combination
   has no login of its own, so the access also carries the login level (`ReadOnly`); the
   login level is always a level whose login reaches the database. Keep that logic in one
   place (today `TargetAccessPolicy`).
4. `ExcludedDatabases` matches the raw name and yields `None`.
5. Database names compare case-insensitively (as today's `HasSamePolicyIdentity`).

Failures, fail-closed:

- Cancellation propagates and caches nothing.
- If a level's login fails (open or query), that level contributes no databases. The
  failure is logged with the settings path and a safe category, as `PrimaryConnection`
  does today. The snapshot keeps the error per level.
- `ListDatabasesAsync` returns the error (existing `SQL-AI-0105` TLS/connection,
  `SQL-AI-0106` timeout mapping) when every configured login failed; with partial failures
  it returns the databases of the working logins together with a note for the agent. The old
  "fall back to static lists" path is removed. A server without configured login returns an
  empty list with a note.
- A denial that a failed level may explain returns a concrete error (level, server, settings
  path) instead of the generic `AccessLevel: None` message. Excluded databases stay `None`.
- A reload that is in flight while `sql_refresh` runs must not store its result.
- A snapshot containing failures is cached for at most a short time
  (e.g. min(TTL, 10 s)) so a transient failure heals without `sql_refresh`.

`IAccessLevelProvider` reads from the catalog (the former `ISecurityGuard` is gone; the level
replaces it). Every service performs the access check before opening a connection; keep that
order.

## Connection routing

- `IDatabaseConnectionFactory.CreateTargetConnection` takes the resolved level, e.g.
  `CreateTargetConnection(DatabaseTargetContext target, AccessLevel level, bool pooling = true)`;
  `CreateCatalogConnection(string? alias, AccessLevel level)`. The factory builds the
  connection string from the server endpoint options plus the effective login of that level.
  `AccessLevel.None` or an unconfigured level is an error, never a fallback login.
- Services pass the level they obtained from `QuerySafetyValidator` / `VerifyTargetAsync`.
  Do not resolve the level twice with a possible different answer inside one operation:
  the level used for guards, anonymization and the connection must be the same value.
- `ApplicationName` stays `SqlToAi`; connection pools are naturally per login.
- Metadata and rule providers: a dedicated endpoint (`Server` set) keeps its own credentials.
  The fallback (empty `Server`) uses the primary endpoint with the login of the target's
  effective level. Rule cache keys stay as they are (owner, endpoint, source database, table).
- Error messages for connection failures name `SqlToAi:Servers:<alias>` and the login
  settings path, never user names, passwords or raw provider messages.

## Settings migration at startup

Runs in `UserConfiguration.Load` on the base file `%LOCALAPPDATA%\SqlToAi\appsettings.json`
before the configuration is built.

- Parse with `JsonNode` (allow comments and trailing commas). Preserve unknown keys and the
  order of existing keys where possible.
- Steps:
  1. Remove `Servers.<alias>.UserId`, `.Password`, `.IntegratedSecurity` and the `Databases`
     section. Old grants are not converted into logins, because the old single login usually
     sees more databases than were granted; widening access is not acceptable.
  2. Add every missing option with its default. Source of truth for structure and defaults is
     the shipped template (`appsettings.json`, embed it as a resource). The template's
     `Servers.primary` object is the schema applied to each configured alias; it does not
     add a `primary` alias to files that use other aliases. A file without any server gets
     no server added (validation then reports it as today).
- Only when the content changed: write a backup `appsettings.json.bak-<yyyyMMddHHmmss>`
  next to the file, then replace the file atomically (temp file + replace). Comments are lost;
  the backup keeps them.
- Report on stderr and in the application log: backup path, removed keys and, for removed
  grants, the list of `alias/database` entries and levels, with a hint to create per-level
  SQL logins. Never print passwords.
- Idempotent: a migrated file needs no further change.
- The environment-specific file and environment variables are not rewritten. Removed keys
  found there (`Databases`, `Servers:<alias>:UserId|Password|IntegratedSecurity`) are rejected
  like today's obsolete sections, with guidance. The legacy top-level sections `SqlServer`,
  `MetadataProvider`, `AnonymizationRules` stay rejected.
- Write failures (read-only file, permissions) stop startup with exit code 1 and a stderr
  diagnostic, like other settings errors.
- `docs/configuration.md` currently states that startup never rewrites settings; replace
  that with the migration behaviour.

## Template, demo profile and tooling

- `src/SqlToAi/appsettings.json` contains every option of every options class with its
  default (also `ExcludedDatabases`, logins, discovery, all limits and logging fields).
  Keep option defaults and template identical; add a test that binds the template and
  compares it to `new SqlToAiOptions()` defaults so they cannot drift.
- `demo-profile.json`: `Servers.test.Logins.ReadWrite` with the demo login `Agent` /
  `Agent!`, no `Databases` section.
- `scripts/smoke-package.ps1` (writes `Databases.*` and server credentials) and
  `tests/SqlToAi.StartupHarness` (reads `Servers["test"].Password`) follow the new model.
- `README.md`, `SETUP.md`, `docs/configuration.md`, `docs/security.md`, `docs/tools.md`,
  `docs/architecture.md`, `docs/development.md`, `docs/exploration.md`, `sql-scripts/README.md`:
  replace grant lists with per-level logins; add a short SQL example for creating a level
  login and mapping it to a database (`CREATE LOGIN`, `CREATE USER ... FOR LOGIN`,
  `ALTER ROLE db_datareader ADD MEMBER`), and the recommended role per level
  (read levels: `db_datareader`, `VIEW DEFINITION`, `SHOWPLAN`; write levels additionally
  `db_datawriter`; `SchemaOnly`: `VIEW DEFINITION` only).

## Tests

- Options: binding of global and server logins, inheritance, `Enabled=false` override,
  validation (SQL auth without password, unknown level keys).
- Catalog: level precedence over discovered sets, exclusion, unconfigured server = none,
  partial and total login failures, cancellation, TTL and invalidation, sysadmin warning,
  case-insensitive names.
- Connection factory: connection string uses the level's login; `None`/unconfigured fails.
- Services: guards, anonymization and connection use the same level (extend the existing
  target-isolation fixtures).
- Migration: old file -> new file (credentials and grants removed, defaults added, unknown
  keys kept, backup written, report text without secrets), idempotency, file without
  servers, other alias names, write failure, env-file rejection.
- Integration fixture: build the catalog from the demo login (`Agent` sees `DemoDB`); tests
  that need another level for `DemoDB` use a catalog test seam instead of extra SQL logins.
