# Architecture Overview

This document summarizes the architecture, core abstractions, build pipeline, and key invariants of `vpm-listing`.

See also: [Configuration Reference](../usage/configuration.md) and [CLI & Workflows](../usage/cli.md).

## Design Principles

- **Stateless CLI, deterministic output**: Runs with no database or long-lived server and writes a deterministically sorted VPM `index.json`.
- **Minimal bandwidth & API usage**: Uses HTTP `Range` requests to extract only `package.json` from remote ZIPs, GitHub `ETag` / `304 Not Modified` release caching, and native release asset `sha256` digests when available.
- **Decoupled extension points**: Core orchestration in `Pipeline/` depends only on interfaces in `Abstractions/`. Concrete providers, storages, credentials, and state stores are wired together in `Cli/RuntimeBuilder.cs`.
- **Safety-first ordering**: Static source/storage compatibility checks run before any network IO. Global duplicate `name@version` conflict checks and supply-chain integrity checks run before any artifact is uploaded or `index.json` is overwritten.

## Project Structure

| Path | Responsibility |
| --- | --- |
| `src/VpmListingGenerator/Abstractions/` | Core contracts: `IPackageProvider`, `IStorageProvider`, `IStateStore`, `ICredential`, `IReporter`, and `GeneratorState` schema |
| `src/VpmListingGenerator/Configuration/` | TOML loading (`ConfigLoader`), strongly typed config records, and `ConfigException` |
| `src/VpmListingGenerator/Auth/` | Named credential registry (`CredentialResolver`) and built-in credential implementations (`github-token`, `github-app`, `http-header`, `s3`) |
| `src/VpmListingGenerator/Zip/` | `HttpRangeStream`, `RemoteZipPackageReader`, and `HashingStream` |
| `src/VpmListingGenerator/Vpm/` | `PackageMetadata` parsing, `SemVerComparer`, and atomic `VpmIndexAssembler` |
| `src/VpmListingGenerator/Providers/GitHub/` | `GitHubReleasesProvider`, `GitHubApiClient`, and `GitHubSourceState` |
| `src/VpmListingGenerator/Providers/Local/` | `LocalDirectoryProvider` |
| `src/VpmListingGenerator/Storages/` | `PassthroughStorage`, `S3Storage`, `FilesystemStorage`, and `KeyTemplateRenderer` |
| `src/VpmListingGenerator/State/` | `FileStateStore`, `S3StateStore`, `NullStateStore`, and `BaselineIndexLoader` |
| `src/VpmListingGenerator/Pipeline/` | `ListingBuildPipeline`, `IntegrityChecker`, `ConfigHasher`, and `ConsoleReporter` |
| `src/VpmListingGenerator/Cli/` | `System.CommandLine` commands (`validate`, `build`) and composition root (`RuntimeBuilder`) |
| `tests/VpmListingGenerator.UnitTests/` | In-memory unit tests covering config, auth, range streaming, SemVer, S3 settings, and pipeline logic |
| `tests/VpmListingGenerator.IntegrationTests/` | Localhost `MockGitHubServer` end-to-end tests and Docker-based S3 tests (`rustfs/rustfs` via Testcontainers) |

## Core Abstractions

### `IPackageProvider` & `IPackageProviderFactory`

Defined in `Abstractions/PackageProvider.cs`.

- Exposes `SourceId`, `Type`, `ConfigHash`, `CanEverProvideOriginUrl`, `StorageName`, and optional `HashMismatchPolicyOverride`.
- `DiscoverAsync(context, ct)` yields `PackageArtifact` records containing:
  - Identity & cache keys: `SourceId`, `ArtifactKey`, `Fingerprint`, `FileName`, `Size`, `KnownSha256`.
  - Origin metadata: `OriginUrl`, `OriginAccess` (`None`, `Public`, or `Authenticated`).
  - Lazy accessors: `ReadPackageJsonAsync` (metadata extraction) and `OpenContentStreamAsync` (full archive stream, only called when hashing a missing digest or uploading to hosting storage).

### `IStorageProvider` & `IStorageProviderFactory`

Defined in `Abstractions/StorageProvider.cs`.

- Exposes `StorageId`, `Type`, `ConfigHash`, and `RequiresOriginUrl`.
- `PublishAsync(context, ct)` returns a `PublishedAsset` with the final public `Uri`, resolved `Sha256`, and optional opaque metadata.
- Compatibility is enforced at two layers:
  - **Static (pre-IO)**: `ListingBuildPipeline.ValidateConfiguration()` rejects any pair where `!provider.CanEverProvideOriginUrl && storage.RequiresOriginUrl` (for example, `local` + `passthrough`).
  - **Runtime**: `PassthroughStorage` rejects artifacts with `OriginAccess == OriginUrlAccess.Authenticated` unless `allow_authenticated_origin = true` is explicitly configured.

### `ICredential`, `ICredentialFactory`, & `ICredentialResolver`

Defined in `Abstractions/Credentials.cs` and implemented in `Auth/CredentialResolver.cs`.

- `[auth.<name>]` profiles are instantiated lazily as singletons per build with circular-dependency detection.
- Consumers request typed capability interfaces (`IGitHubCredential`, `IHttpRequestAuthenticator`, `IS3Credential`) rather than concrete credential types; mismatches fail fast with `ConfigException`.
- Secrets are read exclusively from environment variables (never stored in TOML) and are intentionally excluded from `ConfigHash` and persisted state.

### `IStateStore` & `IProviderStateAccessor`

Defined in `Abstractions/StateStore.cs`.

- `IStateStore` loads and persists `GeneratorState` (`FileStateStore`, `S3StateStore`, or `NullStateStore`).
- `IProviderStateAccessor` gives each source a typed, opaque `JsonNode` slot inside `state.json` without leaking provider-specific types into `Pipeline/` or `Abstractions/`.

## Build Pipeline Flow

`ListingBuildPipeline.RunAsync` executes 10 ordered steps:

```mermaid
flowchart TD
    S1["1. Load TOML & compose runtime"] --> S2["2. Static capability validation"]
    S2 --> S3["3. Load state (+ optional baseline index)"]
    S3 --> S4["4. Concurrent source discovery (provider state / ETag)"]
    S4 --> S5["5. Concurrent artifact inspection (positive & negative cache)"]
    S5 --> S6["6. Global duplicate name@version check"]
    S6 --> S7["7. Integrity ledger verification"]
    S7 --> S8["8. Concurrent publish (with publication cache)"]
    S8 --> S9["9. Deterministic assembly & atomic write of index.json"]
    S9 --> S10["10. Mark-and-sweep state save (integrity retained)"]
```

1. **Load & compose**: `ConfigLoader` parses `vpm-listing.toml`; `RuntimeBuilder` constructs credential resolver, storages, providers, and state store.
2. **Static validation**: `ValidateConfiguration()` checks for duplicate `SourceId`, unknown storage references, and incompatible provider/storage pairs before any network call.
3. **Load state**: Loads `GeneratorState` (or starts empty on `--force-refresh`). If `--baseline-index` is given, `BaselineIndexLoader` seeds missing `Integrity` entries from that `index.json`.
4. **Discover**: Runs `DiscoverAsync` concurrently per source (bounded by `max_concurrency`). A source's opaque `ProviderState` is passed in only when `ProviderType` and `ConfigHash` match the previous run.
5. **Inspect & cache**: Checks the core-managed artifact cache keyed by `(SourceId, ArtifactKey, Fingerprint)` for both `Valid` (positive) and `Ignored` (negative) results. On cache miss, calls `ReadPackageJsonAsync`. If `require_sha256` is enabled and `KnownSha256` is missing, computes SHA-256 via `HashingStream`—spooling remote archives to a temp file when publishing to a hosting storage so each archive is downloaded at most once.
6. **Conflict check**: Fails before any upload if two artifacts across any source(s) produce the same `name@version`.
7. **Integrity check**: `IntegrityChecker.VerifyAndComputeNextLedger` compares each package's SHA-256 against the ledger, distinguishing metadata-unchanged hash changes (possible silent asset replacement) from changes to both metadata and hash. Aborts before publishing if any entry violates `error` policy without `--allow-hash-change <name@version>`.
8. **Publish**: Runs `IStorageProvider.PublishAsync` concurrently. Skips uploading when the publication cache matches `(StorageId, StorageType, ConfigHash, name@version, sha256)`. If a storage computed SHA-256 during upload, it is backfilled into the artifact cache and integrity ledger.
9. **Assemble & write**: `VpmIndexAssembler` sorts versions in descending SemVer order (`SemVerComparer`) and writes `index.json` atomically via a temp file move.
10. **Save state**: Writes updated `GeneratorState` using mark-and-sweep GC for `Sources` and `Publications`, while keeping `Integrity` append/update-only so removed releases are still remembered.

## Key Subsystems & Invariants

### Partial ZIP Reading (`Zip/`)

- `HttpRangeStream` implements a read-only seekable stream over HTTP `Range` requests:
  - Prefetches the trailing 64 KiB (`tailPrefetchSize`) to capture the End of Central Directory (EOCD) and usually the entire Central Directory in one request.
  - Fetches subsequent misses in minimum 16 KiB chunks (`minChunkSize`) backed by an in-memory chunk cache.
- `RemoteZipPackageReader` opens `ZipArchive` directly over `HttpRangeStream` to extract root `package.json`. If the server does not honor `206 Partial Content` (`RangeNotSupportedException`), `GitHubReleasesProvider` falls back to downloading the full stream into a temp file.

### GitHub Provider & Authentication (`Providers/GitHub/`, `Auth/GitHubAppCredential.cs`)

- **Authorization-header isolation**: `RuntimeBuilder` maintains three distinct `HttpClient` instances:
  - `_apiClient` — GitHub REST API calls (carries `Authorization`).
  - `_noRedirectClient` (`AllowAutoRedirect = false`) — resolves 302 presigned asset URLs without forwarding `Authorization` to redirected CDN/object storage hosts.
  - `_cdnClient` — clean client for presigned `Range` and full-download requests (never attaches `Authorization`).
- **Cache-preserving `ConfigHash`**: `GitHubReleasesProvider.ConfigHash` hashes only `repo` and `api_base_url`—excluding `include_prereleases`, `asset_pattern`, and auth credentials. `GitHubSourceState` caches unfiltered non-draft releases so changing local filters or rotating tokens does not invalidate ETag caches.
- **`GitHubAppCredential`**: Mints short-lived RS256 JWTs, caches repository installation IDs and installation access tokens (with a 5-minute refresh buffer) behind per-key `SemaphoreSlim` locks to avoid duplicate token requests under concurrency, and delegates to `fallback_auth` when the app is not installed on a repo (HTTP 404).

### 3-Layer State Schema (`GeneratorState`)

```text
GeneratorState (schemaVersion = 1)
├── integrity      { "name@version": { sha256, metadataSha256, sourceId, firstSeenAt, lastUpdatedAt } }
│                  (append/update-only; never GC'd)
├── sources        { "<sourceId>": { providerType, configHash, providerState, artifacts } }
│                  (providerState is opaque JSON; artifacts holds Valid + Ignored fingerprint cache)
└── publications   { "<storageId>": { storageType, configHash, entries: { "name@version": { sha256, url, metadata } } } }
```

### S3 / Cloudflare R2 Compatibility (`Storages/S3Storage.cs`, `State/S3StateStore.cs`)

- Configures `RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED` and `DisableDefaultChecksumValidation = true` for Cloudflare R2 compatibility with `AWSSDK.S3` v4+.
- Sets `DisablePayloadSigning = true` only for `https://` endpoints (via `S3Storage.IsHttpsEndpoint`), because `AWSSDK.S3` rejects `DisablePayloadSigning = true` over plain `http://`.

## Adding a New Extension

To add a new package provider, storage backend, or credential type:

1. Implement the corresponding contract and factory under `Providers/`, `Storages/`, or `Auth/`:
   - Package provider: `IPackageProvider` + `IPackageProviderFactory`
   - Storage backend: `IStorageProvider` + `IStorageProviderFactory`
   - Credential: `ICredential` (plus relevant capability interface) + `ICredentialFactory`
2. Register the factory in `RuntimeBuilder.CreatePipeline` (`Cli/RuntimeBuilder.cs`).
3. Add unit tests in `tests/VpmListingGenerator.UnitTests/` and, if external protocol behavior is involved, integration tests in `tests/VpmListingGenerator.IntegrationTests/`.

## Testing Strategy

- **`VpmListingGenerator.UnitTests`**: Uses pure in-memory helpers in `Fakes/TestHelpers.cs` (`MockHttpMessageHandler`, `InMemoryStateStore`, `FakePackageProvider`, `FakeStorageProvider`, `FakeS3Proxy`, `TestZipBuilder`) for fast deterministic tests.
- **`VpmListingGenerator.IntegrationTests`**:
  - `MockGitHubServer` (real localhost `HttpListener`) exercises ETag `304`, `302` redirects rejecting leaked `Authorization` headers, and HTTP `206` byte-range serving.
  - `S3ContainerFixture` runs `rustfs/rustfs` via Testcontainers (`[Trait("Category", "Docker")]`) to verify real S3 uploads and state persistence.
