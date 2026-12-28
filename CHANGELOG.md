# Changelog

All notable changes to **Tamp.AdjacentContainer.Provisioning** are recorded here.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/);
versions follow [SemVer](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.3.0] - 2026-12-28 - The Service Bus emulator starts

Everyone who used `WithServiceBusEmulator()` was affected; Postgres and Azurite output is unchanged.

### Fixed

- **`WithServiceBusEmulator` now provisions the SQL Server the emulator needs** (#20). The emulator stores its data in SQL Server, but the generated file pointed it at a host named `mssql` that no service provided, so the emulator never came up. The file now has an `mssql` service (`mcr.microsoft.com/mssql/server:2022-latest`), and the emulator starts once that accepts logins.
- **A spec with only the Service Bus emulator loads** (#20). It ended in an empty `volumes:` key, which `docker compose` rejects with `volumes must be a mapping`.
- **`docker compose up --wait` succeeds when the emulator is ready** (#21). The emulator's healthcheck ran a shell and `nc`, and the image has neither, so the container was always reported unhealthy. That healthcheck is gone. A new service, `servicebus-ready`, becomes healthy when the emulator's `/health` endpoint answers 200.

### Added

- `ServiceBusEmulatorSidecar`: `WithSqlPassword`, `WithSqlImage`, `WithSqlServiceName`, `WithSqlWaitInterval` and `WithManagementHostPort`, with matching properties. The emulator's management port (5300) is now published, shifted per worker like the other ports.

### After upgrading

- **Supply the SQL Server `sa` password**: call `WithSqlPassword(...)`, or set `MSSQL_SA_PASSWORD` for each `docker compose` call, `down` included. The password that used to be written into the generated file as a fallback is removed, and `docker compose` now stops with an error when there is none.
- `ACCEPT_EULA`, `Y` by default as before, now also accepts the SQL Server license terms.
- If you added your own `mssql` service in a second compose file, remove it, or keep it and check the merged result: both now define the same service.

## [0.2.0] - 2026-11-20 - .NET 11 in, .NET 8 and .NET 9 out

### Changed

- **Multi-targets `net10.0;net11.0`** instead of `net8.0;net9.0;net10.0` ([ADR 0015](https://github.com/tamp-build/tamp/blob/main/docs/adr/0015-target-framework-strategy.md)). .NET 11 shipped 2026-11-10 and .NET 8 and .NET 9 reached end of support the same day; the rule is to add a TFM the day a release ships and drop one the day Microsoft ends its support. `global.json` pins SDK 11.0.100.

  **If you target `net8.0` or `net9.0`, stay on the previous version** — this one carries no assets your project can resolve.

- **`Tamp.*` pinned to 1.21.0**, which carries a SARIF fix worth knowing about if this project's output is read as evidence: before 1.21.0, a SARIF result whose scanner omitted `level` was read as `none` — the least severe value — instead of the declared `warning`, on every runtime before net11 ([tamp#166](https://github.com/tamp-build/tamp/issues/166)).

- **Publishing moved to nuget.org trusted publishing (OIDC).** The `tamp_nuget_api_key` org secret expired 2026-11-01 along with every other pre-2026-08-17 nuget.org key. The publish job now mints a short-lived key from its own OIDC token, so there is no long-lived credential to rotate or leak.

## [0.1.1] — 2026-09-27

### Added

- Package now ships XML documentation files (`.xml`) alongside the assembly, so consumers get IntelliSense and API docs. (Mirrors [tamp-build/tamp#3](https://github.com/tamp-build/tamp/pull/50).)


## [0.1.0] - 2026-05-13

### Added

- Initial release. CI-side companion to `Tamp.AdjacentContainer`. Filed under
  TAM-164. Builds deterministic docker-compose YAML for sidecar resources
  (Postgres / Azurite / Service Bus emulator) and emits the env-var contract
  that `Tamp.AdjacentContainer`'s fixture-side `AcquireAsync` reads.

#### Builder API

- **`AdjacentSidecars.ProvisionAll()`** → fluent builder.
- **`.WithProjectName(name)`** — `docker compose -p` project name. Default
  `tamp-sidecars`; override when multiple Tamp builds share an agent.
- **`.WithPostgres(p => p.WithImage(...).WithHostPort(...).WithDatabase(...))`**
  — defaults: `postgres:16-alpine` on 5432, db/user/pwd `tamp_test/tamp/tamp`.
- **`.WithAzurite(a => a.WithBlobPort(...).WithQueuePort(...).WithTablePort(...))`**
  — defaults: `mcr.microsoft.com/azure-storage/azurite:latest` on
  blob:10000 / queue:10001 / table:10002; uses Azurite's well-known
  `devstoreaccount1` credentials.
- **`.WithServiceBusEmulator(s => s.WithHostPort(...).WithConfigJson(...))`**
  — defaults: `mcr.microsoft.com/azure-messaging/servicebus-emulator:latest`
  on 5672. Optional Config.json mount for queue/topic topology.
- **`.Build()`** materializes the spec; idempotent and deterministic (same
  inputs → byte-identical YAML).

#### Spec output

- **`AdjacentSidecarsSpec.ComposeYaml`** — the `docker-compose.yml` body.
- **`AdjacentSidecarsSpec.ExportedEnvVars`** — `IReadOnlyDictionary<string,string>`
  whose keys are `TAMP_PG_CONNECTION`, `TAMP_AZURITE_CONNECTION`,
  `TAMP_SBUS_CONNECTION` — the same env-var names
  `Tamp.AdjacentContainer` reads.
- **`AdjacentSidecarsSpec.ApplyToProcessEnvironment()`** — applies
  `ExportedEnvVars` via `Environment.SetEnvironmentVariable` on the current
  process.

#### Design decision — library produces specs, adopter runs lifecycle

This library does NOT shell out to `docker compose`. Instead, adopters wire
`Tamp.Docker.V27.Docker.Compose.Up/Down` into their Tamp target graph with
`AssuredAfterFailure(true)` on the teardown target. Rationale: it composes
cleanly with Tamp's runner, produces typed `CommandPlan` values for dry-run
support, and keeps this library free of Process plumbing.

Trade-off: adopter `Build.cs` is more verbose than a `using var =` async
lifetime would be. The verbosity is bought back by full target-graph
visibility — the sidecar lifecycle appears in `tamp --list` and dry-run
output like any other target.

### Tests

- 19 unit tests covering: builder validation (no-sidecars throws, empty project
  name rejected), default project name, custom project name propagation,
  Postgres compose shape (image / env / ports / healthcheck), Postgres
  connection-string composition under default + custom configuration, Azurite
  ports + connection string with `devstoreaccount1`, Service Bus emulator
  shape + Config.json mount, three-sidecar combination, build determinism /
  idempotency, service-name override, and `ApplyToProcessEnvironment`.

### Documentation

- README with quick-start `Build.cs` snippet, verb surface, and env-var
  contract table.
- [`docs/pipelines.md`](docs/pipelines.md) (TAM-169) — canonical ADO /
  GitHub Actions / GitLab CI templates with troubleshooting tips for the
  common failure modes (docker socket not accessible, port collisions,
  missing `AssuredAfterFailure`, missing `--wait` on Compose.Up).

### Requires

- **Tamp.Core ≥ 1.6.0**. Standalone — no runtime dependency on
  `Tamp.AdjacentContainer`. Adopters can use either side without the other;
  the env-var names are duplicated as constants for the rare adopter who
  uses the provisioning side without the fixture side.

### Notes

- Originally filed 2026-05-12 alongside the AdjacentContainer 0.1.0 launch
  as the CI-side half. Lands now that the Strata pilot has matured the
  fixture-side adoption pattern.
