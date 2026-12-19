# VPM Listing Generator

A `.NET 11` CLI tool that aggregates VPM/UPM package ZIPs from GitHub Releases (public and private) and local directories into a deterministic `index.json` repository.

## Features

- **Partial ZIP reads via HTTP `Range`**: Uses `HttpRangeStream` (64KB tail prefetch + chunk cache) with `ZipArchive` to extract root `package.json` without downloading multi-MB archives.
- **Zero-download SHA-256**: Reads GitHub Release asset `digest` (`sha256:...`) directly, with streaming fallback (`HashingStream`) when missing.
- **302 auth-header safety**: Resolves GitHub presigned asset URLs with `AllowAutoRedirect = false` so `Authorization` headers are never forwarded to object storage/CDN endpoints.
- **Named credential registry (`[auth.<name>]`)**: Supports `github-token`, `github-app` (JWT + cached installation tokens with concurrent deduplication and `fallback_auth`), `http-header`, and `s3`.
- **Decoupled storage backends (`[storages.<name>]`)**: `passthrough` (direct public URLs), `s3` (Cloudflare R2 / S3-compatible with R2 compatibility flags and `{sha256:8}` key templates), and `filesystem`.
- **3-layer incremental cache (`state.json`)**: Opaque per-provider state (e.g., GitHub `ETag`/`304`), platform-agnostic positive/negative artifact caches, and publication caches with mark-and-sweep GC.
- **Supply-chain integrity ledger**: Append/update-only record of seen `name@version -> sha256` hashes with `warn` / `error` / `ignore` policies, `--allow-hash-change <name@version>`, and `--baseline-index`.

## Usage

See [examples/vpm-listing.toml](examples/vpm-listing.toml) for a complete configuration example.

```bash
# Validate configuration, credentials, and source/storage compatibility
vpm-listing validate -c vpm-listing.toml

# Build index.json
vpm-listing build -c vpm-listing.toml -o ./dist/index.json

# Strict tamper protection with optional baseline index
vpm-listing build -c vpm-listing.toml -o ./dist/index.json \
  --on-hash-mismatch error \
  --baseline-index ./prev/index.json

# Approve a legitimate repackage for one exact version
vpm-listing build -c vpm-listing.toml -o ./dist/index.json \
  --allow-hash-change com.example.pkg@1.2.0
```

## Development & Testing

```bash
dotnet build VpmListingGenerator.slnx
dotnet test --solution VpmListingGenerator.slnx --filter-not-trait "Category=Docker"

# Run Docker-based RustFS S3 integration tests (requires running Docker daemon)
dotnet test --project tests/VpmListingGenerator.IntegrationTests --filter-trait "Category=Docker"
```
