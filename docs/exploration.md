# Tool exploration

[SqlToAi.Exploration](../tools/SqlToAi.Exploration/) is a console runner for agent experiments. It calls the real `IToolDispatcher` directly with the production configuration and DI factories. There is no MCP transport, server loop, handshake, or client process. The scenario and artifact conventions follow `AiNetCodeNavigator.Exploration`; SqlToAi needs no polling or protocol paging machinery.

Scenarios collect observations without assertions, approved snapshots, or a required green result. They run only when explicitly invoked, outside the test suite and CI. Focused xUnit tests verify the runner's infrastructure separately.

## Run

From the repository root in PowerShell 7:

```powershell
pwsh -File scripts/explore.ps1 -List
pwsh -File scripts/explore.ps1 -Scenario ExploreSqlTools
pwsh -File scripts/explore.ps1 -Scenario ExploreSqlTools -TimeoutSeconds 180
```

The wrapper propagates the console exit code. Direct invocation is also available:

```powershell
dotnet run --project tools/SqlToAi.Exploration -- --list
dotnet run --project tools/SqlToAi.Exploration -- . ExploreSqlTools 300
```

Exit `0` means the scenario finished technically, even when calls returned `IsError=true` or a dispatcher call threw an exception. The runner records those observations and continues. Exit `1` means a scenario/runtime/artifact-writing failure or timeout; exit `2` means invalid runner arguments. Timeout must be between 1 and 3600 seconds and uses cooperative cancellation. A successful exit is not an assessment of output quality or database availability; inspect the artifacts.

## Configuration and baseline

Scenario execution uses the executable's shared loading boundary: required `%LOCALAPPDATA%\SqlToAi\appsettings.json`, optional `appsettings.<DOTNET_ENVIRONMENT or Production>.json` in that user directory, then environment variables. Manually create and configure the base file from the supplied template before running a scenario; neither overrides nor source/executable-adjacent settings replace it. See [configuration setup](configuration.md#manual-setup-and-updates).

The runner validates configuration before creating or printing artifact information. Missing, invalid or unreadable settings produce exit `1`, no stdout output and a direct stderr diagnostic with the expected absolute settings path and manual setup/restart guidance. `--list` and argument usage do not require configuration. The runner reuses actual application service registrations, configuration value/file expansion and security policies. It never creates, imports, rewrites or backs up settings, configures the executable's Serilog sinks, or runs log retention. Run from the repository root. Credentials are never copied into the run manifest.

Relative metadata SQL paths and configured log destinations resolve from the same user root as the server and CLI, with environment expansion and absolute overrides preserved. The user root must be writable. Scenario artifacts remain in the explicitly selected repository's `temp/exploration/` directory; SQL-file inputs continue to use CWD.

`ExploreSqlTools` is the permanent baseline. It exercises SQL tools against `primary/DemoDB` using `sql_list_servers`, server-scoped database discovery, and qualified targets: object discovery, `dbo.FakeProjects` schema and details, `dbo.spFakeSysTan` parameters, query validation, parameterized execution, a catalog query, a two-batch SQL file, differing-query comparison, performance, a benchmark, and index suggestions. It also records a missing trigger, a missing argument, an unknown tool, and invalid SELECT syntax, followed by another valid query to show continuation. It never executes the procedure, creates a trigger/index, or changes business records or schema. Query output uses constants and catalog metadata.

The manifest evaluates the same `primary/DemoDB` target used by the scenario, independently of server key order or casing. If `primary` is not configured, its manifest access level is `None`; calls record the ordinary unknown-target errors.

The main template configures no level login and therefore denies every database. For the baseline, deliberately configure a level login that can access `primary/DemoDB`; the separate fictional demo example configures a `ReadWrite` login for `test/DemoDB`, so its SELECT-only script can report `ReadWriteAtomic` when those values are copied into the user file. There is no exploration-level mutation guard or automatic access override. Review new scenarios' inputs accordingly. The normal application access checks and guards apply; index suggestions are only read, never executed. A different DemoDB schema or permissions can produce useful error observations rather than a failed scenario.

## Artifacts

Each run creates a retained, git-ignored directory under `temp/exploration/<ScenarioName>/<UTC-timestamp>/` and prints its absolute path. Retained observation artifacts use ordinary directories so agents can inspect them after the process exits; they are not managed test workspaces.

- `run.json`: scenario, user configuration directory, canonical baseline target (`primary/DemoDB`), its resolved access level and timeout; no configuration/credentials dump.
- `01/`, `02/`, ...: one directory per call. `request.json` contains its tool name and typed arguments; `response.json` preserves the complete result, including every content block and `isError`; `response.txt` joins all content text in order, including notices and metrics.
- A call's `error.txt` captures a thrown dispatcher exception instead of a response. Later calls still run.
- Root `error.txt` records a technical run failure or timeout when the artifact directory is writable. If setup or writing that file fails, stderr reports the technical failure and exit remains `1`.
- Baseline `read-only.sql` contains the exact SELECT-only script passed to `sql_execute_file`.

Inputs, results, metadata, and exception text can contain sensitive data. These local files preserve observed content, not a redacted report. Review them before sharing. Delete retained runs when no longer needed.

For new experiments, follow [scenario authoring](../tools/SqlToAi.Exploration/Scenarios/README.md). The baseline does not call `sql_export_schema`. Task-specific export review uses a temporary scenario through the real dispatcher and inspects returned status/path plus generated files; registered-SDK invocation tests separately verify argument binding. See [the export review roadmap](../tasks/neue-mcp-funktionen/roadmap.md), item 7, for the practical review scope and evidence.
