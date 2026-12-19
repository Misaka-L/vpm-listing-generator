# Configuration Reference (`vpm-listing.toml`)

See also: [CLI & Workflows](cli.md) and the ready-to-use scenarios under [samples/](../../samples/).

## Config File Lookup

When running `vpm-listing`, the configuration file is resolved in this order:

1. `--config` / `-c` CLI option
2. `VPM_LISTING_CONFIG` environment variable
3. `./vpm-listing.toml`

Relative file paths inside the config are resolved relative to the config file's directory.

## `[listing]` (required)

Top-level metadata written to the generated `index.json`.

| Key | Required | Description |
| --- | --- | --- |
| `id` | Yes | Reverse-DNS identifier of the VPM repository (e.g. `"com.example.vpm"`) |
| `name` | Yes | Display name of the repository |
| `author` | Yes | Author or organization name |
| `url` | Yes | Public URL where `index.json` will be hosted |

## `[build]` (optional)

| Key | Default | Description |
| --- | --- | --- |
| `default_storage` | `"passthrough"` | Storage name used by sources that omit `storage` |
| `include_prereleases` | `true` | Global default for including pre-release versions |
| `on_hash_mismatch` | `"warn"` | Behavior when an existing `name@version` changes SHA-256: `"warn"`, `"error"`, or `"ignore"` |
| `require_sha256` | `true` | Compute SHA-256 by streaming archives when the provider does not supply a digest |
| `max_concurrency` | `4` | Maximum concurrent artifact operations (`>= 1`) |

Optional `[build.default_auth]` maps a component type (such as `github` or `s3`) to a default `[auth.<name>]` profile:

```toml
[build.default_auth]
github = "github_org"
s3 = "r2"
```

## Package Providers (`[[sources]]`)

Common optional keys for every source:

| Key | Default | Description |
| --- | --- | --- |
| `id` | Auto-generated | Custom source identifier (used in logs and state keys) |
| `storage` | `build.default_storage` | Target `[storages.<name>]` backend |
| `on_hash_mismatch` | `build.on_hash_mismatch` | Per-source override (`"warn"`, `"error"`, or `"ignore"`) |

### `type = "github"`

| Key | Required | Default | Description |
| --- | --- | --- | --- |
| `repo` | Yes | — | GitHub repository in `"owner/repo"` format |
| `auth` | No | `[build.default_auth].github` | Auth profile name, or `"none"` to force anonymous access. If both `auth` and `default_auth` are omitted, falls back to `GITHUB_TOKEN` env var when set |
| `include_prereleases` | No | `build.include_prereleases` | Include pre-releases (draft releases are always skipped) |
| `asset_pattern` | No | `"*.zip"` | Glob pattern (`*` and `?`) matching release asset filenames |
| `api_base_url` | No | `"https://api.github.com"` | Custom API endpoint (e.g., for GitHub Enterprise Server) |

### `type = "local"`

| Key | Required | Default | Description |
| --- | --- | --- | --- |
| `path` | Yes | — | Directory containing package ZIP files |
| `pattern` | No | `"*.zip"` | File search pattern |
| `recursive` | No | `false` | Search subdirectories recursively |

> `local` sources cannot use `passthrough` storage because they have no public origin URL. Assign an `s3` or `filesystem` storage instead.

## Storage Backends (`[storages.<name>]`)

### `type = "passthrough"`

Automatically defined under the name `"passthrough"` if `build.default_storage = "passthrough"` and not declared explicitly.

| Key | Default | Description |
| --- | --- | --- |
| `allow_authenticated_origin` | `false` | Allow emitting origin URLs that require authentication (e.g. private GitHub repos). Leave `false` unless consumers can authenticate directly |

### `type = "s3"`

Works with Cloudflare R2 and S3-compatible object stores.

| Key | Required | Default | Description |
| --- | --- | --- | --- |
| `endpoint` | Yes | — | S3 API endpoint URL (e.g. `https://YOUR_ACCOUNT_ID.r2.cloudflarestorage.com`) |
| `bucket` | Yes | — | Target bucket name |
| `public_base_url` | Yes | — | Public base URL used to build package download links in `index.json` |
| `region` | No | `"auto"` | Signing region (`"auto"` for Cloudflare R2) |
| `force_path_style` | No | `true` | Use path-style bucket URLs |
| `key_template` | No | `"{name}/{version}/{filename}"` | Object key template (see placeholders below) |
| `auth` | No | `[build.default_auth].s3` | Named `s3` auth profile. If omitted, checks `access_key_id_env` / `secret_access_key_env` keys on the storage table, or falls back to `S3_ACCESS_KEY_ID` / `AWS_ACCESS_KEY_ID` and `S3_SECRET_ACCESS_KEY` / `AWS_SECRET_ACCESS_KEY` |

### `type = "filesystem"`

Copies ZIPs into a local directory so they can be hosted alongside `index.json` (e.g. on GitHub Pages).

| Key | Required | Default | Description |
| --- | --- | --- | --- |
| `output_dir` | Yes | — | Local directory where package ZIPs are written |
| `public_base_url` | Yes | — | Public base URL matching `output_dir` |
| `key_template` | No | `"{name}/{version}/{filename}"` | Relative path template (see placeholders below) |

### `key_template` placeholders

| Placeholder | Value |
| --- | --- |
| `{name}` | Package `name` from `package.json` |
| `{version}` | Package `version` from `package.json` |
| `{filename}` | Original ZIP filename |
| `{sha256}` | Full lowercase SHA-256 hex digest (or `nosha` if unavailable) |
| `{sha256:N}` | First `N` characters of the SHA-256 digest (e.g. `{sha256:8}`) |

## Authentication (`[auth.<name>]`)

Config files reference **environment variable names only**—never commit secrets to TOML files.

### `type = "github-token"`

| Key | Default | Description |
| --- | --- | --- |
| `token_env` | `"GITHUB_TOKEN"` | Env var holding a GitHub PAT or pre-minted installation token |

### `type = "github-app"`

The GitHub App needs **`Contents: Read`** permission on target repositories.

| Key | Default | Description |
| --- | --- | --- |
| `app_id_env` | `"GITHUB_APP_ID"` | Env var holding the numeric GitHub App ID |
| `private_key_env` | `"GITHUB_APP_PRIVATE_KEY"` | Env var holding either inline PEM content or a path to a `.pem` file |
| `api_base_url` | `"https://api.github.com"` | Custom API endpoint (e.g., for GitHub Enterprise Server) |
| `fallback_auth` | — | Optional GitHub auth profile used when the app is not installed on a repo |

### `type = "s3"`

| Key | Default | Description |
| --- | --- | --- |
| `access_key_id_env` | `"S3_ACCESS_KEY_ID"` | Env var holding the access key ID |
| `secret_access_key_env` | `"S3_SECRET_ACCESS_KEY"` | Env var holding the secret access key |
| `session_token_env` | — | Optional env var holding a temporary session token |

### `type = "http-header"`

| Key | Required | Description |
| --- | --- | --- |
| `header` | Yes | HTTP header name (e.g. `"Authorization"` or `"PRIVATE-TOKEN"`) |
| `secret_env` | Yes | Env var holding the secret value |
| `value_prefix` | No | Optional prefix prepended to the secret (e.g. `"Bearer "`) |

## Incremental State (`[state]`)

State caches previously discovered releases, extracted `package.json` metadata, published objects, and known `name@version -> sha256` hashes.

### `type = "file"` (default)

| Key | Default | Description |
| --- | --- | --- |
| `path` | `".vpm-state.json"` | Path to the local state JSON file |

### `type = "s3"`

> **Security:** Store state in a **private** bucket, never in your public package bucket.

| Key | Required | Default | Description |
| --- | --- | --- | --- |
| `endpoint` | Yes | — | S3 API endpoint URL |
| `bucket` | Yes | — | Private bucket name |
| `region` | No | `"auto"` | Signing region |
| `force_path_style` | No | `true` | Use path-style bucket URLs |
| `key` | No | `"state/vpm-state.json"` | Object key for the state file |
| `auth` | No | `[build.default_auth].s3` | Named `s3` auth profile (falls back to `S3_ACCESS_KEY_ID` / `AWS_ACCESS_KEY_ID` and `S3_SECRET_ACCESS_KEY` / `AWS_SECRET_ACCESS_KEY`) |

### `type = "none"`

Disables loading and saving state.
