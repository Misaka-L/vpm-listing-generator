# Private GitHub Releases Mirrored to Cloudflare R2

Pulls release assets from a private GitHub repository using a GitHub App, mirrors them to a public Cloudflare R2 bucket, and stores incremental state in a separate private R2 bucket.

## Prerequisites

- **GitHub App** installed on the target repository with **`Contents: Read`** permission.
- **Two R2 buckets**:
  - `vpm-packages` — Public bucket (or custom domain) serving mirrored ZIP files.
  - `vpm-private-state` — **Private** bucket storing `state/vpm-state.json`. Never store state in a public package bucket.

## Environment Variables

| Variable | Description |
| --- | --- |
| `GH_APP_ID` | Numeric GitHub App ID |
| `GH_APP_PRIVATE_KEY` | Inline PEM private key or path to a `.pem` file |
| `R2_ACCESS_KEY_ID` | R2 API token Access Key ID |
| `R2_SECRET_ACCESS_KEY` | R2 API token Secret Access Key |

## Run

```bash
export GH_APP_ID="123456"
export GH_APP_PRIVATE_KEY="/path/to/private-key.pem"
export R2_ACCESS_KEY_ID="..."
export R2_SECRET_ACCESS_KEY="..."

vpm-listing validate -c vpm-listing.toml
vpm-listing build -c vpm-listing.toml -o ./dist/index.json
```

To seed hash integrity checks from an already deployed index on the first run:

```bash
vpm-listing build -c vpm-listing.toml -o ./dist/index.json \
  --on-hash-mismatch error \
  --baseline-index https://vpm.example.com/index.json
```
