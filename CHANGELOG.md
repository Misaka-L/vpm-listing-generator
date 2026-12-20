# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.1.0-test.2026.12.20-15.21] - 2026-12-20

### Added

- `vpm-listing` CLI (`.NET 11`) with `validate` and `build` commands to aggregate VPM/UPM package ZIPs into a deterministic VPM repository `index.json`.
- Partial remote ZIP inspection using HTTP `Range` requests to read `package.json` metadata without downloading full archives.
- Package providers:
  - `github` — GitHub Releases (public and private repositories, including GitHub Enterprise Server)
  - `local` — Local directory of `.zip` package archives
- Storage backends:
  - `passthrough` — Direct origin download URLs without mirroring
  - `s3` — Mirroring to Cloudflare R2 or any S3-compatible object storage with configurable `key_template`
  - `filesystem` — Copying package ZIPs into a local output directory alongside `index.json`
- Authentication profiles supporting GitHub App (`github-app`), GitHub token, custom HTTP headers, and S3 credentials.
- Incremental build state caching and integrity checking via local state files, S3-compatible storage, or a baseline `index.json`.
- `.NET` tool packaging (`vpm-listing` / `VpmListingGenerator`) and single-file binary publishing for `linux-x64`, `win-x64`, and `osx-arm64`.
- Usage guides (`docs/usage/`) and ready-to-use configuration samples (`samples/`).

[Unreleased]: https://github.com/Misaka-L/vpm-listing-generator/compare/v0.1.0-test.2026.12.20-15.21...HEAD
[0.1.0-test.2026.12.20-15.21]: https://github.com/Misaka-L/vpm-listing-generator/releases/tag/v0.1.0-test.2026.12.20-15.21
