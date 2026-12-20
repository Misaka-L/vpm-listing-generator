# VPM Listing Generator

A `.NET 11` CLI (`vpm-listing`) that aggregates VPM/UPM package ZIPs into a deterministic VPM repository `index.json`.

Instead of downloading entire multi-MB archives just to inspect metadata, it reads each remote ZIP's `package.json` using HTTP `Range` requests—fetching only a small portion of each file.

## Supported Package Providers

- **`github`** — GitHub Releases (public and private repositories, including GitHub Enterprise Server)
- **`local`** — Local directory of `.zip` package archives

## Supported Storage Backends

- **`passthrough`** — Uses each source's direct origin download URL without mirroring files
- **`s3`** — Mirrors package ZIPs to Cloudflare R2 or any S3-compatible object storage
- **`filesystem`** — Copies package ZIPs into a local output directory served alongside `index.json`

## Quick Start

**Prerequisites:** `.NET 11 SDK`.

Install as a global .NET tool:

```bash
dotnet tool install -g VpmListingGenerator
vpm-listing --help
```

Or run directly from source:

```bash
dotnet run --project src/VpmListingGenerator -- <command> [options]
```

Or publish a standalone binary (named `vpm-listing`) and invoke it directly.

### Example 1: Public GitHub Releases (direct links)

Create `vpm-listing.toml`:

```toml
[listing]
id = "com.example.vpm"
name = "My VPM Listing"
author = "Example Team"
url = "https://vpm.example.com/index.json"

[[sources]]
type = "github"
repo = "vrchat/packages"
```

When omitted, `storage` defaults to `passthrough`, and `github` sources automatically read `GITHUB_TOKEN` from the environment if set.

```bash
export GITHUB_TOKEN="ghp_..."

vpm-listing validate -c vpm-listing.toml
vpm-listing build -c vpm-listing.toml -o ./dist/index.json
```

### Example 2: Private GitHub Releases mirrored to Cloudflare R2

```toml
[listing]
id = "com.example.vpm"
name = "My Private Listing"
author = "Example Team"
url = "https://vpm.example.com/index.json"

[auth.github_org]
type = "github-app"
app_id_env = "GH_APP_ID"
private_key_env = "GH_APP_PRIVATE_KEY" # inline PEM or path to .pem file

[auth.r2]
type = "s3"
access_key_id_env = "R2_ACCESS_KEY_ID"
secret_access_key_env = "R2_SECRET_ACCESS_KEY"

[storages.r2]
type = "s3"
endpoint = "https://YOUR_ACCOUNT_ID.r2.cloudflarestorage.com"
bucket = "vpm-packages"
region = "auto"
force_path_style = true
public_base_url = "https://packages.example.com"
key_template = "packages/{name}/{version}/{name}-{version}-{sha256:8}.zip"
auth = "r2"

[[sources]]
type = "github"
repo = "my-org/private-sdk"
auth = "github_org"
storage = "r2"
```

```bash
export GH_APP_ID="123456"
export GH_APP_PRIVATE_KEY="/path/to/private-key.pem"
export R2_ACCESS_KEY_ID="..."
export R2_SECRET_ACCESS_KEY="..."

vpm-listing validate -c vpm-listing.toml
vpm-listing build -c vpm-listing.toml -o ./dist/index.json
```

## Samples

Ready-to-use scenario folders under [`samples/`](samples/), each containing a `vpm-listing.toml` and setup guide:

| Sample | Scenario |
| --- | --- |
| [01-public-github-passthrough](samples/01-public-github-passthrough/) | Public GitHub Releases with direct links and local state cache |
| [02-private-github-r2](samples/02-private-github-r2/) | Private GitHub repo via GitHub App, mirrored to R2 with private R2 state |
| [03-local-filesystem-static](samples/03-local-filesystem-static/) | Local ZIP directory copied alongside `index.json` for static hosting |
| [04-multi-source-hybrid](samples/04-multi-source-hybrid/) | Public GitHub, private GitHub, and local sources combined with per-source overrides |

## Documentation

- [Configuration Reference](docs/usage/configuration.md) — All `vpm-listing.toml` sections, providers, storages, auth profiles, and state options
- [CLI & Workflows](docs/usage/cli.md) — `validate` / `build` options, exit codes, GitHub Actions CI, and hash change policies
- [Architecture Overview](docs/dev/architecture.md) — Core abstractions, build pipeline, partial ZIP reads, state schema, and extension points

## Development & Testing

```bash
dotnet build VpmListingGenerator.slnx
dotnet test --solution VpmListingGenerator.slnx --filter-not-trait "Category=Docker"

# Run Docker-based S3 integration tests (requires running Docker daemon)
dotnet test --project tests/VpmListingGenerator.IntegrationTests --filter-trait "Category=Docker"
```
