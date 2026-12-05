#!/usr/bin/env bash
# Private Linux/WSL developer launcher. Production and recovery use the
# explicitly pinned deployment/stand commands, not automatic updates.
set -euo pipefail
repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
mode="${1:-build}"
if [[ $# -gt 1 || ! "$mode" =~ ^(build|api|scheduler)$ ]]; then
    printf '%s\n' "Usage: bash build_and_run.sh [build|api|scheduler]" >&2
    exit 2
fi
if [[ "$(uname -s)" != Linux || "$(id -u)" == 0 ]]; then
    printf '%s\n' "Use a non-root Linux/WSL account." >&2
    exit 1
fi
if [[ "${LOCUS_SKIP_PULL:-0}" != 1 ]]; then
    changes="$(git -C "$repo" status --porcelain)"
    if [[ -n "$changes" ]]; then
        printf '%s\n' "Local changes detected; commit them or explicitly use LOCUS_SKIP_PULL=1." >&2
        exit 1
    fi
    git -C "$repo" pull --ff-only
fi
printf 'LOCUS-Online commit: %s\n' "$(git -C "$repo" rev-parse HEAD)"
# Do not recreate the private root, migrate a database, or restart other
# processes implicitly. Stop the old API/scheduler before rebuilding.
bash "$repo/infra/dev/stand.sh" build
if [[ "$mode" != build ]]; then
    exec bash "$repo/infra/dev/stand.sh" "$mode"
fi
