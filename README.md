# Douluo Local Edition — Stage 2 Source Snapshot

> **Temporary source backup. Not a complete product or an official public release.**
>
> **临时源码备份。不是完整成品，也不是正式公开发布版本。**

This repository preserves the server source snapshot from the project's local
Stage 2 delivery baseline (F07–F13 and the associated integration work). It does
not include the in-progress Stage 3 candidate. This snapshot is not affiliated
with the original game publisher.

Included: the C# server source, its in-repository admin page, and selected
build metadata. The preserved server files match the scoped local Stage 2
sources as exported.

Not included: any APK, third-party binaries or original game assets, production
configuration, save data, signing keys, deployment artifacts, or local test
fixtures and device-specific test code. The build metadata still references
local dependencies under `vendor/`; a clean clone is not a standalone build or
installation. No release archive, installer, or open-source license is included.
