# Public GitHub Releases (Passthrough)

Aggregates public GitHub Releases directly into `index.json` without mirroring the ZIP archives. Download URLs point straight to GitHub Releases.

## What's in `vpm-listing.toml`

- Uses the default `passthrough` storage backend (no external bucket required).
- Stores incremental state locally in `.vpm-state.json`.
- Enables pre-releases globally (`include_prereleases = true`) while opting `vrchat/packages` out (`include_prereleases = false`).

## Environment Variables

- `GITHUB_TOKEN` *(optional, recommended)* — Automatically picked up if set to avoid anonymous GitHub API rate limits.

## Run

```bash
export GITHUB_TOKEN="ghp_..."

vpm-listing validate -c vpm-listing.toml
vpm-listing build -c vpm-listing.toml -o ./dist/index.json
```

Publish `./dist/index.json` to any static host (for example, GitHub Pages) matching `[listing].url`.
