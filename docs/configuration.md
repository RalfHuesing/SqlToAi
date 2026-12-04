# Configuration

The required settings file is `%LOCALAPPDATA%\SqlToAi\appsettings.json`, resolved from Windows Local Application Data independently of the installation and working directories. The JSON settings use the `SqlToAi` section. Create the file manually from the [shipped template](../src/SqlToAi/appsettings.json); [option classes](../src/SqlToAi/Configuration/SqlToAiOptions.cs) define binding defaults. The conservative template contains no level logins or working credentials. The separate [fictional DemoDB example](../src/SqlToAi/demo-profile.json) deliberately configures a `ReadWrite` login and includes throwaway local credentials. Its filename is outside the automatic `appsettings.{Environment}.json` pattern. Copy its selected values into the user file only for a local demo database.

## Loading and credentials

Configuration loads from the user directory, in this order: required `appsettings.json`, optional `appsettings.{DOTNET_ENVIRONMENT}.json` (default environment: `Production`), then environment variables. An environment-specific file or environment variables cannot replace the required base file. Overrides apply only in memory; startup never persists credentials or other overrides. Restart after changes. Double underscores address nested keys:

```powershell
$env:SqlToAi__Servers__primary__Server = 'localhost\SQLEXPRESS'
$env:SqlToAi__Logins__ReadOnly__UserId = 'SqlToAiReadOnly'
$env:SqlToAi__Logins__ReadOnly__Password = '<password>'
```

Selected connection fields, metadata queries, token delimiters and logging paths support `%VARIABLE%` expansion. There is no special `SQLTOAI_CONNECTION_STRING` override. Use per-field environment overrides such as `SqlToAi__Servers__<alias>__Server`, `SqlToAi__Logins__<level>__UserId`, `SqlToAi__Logins__<level>__Password` and `SqlToAi__Logins__<level>__IntegratedSecurity`, or the per-server form `SqlToAi__Servers__<alias>__Logins__<level>__UserId`; double underscores address nested JSON fields. Credentials belong to the level logins, not to the server entry (`Servers.<alias>.UserId`, `Password` and `IntegratedSecurity` are migrated out of the base file and rejected in the environment file and in environment variables, see [settings migration](#settings-migration)). A login with `IntegratedSecurity=true` uses the process identity; otherwise both `UserId` and `Password` are required. Keep credentials outside version control, for example through `SqlToAi__Logins__ReadWrite__Password`.

Database targets are selected by qualified tool arguments (`<alias>/<database>`). SQL connections require encryption and validate the server certificate by default. Settings that omit the trust options validate certificates; the settings migration adds them as `false`. For a deliberate local/self-signed development exception, set the server's `TrustServerCertificate` to `true`. This skips validation of the presented server certificate while encryption remains required. Set it only for the intended endpoint, then restart the server. For example, the primary server option can be set with `$env:SqlToAi__Servers__primary__TrustServerCertificate = 'true'`; dedicated secondary endpoints use `SqlToAi__Servers__<alias>__MetadataProvider__TrustServerCertificate` or `SqlToAi__Servers__<alias>__AnonymizationRules__TrustServerCertificate`. See [security limits](security.md#boundaries-and-data-exposure).

Obsolete top-level sections (`SqlServer`, `MetadataProvider`, `AnonymizationRules`) are strictly rejected. Environment-variable paths under `SqlToAi` are normalized from double underscores or colons and rejected only when they name one of those exact legacy sections or a descendant, with exit code `1` and actionable stderr guidance.

The removed keys `Databases` and `Servers.<alias>.UserId|Password|IntegratedSecurity` are migrated in the base file, but rejected with the same exit code and guidance in the active environment file and in environment variables (`SqlToAi__Databases__...`, `SqlToAi__Servers__<alias>__Password`). Level keys under `Logins` and `Servers.<alias>.Logins` must be `SchemaOnly`, `ReadOnlyAnonymized`, `ReadOnly`, `ReadWriteAnonymized` or `ReadWrite` (case-insensitive); any other key is a startup error in every source. `Logins`, `Servers.<alias>.Logins` and every level entry below them must be JSON objects: a scalar, `null` or array in their place (for example `"ReadOnly": "x"`) is a startup error in the base file and the environment file, and so is an environment variable that sets one of these paths itself (`SqlToAi__Logins__ReadOnly`) instead of a field below it (`SqlToAi__Logins__ReadOnly__UserId`). Otherwise the configuration binder would ignore the entry and leave the level unconfigured without a hint.

Settings files may start with a UTF-8 byte order mark, as written by Notepad and Windows PowerShell 5.1; it is ignored when reading. A migration writes the file without it and keeps the original bytes in the backup.

Each JSON source is inspected before merging, using the configuration provider's
colon-delimited paths, including flattened JSON keys. Every effective `SqlToAi` and
`Servers` occurrence is checked for obsolete sections and exact or case-only duplicate aliases.
The same alias may still be overridden across the base file, active environment
file and process environment. Effective options are validated after expansion and
SQL-file resolution, including direct options and the separately bound DI options.
This validation requires configured server addresses, complete level logins (`UserId` together with `Password` unless `IntegratedSecurity` is set), positive
schema-batch limits, a positive `Discovery.CommandTimeoutSeconds`, a non-negative `Discovery.CacheTtlSeconds` and positive retention counts for enabled file sinks.

The general local integration-test fixture has a separate, checked-in test-only trust overlay for the existing self-signed test server. It does not change the demo profile, application defaults, user configuration, or the isolated TLS-default cases. See [development test setup](development.md#build-and-test).

## Settings reference

| Section | Fields and behavior |
| --- | --- |
| `Servers.<alias>` | One or more named servers. Valid aliases match `^[A-Za-z][A-Za-z0-9_-]*$`. Per-server: `Server`, `TrustServerCertificate` (false), `ConnectTimeoutSeconds` (30), `ExcludeSystemDatabases` (true: excludes `master`, `model`, `msdb` and `tempdb`, compared case-insensitively), `ExcludedDatabases` (additional glob patterns on raw database names, empty by default; `[]` means no additional exclusions and never re-enables a system database), `Logins` (per-level overrides of the global `Logins`), plus optional server-scoped `MetadataProvider` (disabled by default) and `AnonymizationRules` (disabled by default; `CacheTtlSeconds` 30 for the cached rule set) with their own dedicated connection fields. |
| `Logins` | One entry per access level: `SchemaOnly`, `ReadOnlyAnonymized`, `ReadOnly`, `ReadWriteAnonymized`, `ReadWrite`. Each entry has `UserId`, `Password`, `IntegratedSecurity`, `Enabled` (true) and `AllowServerAdmin` (false). An entry is configured when it is enabled and has a `UserId` or `IntegratedSecurity`; an unconfigured level grants nothing. `Servers.<alias>.Logins` uses the same shape. The effective entry of a level on a server is chosen in this order: a server entry that is configured (enabled, with `UserId` or `IntegratedSecurity`) replaces the global entry completely; otherwise a server entry with `Enabled=false` turns the level off for that server; otherwise the global entry applies. An entry that is neither configured nor disabled inherits, whatever else it contains. The shipped template lists only `AllowServerAdmin: false` in the server entries, which therefore inherits. `AllowServerAdmin` belongs to the effective entry like the other fields: a login that is a `sysadmin` or holds `CONTROL SERVER` bypasses database permissions, so the level is rejected unless the effective entry sets `AllowServerAdmin` to `true`, which logs a warning once per server and level. An inheriting server entry therefore uses the global flag and can neither raise nor lower it (`AllowServerAdmin: true` on a server entry without credentials has no effect); a server entry with its own credentials needs its own flag, and the global flag is not inherited. The databases a level reaches are discovered from SQL Server, see [access policy](security.md#database-access). |
| `Discovery` | `CacheTtlSeconds` (60, not negative): how long the discovered databases of one server are cached; `0` disables caching. A snapshot that contains failed logins is cached for at most 10 seconds, or for the configured value when that is shorter. `CommandTimeoutSeconds` (30, must be greater than zero): command timeout of the `HAS_DBACCESS` discovery query of each login. `sql_refresh` clears the cache earlier. |
| `Anonymizer` | `Enabled` (true), `DefaultMode` (`ScramblePattern` or `Hash`), `Tokenization.Enabled` (false), `Tokenization.Prefix` / `Suffix` (both `§§§`) |
| `QueryExecution` | `DefaultRowLimit` (100), `MaxRowLimit` (1000), `CommandTimeoutSeconds` (30), `MaxScriptFileSizeBytes` (10485760 = 10 MiB), `Export.DefaultRowLimit` (10000), `Export.MaxRowLimit` (50000), `Export.CommandTimeoutSeconds` (120), `Export.DefaultFormat` (csv) |
| `SchemaBatch` | `MaxInputCount` (10), `MaxResponseBytes` (65536 UTF-8 bytes); both must be greater than zero |
| `ExplainQuery` | `MaxShowplanXmlBytes` (2097152 = 2 MiB), `MaxOperators` (100), `MaxDepth` (16), `MaxResponseBytes` (65536 = 64 KiB); all limits must be greater than zero |
| `Logging` | `Directory` (`log`), `AppLog`, and `ErrorLog` settings; see below |

`QueryExecution.CommandTimeoutSeconds` applies to query and script execution, query validation, query comparison (schema, counts and differences), and performance warmup/measured runs; data export execution uses dedicated `QueryExecution.Export.CommandTimeoutSeconds` (120 seconds default). Their session `SET` and transaction-integrity commands use the same timeout. The value is per command; `0` leaves ordinary commands unlimited. Metadata and anonymization-rule queries retain their separate provider timeout settings.

Query, script, and data export execution, validation, comparison, and performance measurement use cancellation independent of the request for session cleanup and rollback. Each cleanup operation uses the configured positive timeout, or the existing 30-second option default when `0` is configured; `ROWCOUNT`/`NOEXEC` reset commands also receive that command timeout. Cleanup durations are capped at the timer API maximum, rounded down to whole seconds (derived from `uint.MaxValue - 1` milliseconds); ordinary command timeouts are not capped. Transaction-integrity rejection uses the same independent rollback cancellation. Rollback cancellation is cooperative: the current Windows SqlClient provider executes rollback synchronously and cannot guarantee a wall-clock limit. Cleanup is always awaited; an expired cleanup token is checked again when the operation finishes.

Row limits constrain returned rows; they do not bound SQL Server's query cost or row scans. Command and connection timeouts are separate.

### Schema batch limits

The `sql_get_schema` batch service counts normalized non-empty input entries before
deduplication. `SchemaBatch.MaxInputCount` rejects excessive selections before
database/schema work. `MaxResponseBytes` bounds the exact serialized JSON response
text, including the envelope, all input names, status fields, complete catalog
errors, omission reasons and JSON escaping. The service reserves omission metadata
for every input before opening a connection; if that metadata cannot fit, it rejects
the request. Non-positive limits fail configuration loading with a settings-path
diagnostic.

Schemas and errors remain whole. When the next complete entry would exceed the
response budget, that input and all remaining inputs receive `not_returned` with
`reason=response_limit`; earlier results remain available. Duplicate names retain
their own entries and consume response space even when their schema fetch is reused.
These options apply only to batch composition; scalar schema responses and
filesystem exports retain their existing limits and behavior. Batch mode is selected
by a supplied `object_names` array through MCP or the [CLI](development.md#manual-tool-calls);
absent/null arrays preserve scalar lookup.

### Explain query limits

The `sql_explain_query` diagnostic tool bounds memory and response volume:
`ExplainQuery.MaxShowplanXmlBytes` limits the raw showplan XML text size read
from SQL Server before parsing; exceeding this limit aborts reading with
`SQL-AI-0102`. `MaxOperators` bounds the maximum number of operator nodes,
`MaxDepth` bounds operator tree depth, and `MaxResponseBytes` caps the serialized
JSON response text. Nodes beyond the operator and depth limits are dropped in
breadth-first order with omitted child counts on visible parents, and further
nodes are dropped in reverse breadth-first order if serialized output still
exceeds the response byte limit. All limits must be greater than zero.

## Manual setup and updates

Create `%LOCALAPPDATA%\SqlToAi\` yourself, copy the supplied conservative template there as `appsettings.json`, and edit the server, the level logins and the exclusions deliberately before restarting. The main template configures no level login and therefore grants no database access. The separate DemoDB example is an opt-in local test profile: it includes fictional throwaway credentials and configures a `ReadWrite` login for the `test` server. It keeps certificate validation enabled by default. If the local SQL Server uses a self-signed certificate, deliberately set `Servers.<alias>.TrustServerCertificate` to `true` in the user settings or process environment; this keeps encryption enabled but skips certificate identity validation. This setting applies only to that server alias. Independently configured secondary metadata and rule endpoints need their own `TrustServerCertificate` setting. Copy the profile's values only when intentionally using that local demo database. Its filename is not matched by automatic environment-file loading. This setup is required for the default MCP server, explicit `server`, `query`, `export-schema`, and exploration scenario execution. Exploration listing and argument usage remain available without configuration.

If the base file is absent, startup exits with code `1` before services, MCP transport or database work. It writes a direct stderr diagnostic containing the reason, absolute expected settings path, and manual template setup/restart guidance. Stdout contains no diagnostic text. Invalid or unreadable settings also produce a direct stderr diagnostic independently of file logging. Client display of stderr depends on the client.

Startup never creates the settings file and never imports installation files. Executable-adjacent files are left untouched and are never a fallback. Manually create, relocate and adapt your settings at the user path. Upgrades to named servers require manually updating obsolete `SqlServer`, `MetadataProvider` and `AnonymizationRules` to the new `Servers.<alias>` schema; obsolete top-level sections or variables trigger a fatal exit code `1`, also in the base file.

## Settings migration

Startup migrates the existing base file `%LOCALAPPDATA%\SqlToAi\appsettings.json` to the current settings model. The environment-specific file and environment variables are never rewritten.

- Removed: `Databases` (including its grant lists) and `Servers.<alias>.UserId`, `Password`, `IntegratedSecurity` and the old `_CredentialsHint`. Grants are not converted into logins, because the former server login usually reached more databases than were granted. Create one SQL login per access level and configure it under `Logins` or `Servers.<alias>.Logins`; see [security](security.md).
- Added: every option that is missing, with its default. The shipped template is the single source of structure and defaults; its `Servers.primary` object is the schema applied to each configured alias. No alias is added, and a file without servers gets none (validation then reports it). `ExcludeSystemDatabases` is added as `true` and `ExcludedDatabases` as an empty list. The `Servers.<alias>.Logins` entries contain only `AllowServerAdmin: false`, which keeps meaning "inherit the global login" (see the inheritance rule in the settings reference).
- Converted: files written by an earlier version of this migration list `master`, `model`, `msdb` and `tempdb` in `ExcludedDatabases`. Because configuration arrays merge by index, an override such as `["a"]` in the environment file would have replaced only the first entry and exposed the other system databases. A list that equals exactly these four names (case-insensitive, any order) is therefore reset to `[]`, and `ExcludeSystemDatabases` takes over. Lists with other content, and lists next to an explicit `ExcludeSystemDatabases`, are kept.
- Preserved: existing values, unknown keys and key order. Added options are appended.
- Only a base file that loads with the migrated content is rewritten; invalid settings are reported without a rewrite. Comments and formatting are not preserved in the new file. Before replacing it, the previous file is saved next to it as `appsettings.json.bak-<yyyyMMddHHmmss>`, and the replacement is atomic (temporary file and replace). Concurrent starts are serialized, so only one writes.
- Backup: the backup is a byte-for-byte copy of the previous file and therefore contains the previous credentials (`UserId`, `Password`) in plain text. Delete it once the level logins are configured; treat it as sensitive until then. The migration report says so.
- Reporting: backup path, removed keys, converted keys and the removed grants (`alias/database` per level) are written to stderr and to the application log, with a hint about per-level logins. Values such as passwords are never printed.
- Idempotent: a migrated or already complete file is not touched and no backup is written.
- Failure: if the backup or replacement cannot be written (for example a read-only file or a full disk), startup stops with exit code `1` and a stderr diagnostic; the settings file is left unchanged and a partially written backup or temporary file is removed. A read-only file that needs migration therefore blocks startup until it is writable or migrated manually.
- Limits: keys repeated with different case cannot be migrated and fail startup with guidance. Keys that use `:` as a path delimiter inside the `SqlToAi` section (for example `"SqlToAi:Servers"`) fail startup only when the file needs a migration, because the appended keys could collide with them; a file that needs no change starts normally. Write the section as nested objects.

## Metadata enrichment

Without custom queries, schema lookup reads SQL Server's `MS_Description` extended properties. Custom descriptions use `@TableName`:

```json
{
  "TableMetadataQuery": "SELECT Description FROM dbo.TableDocs WHERE TableName = @TableName",
  "ColumnMetadataQuery": "SELECT ColumnName, Description FROM dbo.ColumnDocs WHERE TableName = @TableName"
}
```

These are `MetadataProvider` fields configured per server under `Servers.<alias>.MetadataProvider`. A value ending in `.sql` is loaded from a file after environment expansion; relative paths resolve from `%LOCALAPPDATA%\SqlToAi\`, and explicit absolute paths remain absolute. Missing files fail configuration loading with the resolved path on stderr. Inline SQL is used directly. This base applies to the server, CLI, schema export and exploration, independently of installation directory and CWD. User-selected SQL script input and schema-export output retain their CWD semantics. Table and column lookups run in parallel. A non-empty secondary `Server` selects separate credentials and requires `Database`; an empty server uses the primary endpoint with the login of the access level of the current operation, with a configured secondary `Database` overriding the target database. The central rule provider uses the same connection fallback. If an optional lookup cannot connect or query, table descriptions remain missing and column descriptions remain empty; the enclosing schema result still succeeds. Rule loading returns an empty rule set, so default masking remains active. Provider failures are logged with the relevant `SqlToAi:Servers:<alias>:MetadataProvider` or `SqlToAi:Servers:<alias>:AnonymizationRules` path and a safe failure category, without exception details, credentials or connection strings. A configured dedicated endpoint is not retried through the primary server. Rule semantics are in [security.md](security.md#central-anonymization-rules).

Enrichment and rule lookups are owner-scoped: each configured server alias owns its provider settings, a disabled provider makes no connection, and rule caches are partitioned by policy owner (canonical alias) and effective source (endpoint, actual source database including the per-target fallback and the rules table name). Aliases remain distinct owners even when they share one endpoint, and rule database patterns match the raw target database inside that owner's context. Shared dedicated sources work only when every owner explicitly configures them; a primary-endpoint fallback never reuses rules cached for another target database. A rule set stays cached for `AnonymizationRules.CacheTtlSeconds` (default 30). The `sql_refresh` tool drops it earlier so rule table changes apply on the next call, and it also drops the database discovery snapshots; it does not reload `appsettings.json`, which still requires a restart.

## Logs

Serilog writes to `%LOCALAPPDATA%\SqlToAi\log\app\` and `%LOCALAPPDATA%\SqlToAi\log\error\`. `Logging.Directory` changes the log root: relative paths resolve from the user configuration directory, while absolute paths remain absolute. Logging paths support `%VARIABLE%` expansion. Each sink supports `Enabled`, `Level`, `RollingInterval` and `RetainedFileCount`. Defaults are daily rotation, Information/30 files for the application sink and Warning/90 files for the error sink. File counts are not a guarantee of retention in days. Files open on the first matching log event, so a quiet startup may create directories without log files.

When a file sink is enabled, its `RetainedFileCount` must be greater than zero. Invalid values stop startup with exit code `1` and a direct stderr diagnostic naming the setting and settings file, with instructions to correct the value manually and restart. A disabled sink does not validate or use its retention count.

The user root must be writable, including when file logging is disabled. Startup checks it without changing settings. Active Serilog destinations are checked before use. Root/directory failures return exit `1` with a direct stderr diagnostic naming the affected path and permission guidance; Serilog's later sink errors also go directly to stderr. These diagnostics do not depend on a working file logger, and stdout remains reserved for MCP or requested CLI data. No installation-directory writes are needed.
