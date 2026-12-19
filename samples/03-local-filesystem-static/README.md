# Local Directory + Filesystem Static Output

Builds a VPM repository from local `.zip` archives and copies them into `./dist/packages` alongside `./dist/index.json`, ready to deploy to a static host (such as GitHub Pages or Nginx).

> **Note:** `local` sources have no public origin URL, so they cannot use `passthrough` storage. Assign a `filesystem` or `s3` storage backend instead.

## Expected Directory Layout

```text
.
├── vpm-listing.toml
└── packages/
    └── com.example.tool-1.0.0.zip
```

Running `build` produces:

```text
dist/
├── index.json
└── packages/
    └── com.example.tool/
        └── 1.0.0/
            └── com.example.tool-1.0.0.zip
```

## Run

No environment variables are required.

```bash
vpm-listing validate -c vpm-listing.toml
vpm-listing build -c vpm-listing.toml -o ./dist/index.json
```

Deploy the contents of `./dist/` so `index.json` and `packages/` match `[listing].url` and `[storages.pages].public_base_url`.
