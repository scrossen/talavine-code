#!/usr/bin/env bash
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
cd "$repo_root"
# global.json selects the SDK. Install a compatible SDK first.
# Desktop workload requirements are documented in docs/building.md.
exec dotnet "$@"
