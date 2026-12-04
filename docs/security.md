# Security behavior and limits

SqlToAi applies application-level access checks and query guards. SQL Server permissions remain the security boundary. Use a dedicated login with only the database and object permissions required for the intended work.

## Reporting security issues

See the root [security policy](../SECURITY.md) for the current reporting route and
its availability. Do not include credentials, connection strings, customer data,
database names, raw logs, or unredacted query/result content in public reports.

## Database access

SQL Server decides which databases SqlToAi can reach. Each access level has its own SQL login, configured globally under `SqlToAi:Logins.<level>` and overridable per server under `Servers.<alias>.Logins.<level>` (see [configuration.md](configuration.md#settings-reference)). SqlToAi never lists databases in its own settings; it asks each configured login which databases it can access (`HAS_DBACCESS`) and derives the effective level of a database from the answers. A level without a configured login grants nothing.

| Level | Behavior |
| --- | --- |
| `SchemaOnly` | Schema discovery, environment context and query validation; data execution, comparison and performance measurement blocked |
| `ReadOnlyAnonymized` | Read queries with string masking when the anonymizer is enabled |
| `ReadOnly` | Read queries with raw results |
| `ReadWriteAnonymized` | Read/write query and script execution with string masking when the anonymizer is enabled |
| `ReadWrite` | Query/script execution can persist changes |
| `None` | Access blocked; default for every database that no configured login can access |

When several level logins can access the same database, the more restrictive level applies: `SchemaOnly` takes precedence, then `ReadOnlyAnonymized` (including a conflict between `ReadOnly` and `ReadWriteAnonymized`), then `ReadOnly`, then `ReadWriteAnonymized`, then `ReadWrite`. This preserves read-only and masking restrictions when one database is reachable through several logins. Grant each login only the databases its level is meant for, and give the levels separate databases: a database that two level logins reach is limited to the more restrictive level, so the broader login never gets to use it.

An operation resolves the access of its target once and uses two values from it. The policy level drives the query guards, the write permission and the anonymization decision. The login level selects the login of every connection of the operation, including the lookups of central rules and metadata. Both are the same level, except when `ReadOnly` and `ReadWriteAnonymized` reach one database: the policy level is then `ReadOnlyAnonymized`, which has no login of its own, so the operation connects with the `ReadOnly` login and SqlToAi masks the results. The login level is always one of the levels whose login reaches the database. No other login is ever substituted: a level without a configured login is an error, not a fallback to a broader login. Operations that run several checks (comparison, scripts) abort when the level changes between them, and a schema export uses one resolved access for all of its objects.

Discovery runs once per server alias and is cached for `Discovery.CacheTtlSeconds` (default 60 seconds). `sql_refresh` drops the cache immediately (see [tools.md](tools.md#cache-refresh)); restart the server after changing logins in the settings file. Discovery fails closed:

- A level whose login cannot connect or query contributes no databases until it succeeds again. The failure is logged with the login's settings path and a safe failure category, never with credentials.
- A database that a failed level could have restricted further is denied rather than granted at a broader level. A failed level that is less restrictive than the granted outcome cannot change it and does not deny.
- A denial that a failed level may explain is an error, not the generic "blocked by security policies" message. It names the level, the server and the settings path of the login (for example `SqlToAi:Servers:<alias>:Logins:ReadOnly`) and a safe failure category, never a user name or password. A database that the server excludes, or that no working login reaches while all levels work, is still denied without this error.
- Database listing returns an error only when every configured login of the server failed, so a connection problem is not reported as an empty server. Partial failures list what the working logins reach and add a note that the list may be incomplete (see [tools.md](tools.md#database-lists-and-notes)). A server without any configured login returns an empty list with a note that names the settings to configure.
- A snapshot that contains failures is cached for at most 10 seconds, or for `Discovery.CacheTtlSeconds` when that is shorter, so a transient failure heals without `sql_refresh`.

The discovery query of each login has its own command timeout, `Discovery.CommandTimeoutSeconds` (default 30 seconds), so a blocked catalog cannot stall every tool call. A timeout counts as a failure of that level.

Two server-scoped settings override what the logins can reach. `Servers.<alias>.ExcludeSystemDatabases` (default `true`) excludes `master`, `model`, `msdb` and `tempdb`, because SQL Server grants them to every login through `guest`. `Servers.<alias>.ExcludedDatabases` holds additional glob patterns that match the raw database name; the default is an empty list, and neither an empty list nor a list from another settings source re-enables a system database. The system databases are a separate switch instead of a default list because configuration arrays merge by index across the base file, the environment file and environment variables, so a shorter override such as `["a"]` would otherwise drop all but its own entries from a pre-filled list. Names are compared case-insensitively and independent of the culture of the host. A pattern whose evaluation exceeds the regex time limit counts as a match, so the database stays hidden.

A login that is a member of the `sysadmin` server role or holds `CONTROL SERVER` can access every database whatever permissions were granted for its level, so it cannot represent a restricted level. Such a level is treated as failed: it grants nothing, fails closed like any other failed level and reports an error that names the settings path of the login (no user name). The warning is logged once per server and level. Use dedicated logins with limited permissions. Only when the effective login entry sets `AllowServerAdmin` to `true` is the login accepted; SqlToAi then logs a warning once per server and level for the lifetime of the process. `AllowServerAdmin` belongs to the effective entry, like the other login fields: the global entry applies when the server has no login of its own for that level (see [configuration.md](configuration.md#settings-reference)).

The shipped main template configures no logins, so every database is denied until an administrator configures at least one level deliberately. The separate fictional DemoDB example configures a `ReadWrite` login for the `test` server and is never loaded by the host automatically. Database discovery returns permitted databases only. Index suggestions, environment context (`sql_get_environment`), and estimated query plan diagnosis (`sql_explain_query`) also accept `SchemaOnly`, since they do not execute workload queries or return table rows. The `SchemaOnly` login needs `VIEW DEFINITION` and, for `sql_explain_query` and query validation, the matching `SHOWPLAN` or `SELECT` permissions; without them those calls fail at SQL Server.

## Query guards and transactions

Service entries resolve qualified targets before safety validation. `QuerySafetyValidator` checks query text on that resolved context, rejects `USE` switches, verifies database access, applies access-level restrictions, invokes `ReadOnlyGuard` and enforces the single-statement boundary. The guard uses ScriptDom's `TSql150Parser`, AST fragments and token checks. It rejects mutating statements including DML, DDL, `EXEC` and `SELECT ... INTO`; it is not a regular-expression-only filter.

Query execution and validation resolve one immutable target from the caller's qualified `alias/database` argument at the service entry. A malformed, unqualified or unknown target fails with `SQL-AI-0001` before any validation stage or connection; a validly formed target that no configured login can access, or that the owning server's exclusions deny, fails with `SQL-AI-0104` before any target connection. The resolved context then drives the guard checks, the primary connection, central-rule lookups, token issuance/resolution and error/log labels, and the raw database name alone reaches SqlClient. Script execution (`sql_execute_file`) resolves the same qualified target exactly once at its service entry, including the empty-script case, and carries the identical immutable context through every preflight batch check, the connection and each batch execution; batches cannot change the selected target. The report's database field and error/log labels use the canonical qualified target.

Schema exports resolve one target at their entry, including empty exports, and
reuse it for discovery, selected objects, trigger definitions and all rendered
sections. Access checks still run before each schema operation opens a connection.
Benchmarks carry one target through comparison and both measurements, whose
existing safety checks and rollback behavior remain in effect. Standalone schema,
comparison and measurement calls resolve their own target and use the same
context-based implementations. Export overviews and benchmark database fields
identify the canonical qualified target; SQL/DDL identifiers remain unchanged.

`sql_execute_query` rolls back in read-only modes and commits in `ReadWrite` and
`ReadWriteAnonymized`. Single-query calls support leading `DECLARE` statements
followed by one main query; multiple main statements fail with `SQL-AI-0101`.
Both write-capable levels bypass mutation checks but retain `USE` and single-query
restrictions.

`sql_explain_query` is permitted on all access levels except `None`, including `SchemaOnly`, `ReadOnlyAnonymized`, `ReadOnly`, `ReadWriteAnonymized`, and `ReadWrite`. `ReadOnlyGuard` is enforced at all levels, including `ReadWrite` and `ReadWriteAnonymized`; mutating statements (`INSERT`, `UPDATE`, `DELETE`, `MERGE`, `SELECT INTO`, `EXEC`, DDL) are rejected with `SQL-AI-0107`. Caller controls (`SET`, `BEGIN TRAN`, `USE`) fail with `SQL-AI-0104`; multiple main statements fail with `SQL-AI-0101`; syntax errors fail with `SQL-AI-0102`. All rejections happen before opening any database connection. Estimates derive from table statistics; this is not anonymization, and tokens in literals are not resolved. Object identities are limited to names needed for diagnosis (nodes and warnings). The plan can name objects in other databases that the query references; the SQL Server login stays the boundary for cross-database references.

`sql_export_data` enforces strict read-only queries across all access levels, including `ReadWrite` and `ReadWriteAnonymized`. Mutating statements (`INSERT`, `UPDATE`, `DELETE`, `MERGE`, DDL) are rejected with `SQL-AI-0107`. `SchemaOnly` databases and queries that return no result set are rejected with `SQL-AI-0107`. The executed transaction is always rolled back; changes are never committed. Results are streamed row-by-row into a temporary file (`.<guid>.tmp`) in the destination directory and atomically renamed on completion; on error, timeout, or cancellation, the temporary file is deleted immediately and no partial file is retained.

`sql_execute_file` supports multiple statements and `GO` batches. Protected read-only
modes always roll back. In `ReadWrite` and `ReadWriteAnonymized`,
`use_transaction=true` selects one server-managed transaction; `false` permits
per-batch autocommit, so earlier changes can remain after a later failure. Before
any batch runs in a server-managed transaction, AST preflight rejects explicit
`BEGIN`, `COMMIT`, `ROLLBACK`, `SAVE TRANSACTION` and `SET IMPLICIT_TRANSACTIONS`,
including nested statements. Comments and string literals do not trigger
rejection. Unparseable batches fail before execution. Write-capable autocommit
modes still permit caller transaction control.

`sql_execute_query` applies the same preflight on `ReadOnlyAnonymized` and
`ReadOnly`: caller `BEGIN`, `COMMIT`, `ROLLBACK`, `SAVE TRANSACTION` and
`SET IMPLICIT_TRANSACTIONS` fail with `SQL-AI-0104` before a connection opens,
instead of being noticed only by the post-execution transaction-count check, which
stays in place. Write levels keep their behavior for single queries.
`sql_export_data` applies it on every level because it always rolls back.

Atomicity requires all executed code to preserve the server-managed transaction.
Procedures, dynamic SQL and triggers can contain transaction control that
caller-text analysis cannot inspect; these remain supported in write-capable
modes, with no atomicity guarantee for such code. The post-execution
transaction-count check detects some state changes but cannot undo an earlier
commit or guarantee detection when the count is restored. SQL Server permissions
remain essential.

Validation uses SQL Server `NOEXEC` and rollback. A separate AST preflight rejects caller `SET NOEXEC`, `SET PARSEONLY` and `SET FMTONLY` (ON or OFF), including nested statements, before opening its validation connection. Unparseable input fails with `SQL-AI-0102`; prohibited controls fail with `SQL-AI-0104`. Ordinary SELECT and access-permitted DML validation remain supported. Comparison and performance services also roll back. Rollback does not prevent expensive queries, locks, information disclosure or every external side effect; it does not replace SQL permissions.

Query and script execution, validation, comparison, performance measurement, and transaction-integrity rejection attempt cleanup with cancellation independent of the caller. Reset commands have a command timeout; rollback cancellation depends on provider support and does not guarantee a wall-clock limit. Cleanup failures are logged without replacing an existing operation error or caller cancellation. A cleanup failure after otherwise successful work remains a failure. See [cleanup timeout behavior](configuration.md#settings-reference).

## String masking and tokenization

Query, script, data export, comparison and benchmark result masking applies to `ReadOnlyAnonymized` and
`ReadWriteAnonymized` with `Anonymizer.Enabled=true`, except columns excluded by a
matching central rule. Exclusion matching uses the reader's resolved base schema,
table and column; output aliases do not change the source-column decision. An
expression that contains a column reference and has an incomplete origin stays
masked by default. A successfully parsed statement with no ScriptDom
`ColumnReferenceExpression` or `SelectStarExpression` is returned unchanged; a
`FROM` table alone is not a column reference. Parse failures retain default
masking. Disabling this switch exposes raw values even at those access levels.
Empty strings and non-string values remain unchanged.

| Mode | Transformation | Limits |
| --- | --- | --- |
| `ScramblePattern` | Deterministic pseudo-random replacement of ASCII uppercase/lowercase letters and digits; preserves length and other characters | Reveals patterns; non-ASCII letters and punctuation remain; distinct inputs can collide |
| `Hash` | Unsalted SHA-256 as lowercase hexadecimal | Reveals equality; predictable inputs can be guessed by hashing candidates |
| Tokenization | Process-local mapping, e.g. `§§§T1§§§` | Reversible in server memory; reveals equality; mappings disappear after restart |

`Tokenization.Enabled=true` with non-empty delimiters replaces masking for
protected strings at both anonymized access levels. It follows the same
source-origin exclusion decision: an expression that contains a column reference
and has an incomplete origin stays masked by default; a successfully parsed
statement with no column reference, as defined above, is returned unchanged.
Parse failures retain default masking. The query-execution resolver uses
ScriptDom syntax to substitute known complete tokens inside single-quoted value
literals, escaping quotes, and does so only for the resolved target's own token
scope. It preserves tokens in comments and identifiers, including single-quoted
column aliases, escaped identifier delimiters and nested block comments, as well
as unknown tokens. Unparseable input remains unchanged. Tokens can be reused with
`=`, `IN` or `LIKE`; token fragments do not preserve the original value
relationship. Unknown tokens are ordinary literal text and can match real stored
text. `sql_execute_file` resolves tokens per batch with the same resolver and
target scope; the report keeps the original text. Comparison, benchmark,
performance and validation inputs do not resolve tokens. Do not assume
substitution for parameter values or every analysis tool.

`sql_compare_queries` and the comparison embedded in `sql_benchmark_optimization`
mask difference samples with the same origin analysis, exclusion rules and
tokenization as query results. Because the `EXCEPT` queries carry no resolvable
origins, each direction uses the source-column origins of its own source query;
unknown origins stay masked. The result reports `was_anonymized` and
`anonymized_columns`.

Error messages follow one policy: on both anonymized levels, `SQL-AI-0102`
messages are generic and carry only the SQL Server error number, because server
text can quote data values. Non-anonymized levels return the raw message. This
covers validation, execution, script, export, comparison, benchmark and
performance measurement.

The context-aware token paths scope token storage, issuance and resolution by the canonical server alias plus the exact raw database name, compared ordinally. Identical plaintext in different targets yields different tokens that cannot be resolved through the other target. Every token text has exactly one immutable owner scope for the process lifetime, covering minted and explicitly stored tokens: an explicit store that tries to bind a token owned by one target to another fails instead of rebinding, and minted identifiers never reuse a text reserved by a store, so token IDs cannot collide across scopes. A foreign or unknown token stays literal SQL text. Within one target, the same plaintext reuses the same token and re-storing overwrites the remembered value.

`sql_get_schema` labels columns `No`, `Yes` or `Yes (searchable)` as guidance for
both anonymized access levels. Query results include a notice identifying masked
columns where their source is known. Labels and notices do not establish that all
outputs are sanitized.

Direct catalog queries through `sql_execute_query` or `sql_execute_file` use the same result-masking rules as other query results; returned catalog strings may be altered. Schema and trigger definition tools return raw schema/DDL text, as described below.

## Central anonymization rules

The [rule table script](../sql-scripts/03_anonymization_rules.sql) defines database, table and column patterns, `Anonymize`, `IsActive` and `Comment`. An optional `SchemaPattern` extends matching to schemas; older tables without it use `%`. Patterns use SQL-LIKE-style `%` and `_`. Only active rules participate. `Anonymize=0` exposes a matching column; `1` keeps it protected. Without a match, strings remain protected. Missing or unavailable rule tables produce an empty rule set, retaining default masking.

Specificity ranks exact text above partial wildcards above `%` in each of the four dimensions. A rule dominates another only if it is at least as specific in every dimension and more specific in one. Among remaining incomparable rules, protective rules (`Anonymize=1`) win over permissive rules; a weighted score breaks remaining ties. Database specificity alone therefore cannot override a conflicting exact-column protection rule. For example, `(%, %, FakeConsultants, %, 0)` opens a table while `(%, %, FakeConsultants, FullName, 1)` keeps that column protected. Rules are cached for `AnonymizationRules.CacheTtlSeconds` (default 30 seconds) using the connection in [configuration.md](configuration.md). Rule table changes therefore apply within that TTL; `sql_refresh` drops the cached rules immediately, for all servers or one alias, so the next query reloads them (see [tools.md](tools.md#cache-refresh)). A failed load, including failure to inspect whether the optional `SchemaPattern` column exists, is cached as an empty rule set for the same TTL; it keeps default masking active. A successfully confirmed older table without that column still uses schema-agnostic rules. Requested cancellation propagates without caching a fallback rule set, so the next request can load the rules again. Rule caches are partitioned by policy owner (canonical server alias) and effective source (endpoint, physical source database including the per-target fallback, and the rules table), so owners never borrow foreign cached exemptions. Rule database patterns match the raw target database name inside that owner's context. Without a dedicated rule or metadata server, these lookups read the source database through the login of the access level of the current operation, so that login needs read access to the rule table, or the lookup fails and default masking stays active. In this fallback mode the rule table lives in a database that the level logins can reach, so a login with write permission on it could change the rules, and `sql_refresh` applies the change at once. Prefer a dedicated rules endpoint (`Servers.<alias>.AnonymizationRules`) that only administrators can write. Otherwise deny the write-level logins explicitly, for example `DENY INSERT, UPDATE, DELETE ON dbo.AnonymizationRules TO [SqlToAiReadWrite]` and the same for the `ReadWriteAnonymized` login, because `db_datawriter` would otherwise include the table. Metadata and rule-provider failures are logged with the affected `SqlToAi:Servers:<alias>:MetadataProvider` or `SqlToAi:Servers:<alias>:AnonymizationRules` path and a safe failure category, without exception payloads, credentials or raw connection strings. Missing metadata stays missing, and a dedicated endpoint failure does not retry through the primary server.

## Primary connection failures

Primary connection-open failures return `SQL-AI-0105` with a safe diagnostic identifying the affected `SqlToAi:Servers:<alias>` configuration section, including TLS/certificate validation and handshake failures. This also applies to schema discovery/export and index suggestions. Database discovery returns TLS failures and catalog-command timeouts when every configured login of the server failed, whether the failure happens while opening the connection or reading `sys.databases`; there is no static database list to fall back to. TLS failures use `SQL-AI-0105`; query timeouts use `SQL-AI-0106` and do not imply a connection-timeout setting change; other discovery failures name the failing login level and ask to check that it can query `sys.databases`. Partial failures are handled as described under [database access](#database-access). Requested cancellation propagates. Discovery errors and diagnostics identify the selected server's settings path without exposing raw provider details.

The primary connection-open boundary discards raw provider messages and inner exceptions before service loggers receive the failure. Responses and connection-failure exception payloads therefore contain no credentials or full connection strings taken from those exceptions. Diagnostics direct the administrator to certificate trust, validity, name and transport configuration. There is no retry with encryption or certificate validation disabled. This protection is scoped to connection-open failures; ordinary SQL execution errors, query text and other logs retain the exposure limits below.

## Boundaries and data exposure

- `sql_export_schema` deliberately persists raw schema/DDL documentation on the server filesystem, potentially in many large files. Database policy applies, including `SchemaOnly`; the process also needs filesystem write permission. Fully qualified Windows drive/UNC paths are accepted without an export-root sandbox. The caller needs access to the output filesystem. Paths must be absent/empty and writes use exclusive creation. Failed/cancelled output is retained, including incomplete files; use a new or manually emptied destination unless only an empty root remains. No data export, automatic cleanup or additional sanitization is performed. See [export parameters and outcomes](tools.md#schema-export).
- `sql_export_data` streams query results directly to the server filesystem in CSV or JSONL format. It requires an absolute Windows drive-rooted or UNC file path. Unlike `sql_execute_query`, raw rows do not enter the MCP context window; only compact metadata is returned. It enforces strict read-only execution even on write-capable access levels, rolls back all transactions, rejects `SchemaOnly`, respects overwrite protection (`SQL-AI-0114`), applies string masking or token resolution on anonymized targets, and cleans up its temporary write file immediately on failure or cancellation.
- Numeric identifiers, dates, binary values and other non-string columns are not masked.
- Schema/DDL text is raw. Comparison and benchmark difference samples are raw on non-anonymized levels and masked on anonymized levels. Plan warnings, SQL literals, logs and metadata, and errors on non-anonymized levels, can contain sensitive information.
- Deterministic masks and tokens reveal repeated values. Cleartext exposed elsewhere can be correlated with protected values. These mechanisms do not guarantee anonymity or PII removal.
- The access check covers the requested database. It does not sandbox every cross-database reference, synonym, linked server or SQL Server object. Such references run with the permissions of the level login that connects, not with those of the level SqlToAi applied to the other database. Restrict each login accordingly.
- SQL Server error messages that reach the tool results and logs can contain login, user or principal names, for example in permission errors (`The SELECT permission was denied ... user 'SqlToAiReadOnly'`). Choose login names that are safe to show to the model provider.
- SQL connections require encryption and validate the server certificate by default, including primary and dedicated metadata/rule endpoints. `Servers.<alias>.TrustServerCertificate`, `Servers.<alias>.MetadataProvider.TrustServerCertificate`, and `Servers.<alias>.AnonymizationRules.TrustServerCertificate` default to `false`. Setting one to `true` accepts the presented certificate without validating its identity for that endpoint while keeping encryption required; this is intended only as a deliberate local/self-signed development exception. A server exception does not apply to dedicated secondary servers. When a secondary server is omitted, its connection uses the primary factory and inherits the owning server's effective policy. The settings migration adds the missing options as `false` and never sets one to `true`, so settings that omitted these options validate certificates. The shipped main and demo profiles keep the exception off.
- General local SQL integration tests explicitly load a separate test-only trust overlay for the existing self-signed instance. That fixture exception is not used by application configuration or the isolated TLS default-policy cases, and passing with it does not verify certificate identity validation.
- Script execution reads local files available to the server process; URLs and UNC paths are rejected, but access is not restricted to one script directory.
- SQL text, parameters and results can reach the client's model provider and local logs. Review both before using sensitive data.
- Application and error diagnostics remain enabled.
- Default diagnostic files reside under `%LOCALAPPDATA%\SqlToAi\log\`; explicit log-path overrides remain supported. A user-owned destination does not add encryption, redaction or access isolation beyond Windows permissions. Treat log files and startup stderr as potentially sensitive. See [logging paths and controls](configuration.md#logs).

## SQL Server permissions

Create one SQL login per access level that you want to offer and give each login a user only in the databases that level is meant for. The permissions of the login are the access policy: a database a login has no user in is not reachable at that level. Use separate databases for the levels: a database that two level logins can reach gets the more restrictive of the two levels. Grant only capabilities needed. These are examples rather than a requirement to grant everything. Every `GRANT` and `ALTER ROLE` below is database-level and applies to the one database selected with `USE`; none of them is a server-level permission, and none of the logins may be a `sysadmin` or hold `CONTROL SERVER` (see above).

```sql
-- Once per server: the logins (use strong passwords and keep them out of version control).
-- CHECK_EXPIRATION = OFF keeps a service login from locking the server out when its password expires;
-- rotate the password deliberately instead.
CREATE LOGIN [SqlToAiReadOnly] WITH PASSWORD = N'<strong password>', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;
CREATE LOGIN [SqlToAiReadWrite] WITH PASSWORD = N'<strong password>', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;
CREATE LOGIN [SqlToAiSchemaOnly] WITH PASSWORD = N'<strong password>', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;

-- A database for the ReadOnly level: only that login has a user here
USE [ReportingDatabase];
CREATE USER [SqlToAiReadOnly] FOR LOGIN [SqlToAiReadOnly];
ALTER ROLE [db_datareader] ADD MEMBER [SqlToAiReadOnly];
GRANT VIEW DEFINITION TO [SqlToAiReadOnly];
GRANT SHOWPLAN TO [SqlToAiReadOnly];

-- A different database for the ReadWrite level
USE [WorkingDatabase];
CREATE USER [SqlToAiReadWrite] FOR LOGIN [SqlToAiReadWrite];
ALTER ROLE [db_datareader] ADD MEMBER [SqlToAiReadWrite];
ALTER ROLE [db_datawriter] ADD MEMBER [SqlToAiReadWrite];
GRANT VIEW DEFINITION TO [SqlToAiReadWrite];
GRANT SHOWPLAN TO [SqlToAiReadWrite];
-- Only when the rules table is stored in this database (see central anonymization rules)
DENY INSERT, UPDATE, DELETE ON dbo.AnonymizationRules TO [SqlToAiReadWrite];

-- A third database that may only be explored: schema, no data
USE [ArchiveDatabase];
CREATE USER [SqlToAiSchemaOnly] FOR LOGIN [SqlToAiSchemaOnly];
GRANT VIEW DEFINITION TO [SqlToAiSchemaOnly];
```

Then map the logins to levels in the settings (`Logins.ReadOnly`, `Logins.ReadWrite`, `Logins.SchemaOnly`). The `SchemaOnly` login above has a user and `VIEW DEFINITION` but no `SELECT`, so it sees the schema and nothing else; query validation and `sql_explain_query` at that level need `SELECT` or `SHOWPLAN` grants of their own, which you should add only if you want those tools there. The anonymized levels use their own logins in the same way. The levels do not have to share a login, and a login must not be reused for levels with different restrictions, because the most restrictive reachable level wins.

Object-specific `SELECT` grants can be narrower than `db_datareader`. `VIEW DEFINITION` makes module/trigger definitions visible. `SHOWPLAN` enables XML plan analysis; without it, performance tools can return IO/TIME metrics with a permission note.

Missing-index DMVs require `VIEW SERVER STATE` on earlier SQL Server versions and `VIEW SERVER PERFORMANCE STATE` on SQL Server 2022 or later; Azure SQL requirements differ. The current fallback message recommends `VIEW SERVER STATE`, which can be insufficient on newer instances. Select the grant for the deployed instance using [Microsoft's DMV permission reference](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-objects/sys-dm-db-missing-index-details-transact-sql?view=sql-server-ver17). Suggestions are filtered to the requested database; statistics accumulate since restart and do not prove that an index should be created.
