# Multi-Source Hybrid Listing

Combines public GitHub Releases, a private GitHub repository, and a local directory into a single `index.json` using per-source `storage`, `auth`, and `on_hash_mismatch` overrides.

## How It Works

- **`[build.default_auth]`** sets `github_org_a` (GitHub App) as the default GitHub credential, with `fallback_auth = "github_public"` when the app is not installed on a repo.
- **`vrchat/packages`** overrides `auth = "github_public"`, `storage = "passthrough"`, and `include_prereleases = false`.
- **`internal-sdk`** (`org-a/private-sdk`) inherits the default GitHub App auth, mirrors assets to `r2`, and enforces `on_hash_mismatch = "error"`.
- **`./local-packages`** reads local ZIP files and uploads them to `r2`.

## Environment Variables

| Variable | Description |
| --- | --- |
| `ORG_A_GH_APP_ID` | Numeric GitHub App ID for `org-a` |
| `ORG_A_GH_APP_KEY` | Inline PEM private key or path to a `.pem` file |
| `GITHUB_TOKEN` | GitHub PAT or token used by `github_public` |
| `R2_ACCESS_KEY_ID` | R2 API token Access Key ID |
| `R2_SECRET_ACCESS_KEY` | R2 API token Secret Access Key |

## Run

```bash
vpm-listing validate -c vpm-listing.toml
vpm-listing build -c vpm-listing.toml -o ./dist/index.json
```

If `internal-sdk` has an intentional repackage for a specific version, allow that exact version for the build:

```bash
vpm-listing build -c vpm-listing.toml -o ./dist/index.json \
  --allow-hash-change com.example.sdk@1.2.0
```
