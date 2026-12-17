# NpOn.Net V3 Multi-Repository Architecture & V2 Audit Specification

> **Workspace Target**: `NpOn.Net.All` (Multi-Repository Orchestrator)  
> **Read-Only Audit Baseline**: `NpOn.Net-V2` (branch `driver`, 59 `.csproj` files audited; preserved 100% unmodified)  
> **Target Runtime**: `.NET 10` (`net10.0`), Pure Code-First gRPC (`protobuf-net.Grpc`), Cross-Platform (Linux, macOS, Windows, GitHub Actions CI)

---

## 1. Executive Summary & Non-Negotiable V3 Invariants

**NpOn.Net V3** evolves the **NpOn.Net-V2** high-performance healthcare AIoT backend ecosystem from a single monolithic solution (`NpOnV2.sln`) into a **4-Repository Acyclic DAG** (**Directed Acyclic Graph** — *Đồ thị có hướng không chu trình*) designed around international production microservice standards.

### Preserved V2 Performance & Language Invariants
All V3 repositories MUST preserve these core V2 engineering guarantees:
1. **Dynamic IL Emit (*Sinh mã trung gian IL động lúc chạy*)**: Retain `System.Reflection.Emit.DynamicMethod` + `WrapperCacheStore` in `NpOn.Core` / `NpOn.Data.Abstractions` (`DynamicObjectMapper`, `PostgresMappingExtensions`, `JsonModeWithCache`). Never replace hot-path IL Emit with runtime Reflection (`PropertyInfo.SetValue`).
2. **Zero-Allocation Hot-Path (*Không cấp phát bộ nhớ rác trên luồng nóng*)**: Retain `IObjectPoolStore`, `ConcurrentBag` wrapper recycling, and `ArrayPool<object?>.Shared` (`OpsPerSec > 10,000`, `GC Gen2 = 0` over 10,000-iteration mapping benchmarks).
3. **Pure Code-First gRPC (`protobuf-net.Grpc`)**: All Service-to-Service (S2S) RPC contracts use `[ServiceContract]` / `[ProtoContract]` Code-First interfaces (`NpOn.I*Service`), matching V2's verified compliance rules (`Test/NpOn.Core.Tests/ArchitectureComplianceTests.cs:166-235`). Zero `.proto` Schema-First generation or `Riok.Mapperly` mappers.
4. **Strongly-Typed Enums & Zero Magic Numbers**: Every status, result, and operation uses strongly-typed C# `enum`s with English `[Display(Name = "...")]` attributes.
5. **Central Package Management (`CPM`)**: Every standalone repository enables `ManagePackageVersionsCentrally=true` and `CentralPackageTransitivePinningEnabled=true` in its own `Directory.Packages.props`; `<PackageReference>` items never declare `Version="..."`.
6. **Driver Parity (*Tính đối xứng ngang hàng giữa các driver*)**: Full 22-type CQL + null-safety + concurrency parity between `NpOn.Data.Postgres` and `NpOn.Data.Cassandra`.
7. **Cross-Platform First**: All build, pack, restore, test, and container workflows run identically on Linux, macOS, Windows (`pwsh` 7+, Windows PowerShell 5.1, `bash`), and GitHub Actions CI without Windows-only cmdlets (`Get-NetIPAddress`) or hardcoded drive paths (`D:\`, `C:\`).

---

## 2. R1: Multi-Repo Git Topology Evaluation, Core Separation & Refined Naming

### 2.1 Multi-Repo Git Topology Trade-Off Evaluation

| Option | Topology | Pros | Cons | Verdict |
|---|---|---|---|---|
| **Option A: 2-Repo Monolith (`Common` + `NpOn.Net.V3`)** | Single `NpOn.Common` repo containing Core + 13 DataProviders + 5 Messaging + 4 Saga + 4 Platform, plus `NpOn.Net.V3`. | Single-PR cross-layer edits; fewer NuGet version bumps. | **Violates blast-radius isolation**: updating an optional driver (`DuckDb`, `Neo4j`) or ASP.NET `Platform` middleware forces re-versioning and re-packing pure `Core` primitives; couples `Microsoft.AspNetCore.App` into the same repo as `NpOn.Core` pure CLR libraries. | **Rejected** |
| **Option B: 4-Repo Acyclic DAG (`NpOn.Core` -> `NpOn.Core.Infras` & `NpOn.Platform` -> `NpOn.Net.V3`)** | 4 independent Git repos orchestrated under `NpOn.Net.All` workspace. | **Strict single-direction DAG**; zero `AspNetCore` in `Core` or `Core.Infras`; `Platform` never pulls concrete DB/broker drivers; independent release cadences (`Core` stable, `Infras` driver-paced, `Platform` hosting/OTel-paced, `NpOn.Net.V3` business-paced); aligns with .NET ecosystem (`Microsoft.Extensions.*` vs `AspNetCore` vs apps). | Requires cross-repo NuGet versioning, CI package publishing, and a workspace dev switch (`UseLocalProjectReferences=true`) for simultaneous multi-repo editing. | **RECOMMENDED** |
| **Option C: Micro-Repo per Package (30+ repos)** | 1 Git repo per `.csproj`. | Maximum theoretical isolation. | Extreme coordination overhead, 30+ CI pipelines, diamond dependency conflicts across 13 DataProviders + 5 Messaging providers + 3 Saga adapters. | **Rejected (Over-engineering)** |

### 2.2 V3 4-Repository Acyclic DAG

```text
                    +-------------------------------+
                    |       NpOn.Core (5 pkgs)      |
                    |  Pure CLR + IL Emit + Saga    |
                    +---------------+---------------+
                           ^                 ^
                           |                 |
        +------------------+--+           +--+------------------------+
        | NpOn.Core.Infras    |           |     NpOn.Platform         |
        | (21 provider pkgs)  |           |     (4 SDK pkgs)          |
        | 13 Data + 5 Msg     |           | AspNetCore/Grpc/Jwt/OTel  |
        | + 3 Saga Adapters   |           | (Zero DB/Broker Drivers!) |
        +------------------^--+           +--+------------------------+
                           |                 |
                           +--------+--------+
                                    |
                    +---------------+---------------+
                    |   NpOn.Net.V3 (Services)      |
                    | SSO Gateway + Account/Tracker |
                    | + Service Contracts & Tests   |
                    +-------------------------------+
```

**Inward Dependency Rule (*Quy tắc phụ thuộc hướng tâm*)**:
- `NpOn.Core`: Depends only on BCL / `System.Reflection.Emit` / `Microsoft.Extensions.DependencyInjection.Abstractions` / `Microsoft.Extensions.Options`. **Zero** DB/broker SDKs, **zero** `Microsoft.AspNetCore.App`.
- `NpOn.Core.Infras`: Depends **only** on `NpOn.Core` packages and third-party database/broker SDKs. **Zero** `AspNetCore`, **zero** `Grpc`, **zero** `NpOn.Platform`.
- `NpOn.Platform`: Depends **only** on `NpOn.Core` packages (`NpOn.Core`, `NpOn.Data.Abstractions`, `NpOn.Messaging.Abstractions`, `NpOn.Saga`) and `Microsoft.AspNetCore.App` via `<FrameworkReference>` (using `Microsoft.NET.Sdk`, **never** `Microsoft.NET.Sdk.Web`). **Zero** `NpOn.Core.Infras` references and **zero** business service contracts.
- `NpOn.Net.V3`: Consumes `NpOn.Core`, `NpOn.Platform`, and only the specific `NpOn.Core.Infras` provider packages each service actually uses (pay-for-play). Business microservices can later split into individual service repositories without changing a single `.csproj` reference style.

### 2.3 Refined Naming & Complete Package Consolidation (30 Common Packages + Business Services)

#### Repository 1: `NpOn.Core` (`NpOn.Core/NpOn.Core.slnx`) — **5 Packages**
| # | Package (`src/...`) | Responsibility | Notes |
|---|---|---|---|
| 1 | `NpOn.Core` | Base domain `record`s, strongly-typed `CommonEnums`, `IndexerMode` (UUIDv7 default), `ObjectPoolStore`, `WrapperCacheStore`, `HandleFlow` | Pure CLR kernel |
| 2 | `NpOn.Data.Abstractions` | `IDbFactoryWrapper`, `INpOnDbCommand`, `INpOnWrapperResult`, `NpOnTypeConverter`, Dynamic IL Emit `DynamicObjectMapper` | Zero driver SDKs |
| 3 | `NpOn.Data` | `BaseDbFactory`, `INpOnDbFactoryRegistry`, `AddNpOnData()`, `ReadReplicas`, `DbTransactions`, `CommandBuilders` | Driver-agnostic UDAL engine |
| 4 | `NpOn.Messaging.Abstractions` | `IMessagingProducer`, `IMessagingConsumer`, message envelopes & retry/DLQ contracts | Zero broker SDKs |
| 5 | `NpOn.Saga` | Lock-free Saga engine & abstractions (`ISagaOutboxStore`, `ISagaInboxStore`, `ISagaAuditSink`, `AddNpOnSaga()`, `CompiledSagaMetadata` IL Emit) | Kept in `NpOn.Core` (zero DB/broker refs) so `NpOn.Observability.Tracker` in `NpOn.Platform` can integrate Saga telemetry without pulling `NpOn.Core.Infras` |
| *Tests* | `tests/NpOn.Core.Tests` | Unit tests for `DynamicObjectMapper`, `ObjectPoolStore`, `IndexerMode`, `CompiledSagaMetadata`, `NpOnTypeConverter` | `IsPackable=false` |

#### Repository 2: `NpOn.Core.Infras` (`NpOn.Core.Infras/NpOn.Core.Infras.slnx`) — **21 Packages**
*Naming rationale*: `NpOn.Core.Infras` cleanly pairs with `NpOn.Core` while separating all 3rd-party SDK adapters into pay-for-play NuGet packages (a Postgres+Redis service never downloads DuckDb, Neo4j, or MongoDB).

- **DataProviders (`src/DataProviders/`) — All 13 V2 Providers**:
  - *4 Primary Production DataProviders*:
    1. `NpOn.Data.Postgres` (`Npgsql`)
    2. `NpOn.Data.Redis` (`StackExchange.Redis`)
    3. `NpOn.Data.ClickHouse` (`ClickHouse.Client`)
    4. `NpOn.Data.Cassandra` (`CassandraCSharpDriver` — full 22-type ScyllaDB/Cassandra parity)
  - *9 Optional / Specialized DataProviders*:
    5. `NpOn.Data.DuckDb` (`DuckDB.NET.Data.Full`)
    6. `NpOn.Data.ElasticSearch` (`Elastic.Clients.Elasticsearch`)
    7. `NpOn.Data.MinIo` (`Minio`)
    8. `NpOn.Data.MongoDb` (`MongoDB.Driver`)
    9. `NpOn.Data.Mssql` (`Microsoft.Data.SqlClient`)
    10. `NpOn.Data.MySql` (`MySqlConnector`)
    11. `NpOn.Data.Neo4j` (`Neo4j.Driver`)
    12. `NpOn.Data.Sqlite` (`Microsoft.Data.Sqlite`)
    13. `NpOn.Data.YugaByte` (`NpgsqlYugabyteDB`, depends on `NpOn.Data.Postgres`)
- **Messaging Providers (`src/Messaging/`) — All 5 V2 Concrete Providers**:
  - *3 Primary Active Messaging Providers*:
    14. `NpOn.Messaging.Kafka` (`Confluent.Kafka`)
    15. `NpOn.Messaging.RabbitMq` (`RabbitMQ.Client`)
    16. `NpOn.Messaging.ZeroMq` (`NetMQ`)
  - *2 Optional Edge/IoT Messaging Providers*:
    17. `NpOn.Messaging.Mqtt` (`MQTTnet`)
    18. `NpOn.Messaging.Nats` (`NATS.Net`)
  - **Self-Correction (D7)**: In V2, `Mqtt`, `Nats`, and `ZeroMq` pulled `NpOn.Data` and `NpOn.Data.Abstractions` unnecessarily (unlike `Kafka` and `RabbitMq`). In V3 `NpOn.Core.Infras`, all 5 messaging providers depend strictly on `NpOn.Core` + `NpOn.Messaging.Abstractions` only.
- **Saga Concrete Adapters (`src/Saga/`) — All 3 V2 Concrete Adapters**:
  19. `NpOn.Saga.Postgres` (`Npgsql` + `NpOn.Data.Postgres` + `NpOn.Saga`)
  20. `NpOn.Saga.ClickHouse` (`ClickHouse.Client` + `NpOn.Data.ClickHouse` + `NpOn.Saga`)
  21. `NpOn.Saga.RabbitMq` (`RabbitMQ.Client` + `NpOn.Messaging.RabbitMq` + `NpOn.Saga`)
- *Tests*: `tests/NpOn.Core.Infras.Tests` (Provider factory registration, Sqlite/DuckDb/Postgres/Cassandra parity contracts, Messaging-decoupled-from-Data compliance).

#### Repository 3: `NpOn.Platform` (`NpOn.Platform/NpOn.Platform.slnx`) — **4 Packages**
| # | Package (`src/...`) | Responsibility | Notes |
|---|---|---|---|
| 1 | `NpOn.Grpc` | Pure Code-First `protobuf-net.Grpc` dual-pipeline (h2c + HTTP/1.1), `ResilientGrpcInterceptor`, S2S mTLS/JWT propagation | Zero `.proto` files |
| 2 | `NpOn.Hosting.AspNetCore` | `CommonProgram`, `HttpEdgeProgram` (retiring V2 `HttpCommonProgram` compat alias), `GrpcWorkerProgram`, `IOptions<T>` + `ValidateOnStart`, `ValidateScopes`/`ValidateOnBuild` | Uses `Microsoft.NET.Sdk` + `<FrameworkReference Include="Microsoft.AspNetCore.App" />` |
| 3 | `NpOn.Security.Jwt` | Stateless Asymmetric RS256/ES256 JWT + JWKS discovery validator, L1 + Redis Push Revocation ports (`ITokenRevocationCache`, `IEdgePermissionEvaluator`), fail-closed policy | Zero synchronous per-request gRPC lookups |
| 4 | `NpOn.Observability.Tracker` | W3C `traceparent` + `CorrelationId`, `[LoggerMessage]` zero-allocation logging, `SensitiveDataMasker`, 3-bucket `BoundedChannel` publisher + NDJSON WAL fallback + `TrackerSagaTelemetryObserver` | Depends on `NpOn.Core` (`NpOn.Saga`), never `NpOn.Core.Infras` |
| *Tests* | `tests/NpOn.Platform.Tests` | DI `ValidateScopes`/`ValidateOnBuild` verification, JWKS/Push-Revocation fail-closed middleware tests, `SensitiveDataMasker`, NDJSON WAL fallback tests | `IsPackable=false` |

#### Repository 4: `NpOn.Net.V3` (`NpOn.Net.V3/NpOn.Net.V3.slnx`) — **Edge Gateway, Services & Architecture Suites**
- `src/Gateways/NpOn.SSO`: Thin Edge Identity/Auth Gateway (`HttpEdgeProgram`, zero DB drivers, JWKS + Redis Push Revocation).
- `src/Services/Account/...`: `NpOn.AccountService` + 5 shared contract packages (`NpOn.AccountEnum`, `NpOn.ShareAccountConstant`, `NpOn.AccountServiceCommand`, `NpOn.AccountServiceReadModel`, `NpOn.IAccountService`) + internal `Domain` / `StorageAdapter` + service-owned SQL/migrations + `/.well-known/jwks.json` + Push Revocation Outbox emitter.
- `src/Services/Tracker/...`: `NpOn.TrackerService` + 6 shared contract packages (`NpOn.TrackerEnum`, `NpOn.TrackerConstant`, `NpOn.TrackerServiceCommand`, `NpOn.TrackerServiceReadModel`, `NpOn.ITrackerService`, `NpOn.Tracker2WayService`) + internal `Domain` / `StorageAdapter` + service-owned ClickHouse SQL/migrations + Kafka 3-topic + `/metrics`. **Self-Correction**: removes V2 `NpOn.TrackerService.csproj:19`'s unused `<PackageReference Include="NpOn.IAccountService" />` so Tracker has zero Account coupling.
- `tests/NpOn.Architecture.Tests`, `tests/NpOn.Integration.Tests`, `tests/NpOn.OmsDapper`: Architecture boundary enforcement, integration tests, and 3-way UDAL vs Dapper vs EF Core benchmarks.

---

## 3. R2: Cross-Platform Build, Packaging & Multi-Repo Distribution

### 3.1 Distribution Mechanism Trade-Off Matrix

| Criterion | Raw DLLs (`artifacts/libs/*.dll`) | Local NuGet Feed (`.npon/packages`) | Private NuGet / GitHub Packages (`nuget.pkg.github.com` / BaGet) |
|---|---|---|---|
| **Transitive Dependencies** | **Broken**: consumers must manually replicate `Npgsql`, `Polly`, `Confluent.Kafka`, etc., or maintain brittle `.targets` hacks. | **Native**: NuGet resolves full transitive graph via `project.assets.json`. | **Native**: transitive graph + deterministic `packages.lock.json`. |
| **Multi-Repo CI/CD** | Requires manual binary copying across repositories. | Scoped to a single workstation or mounted runner workspace. | **Native cross-repo consumption** via `dotnet restore` + `GITHUB_TOKEN`. |
| **Debug Symbols & SourceLink** | Manual `.pdb` synchronization; no SourceLink. | `.snupkg` + embedded sources supported. | Full `.snupkg` + SourceLink debugging across repos. |
| **Version Immutability** | None (silent overwrites and IDE stale-binary drift). | Requires immutable local version suffixes (`-local.<ts>` / `-dev.<sha8>`). | **Enforced immutable SemVer** (`3.0.0`, `3.0.1-alpha.12`). |
| **Inner-Loop Speed** | Fast if rebuilt manually, fragile on transitive edits. | Fast (`~1-3s` incremental pack to `.npon/packages`). | Slow if every edit waits on remote CI -> **pair with Local Feed + `UseLocalProjectReferences=true`**. |

### 3.2 Recommended Cross-Platform Hybrid Strategy

1. **Primary Cross-Repo Contract (CI & Production)**:
   - Each repository (`NpOn.Core`, `NpOn.Core.Infras`, `NpOn.Platform`, `NpOn.Net.V3`) is **100% standalone**: it owns its own `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `NuGet.Config`, `<Repo>.slnx`, and `.github/workflows/ci.yml`.
   - **Zero Root MSBuild Shadowing**: `NpOn.Net.All` root intentionally does **NOT** contain `Directory.Build.props`, `Directory.Build.targets`, or `Directory.Packages.props` so repo builds behave identically whether checked out inside `NpOn.Net.All` or standalone in GitHub Actions.
   - CI publishes immutable SemVer `.nupkg` + `.snupkg` artifacts to **GitHub Packages** (`https://nuget.pkg.github.com/<ORG>/index.json`) or BaGet using `GITHUB_TOKEN` / `NPON_NUGET_TOKEN` environment variables (zero committed secrets).

2. **Cross-Platform Multi-Repo Local Inner-Loop (Linux, macOS, Windows)**:
   - Shared local feed directory: `.npon/packages` at workspace root (overridable via `NPON_LOCAL_FEED`, normalized with forward slashes `/` via `[MSBuild]::NormalizeDirectory(...)`).
   - **Immutable Local Dev Versions** (retiring V2's brittle `~/.nuget/packages` deletion hack in `build-common.ps1:231-239`): `scripts/pack-feed.sh` / `scripts/pack-feed.ps1` packs `NpOn.Core` first with deterministic SHA-256 content-hash version `3.0.0-dev.<sha8>` (or `-local.<utc_timestamp>` / explicit `-Version`), then restores & packs `NpOn.Core.Infras` and `NpOn.Platform` against `.npon/packages` at that exact immutable version.
   - **Transitive-Consistent `UseLocalProjectReferences=true` Switch**: Placed inside **each downstream repo's own `Directory.Build.targets`** (`NpOn.Core.Infras`, `NpOn.Platform`, `NpOn.Net.V3`). When `-p:UseLocalProjectReferences=true` AND sibling repos exist (`Exists('$(MSBuildThisFileDirectory)../NpOn.Core/...')`), **every** repo layer rewrites its `NpOn.*` `<PackageReference>` items to `<ProjectReference>` consistently so NuGet never mixes local project references with transitive `NpOn.*` NuGet packages (preventing `NU1105`/`NU1605`).

3. **Dual Cross-Platform Script Standards**:
   - `.gitattributes` enforces `eol=lf` on `*.sh`, `.githooks/*`, `Makefile`, `*.yml`, `*.md`, `*.props`, `*.targets`, `*.csproj`, `*.slnx` so WSL/Linux/macOS `bash` never fails on CRLF.
   - POSIX `bash` scripts (`scripts/pack-feed.sh`, `scripts/verify-workspace.sh`, `.githooks/pre-push`) use `#!/usr/bin/env bash`, `set -euo pipefail`, `sha256sum`/`shasum -a 256`, and relative POSIX paths (WSL-safe even when `dotnet` resolves to `dotnet.exe`).
   - Dual-compatible PowerShell scripts (`scripts/pack-feed.ps1`, `scripts/verify-workspace.ps1`) support **both** Windows PowerShell 5.1 and PowerShell 7+ (`pwsh`) on Windows/Linux/macOS: zero `??`, `?:`, `-Parallel`, or unguarded `$IsWindows`/`$IsLinux`, using `[System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform(...)`, `[System.IO.Path]::Combine`, `SHA256`, and zero `Get-NetIPAddress` or hardcoded `D:\`/`C:\` paths.

---

## 4. R4: `QueryService` (`tblmaster`) Retirement & Stateless Edge Auth Redesign

### 4.1 Retiring the Central `QueryService` (`tblmaster`) Runtime Bottleneck

- **V2 Evidence**:
  - `MicroServices/Query/Service/NpOn.QueryService/Services/FldMasterService.cs:220-417` resolves SQL templates and parameter types at runtime from PostgreSQL (`tblmaster`, `fld_query_master`, `vw_query_master`) via gRPC (`IFldMasterService.GetExecCommand`).
  - `MicroServices/Account/StorageAdapter/NpOn.AccountStorageAdapter/` (`AccountDbQueryExecutor.cs:14,58`) and `MicroServices/Tracker/StorageAdapter/NpOn.TrackerStorageAdapter/QueryProtoClient/QueryProtoCommandClient.cs:20,152` depend on `QueryService` at runtime to execute their own private SQL/ClickHouse queries.
- **Why This Violates International Microservice Standards**:
  1. **Breaks Database-per-Service & Bounded Contexts**: Services cannot evolve their private schemas without synchronizing rows in `QueryService`'s `general` PostgreSQL database (`deploy-queries.ps1`).
  2. **Violates Static Stability (*Ổn định tĩnh*) — Control-Plane on Data-Plane Hot-Path**: A `QueryService` outage or cold cache miss cascades into `AccountService` and `TrackerService` failing to execute basic SQL.
  3. **Leaks Driver Internals Across Boundaries**: `FldMasterService.cs:140-160,191-208,375-385,449-491` couples central template resolution to `NpgsqlDbType`, `NpgsqlParameter`, and `Type.GetType("MySqlConnector.MySqlDbType, MySqlConnector")`.
- **V3 Architectural Decision**:
  - **Retire `QueryService` (`tblmaster`)** as a central runtime SQL catalog.
  - **Database-per-Service Query Ownership**: Each service (`AccountService`, `TrackerService`, future domain services) owns its parameterized SQL/CQL queries (compile-time constants, embedded `.sql` resources, and strongly-typed `NpOnDbExecuteCommand` builders) and its own schema migrations inside its own service codebase.
  - **Bounded Control-Plane Separation**: Any genuinely shared dynamic formulas (`generic_formula`) or multi-language dictionaries (`mlg_srv_locale`) are split into an optional **Localization/Config Control-Plane Service** (or read-only config snapshots) that **never** sits on the critical Auth or Telemetry data-plane.

### 4.2 Eliminating Synchronous Edge Gateway Auth/Permission gRPC Lookups

- **V2 Evidence**:
  - `Common/Platform/NpOn.Security.Jwt/Middlewares/TokenValidationMiddleware.cs:89-100` calls `await sessionClient.GetLogonInfoBySessionIdAsync(tokenSessionId)` over gRPC on **every** authenticated HTTP request, and line `94` **fails open** when `sessionInfo is null`.
  - `Common/Platform/NpOn.Security.Jwt/Middlewares/PermissionValidationMiddleware.cs:89-90` executes a **second** sequential synchronous gRPC call (`await authenService.CheckLogonPermissionExceptionControllers(...)`) on every `[PermissionController]` endpoint.
  - `Controllers/NpOn.SSO/Controllers/HostingApp.cs:24` + `PermissionService.cs:137-159` invokes `AutoSyncPermissionController` / `ClearOldControllersVersion` over gRPC on Gateway startup, creating rolling-deployment races and coupling Gateway boot to `AccountService`.
  - `Common/Platform/NpOn.Security.Jwt/Services/ContextService.cs:136-159` relies on a static global symmetric secret (`JwtTokensKey` HS256) shared across services.
- **V3 Architectural Decision (Stateless Edge Auth & Static Stability)**:
  1. **Asymmetric JWT (`ES256` / `RS256`) + JWKS Discovery**: `AccountService` signs short-lived access tokens (`5-15 min`) with an asymmetric private key and exposes `/.well-known/jwks.json` (`kid` rotation). `NpOn.SSO` verifies signatures locally in-process via `NpOn.Security.Jwt` with zero shared symmetric secrets.
     - *JWKS Rotation & Static Stability*: Enforce a key-overlap grace window (`>= 2x` max access-token TTL), **single-flight JWKS refresh** on unknown `kid` (rate-limited/coalesced to prevent thundering-herd DoS on `AccountService`), and retain the **last-known-good JWKS** locally if `AccountService` is transiently unreachable.
  2. **Push Revocation + Transactional Outbox + Cold-Start Hydration**: Remove `GetLogonInfoBySessionIdAsync` from the Edge hot-path.
     - `AccountService` persists `SessionRevokedEvent` / `AccountDisabledEvent` via **Transactional Outbox** (`NpOn.Saga`) in the same DB transaction as logout/lock/password-change and publishes to Redis/Dragonfly Pub/Sub + durable stream.
     - `NpOn.SSO` maintains a bounded L1 revocation cache (`sid`/`jti` -> expiry) fed by Push Revocation events, backed by **authoritative Redis key lookup/hydration** on L1 miss or Pub/Sub reconnect (closing cold-start and reconnect blind spots).
     - **Fail-Closed Policy**: If the authoritative revocation store (Redis) is unreachable during an L1 miss or stale window beyond the safety threshold, `TokenValidationMiddleware` MUST fail closed (`401 Unauthorized` or `503 Service Unavailable`) — never fail open.
  3. **Claims + Policy-Versioned Permission Snapshot (`perm_ver`)**: Embed compact roles/scopes + `perm_ver` in the JWT and retire `HostingApp.AutoSyncPermissionController` / `ClearOldControllersVersion`. Replicate per-account permission overrides via `PermissionUpdatedEvent` to Redis/L1 snapshots; on `perm_ver` mismatch, refresh from Redis or return `401`/`403` rather than calling `AccountService` synchronously per request.

---

## 5. V2 Doc-vs-Code Drift & Self-Correction Findings (D1–D10)

| # | Claim in V2 Documentation / Skills | Verified V2 Code Reality (`file:line`) | V3 Self-Correction |
|---|---|---|---|
| **D1** | `AGENTS.md:61` claims `Common.slnx` at root builds 52 `Common/` projects into `artifacts/libs/*.dll`. | `Common/Common.slnx` exists (44 lines, **30** projects in 6 folders — `ArchitectureComplianceTests.cs:337`). `build-common.ps1:69-97,251-273` ignores it, generates `artifacts/.pack_phase_tmp.slnx`, and packs **44** projects (`30` Common + `14` Phase-2 contracts) into `artifacts/packages/*.nupkg`. | Committed `<Repo>.slnx` per repo (`NpOn.Core.slnx`, `NpOn.Core.Infras.slnx`, `NpOn.Platform.slnx`, `NpOn.Net.V3.slnx`); eliminate `52` projects / `artifacts/libs/*.dll` fiction. |
| **D2** | `AGENTS.md:61,65,67` & `cross-review-governance/SKILL.md:21-26` claim `Directory.Build.targets` converts `<ProjectReference>` to `<Reference Include="artifacts/libs/*.dll">`. | `Directory.Build.targets:1-21` has **zero** `<Reference>` rewriting (only `IsPackable`, `IncludeSymbols`, `PackageReadmeFile`, doc-publish suppression). `artifacts/libs/` is empty (`0` files); `Directory.Build.props:4` + `NuGet.Config:5` use `artifacts/packages` (88 `.nupkg`/`.snupkg` files). | Standardize on NuGet feeds (`.npon/packages` locally, GitHub Packages in CI) plus explicit `UseLocalProjectReferences=true` in each downstream repo's `Directory.Build.targets`. |
| **D3** | `AGENTS.md:23,42-46,146,154,186,188`, `README.md`, `.agents/ARCHITECTURE.md`, and service skills describe `GeneralService` (`MicroServices/General`), `MigrationService` (`MicroServices/Migration`), `Common/Extensions/NpOn.Saga`, and `Common/Extensions/NpOn.ICommonDb`. | None of those paths exist in V2: `GeneralService` was renamed to `MicroServices/Query/Service/NpOn.QueryService` (`NpOn.QueryService.csproj:1-45`); `MigrationService` was removed; `NpOn.Saga` lives at `Common/Saga/NpOn.Saga/`; `NpOnTypeConverter` lives at `Common/Data/NpOn.Data.Abstractions/`. | Retire all non-existent V2 paths and rename cleanly in V3 docs and `.agents/skills`. |
| **D4** | Legacy skills (`architecture-analysis:44`, `clean-boundaries-di:20,25,30`, `service-account:16,25`, `service-sso-gateway:17,20,41,86`, `service-tracker:15,73`) prescribe Schema-First `.proto` (`Protos/NpOn.*.Proto`, `*ProtoGrpcService`). | `ArchitectureComplianceTests.cs:166-235` explicitly **forbids** `Protos/`, `NpOn.*.Proto`, `*ProtoMapper.cs`, `*ProtoGrpcService*`, and `Riok.Mapperly`. V2 uses 100% Pure Code-First `protobuf-net.Grpc` (`NpOn.SSO.csproj:21,23,27-33`, `AccountService.csproj:32,44`, `QueryService.csproj:24,33`). | Codify **Pure Code-First `protobuf-net.Grpc`** across all V3 contracts and skills. |
| **D5** | `AGENTS.md:63` claims `build-common.ps1` computes an MD5 **content** hash of `Common/` source code. | `build-common.ps1:138-145,180-188` hashes only `(Name, Length, LastWriteTimeUtc.Ticks)` — not file contents — and skips subdir `.props`/`.targets`. `Directory.Build.props:4` uses `\` (`artifacts\packages\`) and `run.ps1:3-14` uses Windows-only `Get-NetIPAddress`. | Replace with cross-platform SHA-256 content hashing (`pack-feed.sh` / `pack-feed.ps1`) and POSIX forward slashes `/`. |
| **D6** | `build-common.ps1:244,263` keeps `NpOnPackageVersion` fixed at `2.0.0` and manually deletes `~/.nuget/packages` (`lines 49-64,111-118,231-239`). | Reusing mutable `2.0.0` forces cache eviction, breaks CI caching, causes stale IDE binaries, and fails immutable NuGet registries (GitHub Packages). | Use immutable SemVer (`3.0.0-dev.<sha8>`, `3.0.0-local.<timestamp>`, or CI tags/run numbers) with zero `~/.nuget/packages` deletion hacks. |
| **D7** | `NpOn.Messaging.Mqtt.csproj:20-21`, `NpOn.Messaging.Nats.csproj:20-21`, and `NpOn.Messaging.ZeroMq.csproj:20-21` reference `NpOn.Data.Abstractions` and `NpOn.Data`. | Messaging drivers drag in the Data/UDAL implementation (`NpOn.Data`), unlike `Kafka` and `RabbitMq`. | Decouple `Mqtt`, `Nats`, and `ZeroMq` from `NpOn.Data` in `NpOn.Core.Infras`. |
| **D8** | `Controllers/NpOn.SSO/Program.cs:26-30` includes `EInterServiceIdentity.QueryService`; `NpOn.SSO.csproj:22-33` directly references `NpOn.Core` and all contract packages; `FldMasterService.cs:191-208,379,449-491` uses driver reflection (`NpgsqlDbType`, `MySqlDbType`). | Residual coupling between Gateway, `QueryService`, and specific DB driver enums. | Resolved by Database-per-Service ownership and Thin Edge Gateway isolation (Section 4). |
| **D9** | `service-sso-gateway/SKILL.md:37` claims zero per-request gRPC latency in `TokenValidationMiddleware`. | `TokenValidationMiddleware.cs:89-100` & `PermissionValidationMiddleware.cs:89-90` perform 2 synchronous gRPC calls per request (`AccountGrpcSessionClient.cs:19-74`), and line `94` fails open if `sessionInfo is null`. | Replace with asymmetric JWT + JWKS + Push Revocation + fail-closed policy (Section 4.2) and fix skill drift. |
| **D10** | `HttpCommonProgram.cs:1-7` compat alias remains alongside `HttpEdgeProgram`; `build-ci.yml:34,86` requires `pwsh` on Ubuntu while `run.ps1:3-14` is Windows-only. | Mixed Windows-only scripts and legacy hosting aliases. | Retire `HttpCommonProgram` alias in `NpOn.Platform` and standardize cross-platform `bash` + dual PS 5.1/`pwsh` scripts. |

---

## 6. R3: `.agents/skills` Migration Summary

All **20** V2 skill directories were audited and mapped into V3 alongside **4 new V3 skills** (see `.agents/SKILLS_AUDIT_MATRIX.md` for the full disposition matrix):
- **Retired / Replaced (2)**: `service-general` and `service-migration` (replaced by `database-per-service-ownership` and `il-emit-engineering`).
- **Refactored (11)**: `agent-heartbeat-watchdog`, `architecture-analysis`, `clean-boundaries-di`, `cross-review-governance`, `dotnet-fluent-extension-architecture`, `observability-logging-correlation`, `security-audit-hardening`, `service-account`, `service-sso-gateway`, `service-tracker`, `troubleshooting-diagnostics`.
- **Carried Over + Updated (7)**: `bilingual-glossary-documentation`, `code-review-excellence`, `csharp-clean-code`, `il-emit-engineering`, `performance-benchmarking`, `problem-analysis`, `saga-and-audit`.
- **New V3 Skills (4)**: `multi-repo-dag-governance`, `cross-platform-nuget-build`, `database-per-service-ownership`, `stateless-edge-auth-jwks`.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Directed Acyclic Graph (DAG)** | Đồ thị có hướng không chu trình | Mô hình phụ thuộc một chiều giữa 4 repository (`NpOn.Core` → `NpOn.Core.Infras` / `NpOn.Platform` → `NpOn.Net.V3`), cấm tuyệt đối phụ thuộc vòng. |
| **Inward Dependency Rule** | Quy tắc phụ thuộc hướng tâm | Quy chuẩn DI buộc tầng ngoài phụ thuộc vào lõi trừu tượng (`NpOn.Core`), không cho phép lõi hoặc `NpOn.Platform` phụ thuộc vào driver hạ tầng cụ thể. |
| **Dynamic IL Emit** | Sinh mã trung gian IL động lúc chạy | Kỹ thuật dùng `DynamicMethod` và `WrapperCacheStore` sinh mã máy ánh xạ dữ liệu tốc độ native mà không dùng Reflection trên hot-path. |
| **Zero-Allocation** | Không cấp phát bộ nhớ rác | Tối ưu hot-path bằng `IObjectPoolStore` và `ArrayPool<object?>.Shared` để giữ `GC Gen2 = 0` và thông lượng > 10,000 ops/sec. |
| **Database-per-Service** | Cơ sở dữ liệu riêng theo dịch vụ | Nguyên tắc mỗi microservice sở hữu hoàn toàn schema, migration và câu truy vấn SQL/CQL của riêng mình, loại bỏ `QueryService`/`tblmaster` tập trung. |
| **Static Stability** | Tính ổn định tĩnh | Khả năng data-plane (Gateway, Auth, Telemetry) tiếp tục phục vụ bình thường ngay cả khi control-plane gặp sự cố tạm thời. |
| **JWKS (JSON Web Key Set)** | Tập khóa công khai xác thực JWT | Endpoint `/.well-known/jwks.json` cho phép Edge Gateway xác thực chữ ký bất đối xứng `RS256`/`ES256` nội bộ với cơ chế xoay vòng khóa và làm mới single-flight. |
| **Push Revocation** | Thu hồi phiên đẩy chủ động | Cơ chế phát sự kiện thu hồi phiên qua Transactional Outbox và Redis Pub/Sub tới L1 cache của Gateway, kèm cơ chế fail-closed khi mất kết nối kho lưu trữ. |
| **Central Package Management (CPM)** | Quản lý gói thư viện tập trung | Cấu hình `Directory.Packages.props` quản lý phiên bản NuGet tại một nơi cho từng repository độc lập. |
| **Driver Parity** | Tính đối xứng ngang hàng giữa các driver | Bảo đảm 22 kiểu dữ liệu CQL, null-safety và hiệu năng ánh xạ trên ScyllaDB/Cassandra tương đương tuyệt đối với PostgreSQL. |
