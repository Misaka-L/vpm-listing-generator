# CLI & Workflows

See also: [Configuration Reference](configuration.md) and the ready-to-use scenarios under [samples/](../../samples/).

## Commands

### `vpm-listing validate`

Validates configuration syntax, credentials, and source/storage compatibility without building `index.json`.

| Option | Description |
| --- | --- |
| `-c, --config <path>` | Path to `vpm-listing.toml` (defaults to `$VPM_LISTING_CONFIG` or `./vpm-listing.toml`) |

### `vpm-listing build`

Generates `index.json` from all configured sources.

| Option | Default | Description |
| --- | --- | --- |
| `-c, --config <path>` | `$VPM_LISTING_CONFIG` or `./vpm-listing.toml` | Path to configuration file |
| `-o, --output <path>` | `./dist/index.json` | Output path for generated `index.json` |
| `--state-file <path>` | — | Override `[state]` to use this local JSON file |
| `--no-state` | `false` | Disable loading and saving incremental state |
| `--force-refresh` | `false` | Ignore cached state and re-inspect all artifacts |
| `--on-hash-mismatch <policy>` | Config value | Override policy: `warn`, `error`, or `ignore` |
| `--allow-hash-change <name@version>` | — | Allow SHA-256 change for one exact package version (repeatable) |
| `--baseline-index <path-or-url>` | — | Previous `index.json` used to seed missing hash entries in state |

## Exit Codes

| Code | Meaning |
| --- | --- |
| `0` | Success |
| `1` | Configuration, validation, or build error (including duplicate `name@version` or hash mismatch under `error` policy) |
| `130` | Cancelled |

## Workflows

### GitHub Actions CI

Cache `.vpm-state.json` between runs with `actions/cache`:

```yaml
- name: Restore state cache
  uses: actions/cache@v4
  with:
    path: .vpm-state.json
    key: vpm-state-${{ hashFiles('vpm-listing.toml') }}-${{ github.run_id }}
    restore-keys: |
      vpm-state-${{ hashFiles('vpm-listing.toml') }}-
      vpm-state-

- name: Validate & Build
  env:
    GITHUB_TOKEN: ${{ secrets.GITHUB_TOKEN }}
  run: |
    vpm-listing validate -c vpm-listing.toml
    vpm-listing build -c vpm-listing.toml -o ./dist/index.json
```

If you already have a private R2/S3 bucket, you can switch `[state]` to `type = "s3"` and skip the `actions/cache` step.

### Detecting & Approving Hash Changes

To fail CI whenever a previously published package version changes its SHA-256, seed from the currently deployed `index.json` (useful on the first run or when the state cache is cold) and pass `--on-hash-mismatch error`:

```bash
vpm-listing build -c vpm-listing.toml -o ./dist/index.json \
  --on-hash-mismatch error \
  --baseline-index https://vpm.example.com/index.json
```

If a repackage is intentional, allow that exact version for the build:

```bash
vpm-listing build -c vpm-listing.toml -o ./dist/index.json \
  --on-hash-mismatch error \
  --allow-hash-change com.example.pkg@1.2.0
```
