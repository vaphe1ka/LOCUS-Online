#!/usr/bin/env bash
# Private developer convenience, not a production deployment or installer.
set -euo pipefail
umask 077
die(){ printf '%s\n' "$*" >&2; exit 1; }
repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)"
[[ "$(uname -s)" == Linux && "$(id -u)" != 0 ]] || die "Use a non-root Linux account."
root="${LOCUS_DEV_ROOT:-$HOME/.local/share/locus-dev}"
[[ "$root" = /* && "$root" != / && "$root" = "$(realpath -m -- "$root")" ]] || die "Use a canonical absolute private root."
[[ "$root" != "$repo" && "$root" != "$repo/"* && "$repo" != "$root/"* ]] || die "Keep the private root outside the checkout."
[[ "$root" != /mnt/* ]] || die "Use a native Linux filesystem, not a Windows drive mount."
build="$repo/build-online-dev"
dll="$repo/server/bin/Release/net10.0/Locus.Server.dll"
stage="$root/stage"
input="$root/input"
export LOCUS_OBJECT_ROOT="$root/objects"
export Auth__Issuer=https://127.0.0.1:5444/realms/locus
export Auth__Audience=https://api.locus.test
export LOCUS_WORKER_MODE=container
private_dir(){
    mkdir -p -- "$1"
    [[ ! -L "$1" && "$(stat -c '%u:%a' -- "$1")" = "$(id -u):700" ]] || die "Not a private owner-only directory: $1"
}
db_env(){
    : "${LOCUS_DEV_DB_PASSWORD:?Set LOCUS_DEV_DB_PASSWORD}"
    # Hex avoids connection-string quoting and accidental parameter injection.
    [[ "$LOCUS_DEV_DB_PASSWORD" =~ ^[a-fA-F0-9]{32,128}$ ]] || die "Use a random hex database password (openssl rand -hex 24)."
    export LOCUS_DEV_DB_PASSWORD
    export ConnectionStrings__Locus="Host=127.0.0.1;Port=5432;Database=locus;Username=locus;Password=$LOCUS_DEV_DB_PASSWORD"
}
local_docker(){
    # Worker adapter deliberately uses the local default socket, not a
    # remote Docker context or Docker Desktop's separate daemon namespace.
    unset DOCKER_HOST DOCKER_CONTEXT
    export DOCKER_HOST=unix:///var/run/docker.sock
    docker info >/dev/null
}
images(){
    local_docker
    export LOCUS_WORKER_IMAGE="$(docker image inspect --format '{{.Id}}' locus-worker-dev)"
    export LOCUS_MEDIA_IMAGE="$(docker image inspect --format '{{.Id}}' locus-media-dev)"
    [[ "$LOCUS_WORKER_IMAGE" =~ ^sha256:[a-f0-9]{64}$ && "$LOCUS_MEDIA_IMAGE" =~ ^sha256:[a-f0-9]{64}$ ]] || die "Build the pinned local images first."
}
db_compose(){ docker compose -p locus-dev-db -f "$repo/infra/dev/compose.yaml" "$@"; }
id_compose(){ docker compose -p locus-dev-identity -f "$repo/infra/identity/compose.yaml" "$@"; }
case "${1:-help}" in
    build)
        local_docker
        cmake -S "$repo" -B "$build" -DCMAKE_BUILD_TYPE=Release -DLOCUS_BUILD_APP=OFF -DLOCUS_BUILD_TESTS=ON
        cmake --build "$build" --target locus_worker locus_worker_fixture --parallel "${LOCUS_DEV_BUILD_JOBS:-2}"
        dotnet build "$repo/server/Locus.Server.csproj" -c Release
        mkdir -p "$build/image"
        cp "$build/locus_worker" "$build/image/"
        docker build -t locus-worker-dev -f "$repo/infra/worker/Dockerfile" "$build/image"
        docker build -t locus-media-dev -f "$repo/infra/worker/media.Dockerfile" "$repo"
        ;;
    services)
        db_env
        local_docker
        db_compose up -d --wait
        id_compose up -d
        printf '%s\n' "Keycloak: https://127.0.0.1:5444/admin/ (wait for discovery to respond)"
        ;;
    storage)
        private_dir "$root"
        private_dir "$LOCUS_OBJECT_ROOT"
        private_dir "$stage"
        private_dir "$input"
        if ! mountpoint -q "$stage"; then
            [[ -z "$(find "$stage" -mindepth 1 -maxdepth 1 -print -quit)" ]] || die "Stage is not empty."
            sudo mount -t tmpfs -o "size=384m,nr_inodes=1024,nosuid,nodev,noexec,mode=0700,uid=$(id -u),gid=$(id -g)" tmpfs "$stage"
        fi
        # Never clear leftovers automatically. The scheduler enforces its
        # own mount, path, container and running-claim checks.
        printf 'Private workspace: %s\n' "$root"
        ;;
    migrate)
        db_env
        dotnet "$dll" migrate
        ;;
    provision)
        db_env
        [[ $# == 3 ]] || die "Usage: stand.sh provision SUBJECT DISPLAY_NAME"
        dotnet "$dll" provision-player "$2" "$3"
        ;;
    demo)
        db_env
        [[ $# == 2 ]] || die "Usage: stand.sh demo PLAYER_UUID"
        [[ "$2" =~ ^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$ ]] || die "Expected server player UUID."
        private_dir "$root"
        private_dir "$LOCUS_OBJECT_ROOT"
        demo="$(mktemp -d "$root/demo.XXXXXXXX")"
        "$build/locus_worker_fixture" --playable "$demo"
        archive="$demo/online-test.locuspack"
        digest="$(sha256sum "$archive" | cut -d ' ' -f 1)"
        bytes="$(stat -c %s "$archive")"
        dotnet "$dll" object put "$archive" "$digest" "$bytes"
        dotnet "$dll" publication-queue enqueue "$2" "$(cat /proc/sys/kernel/random/uuid)" "$digest" "$bytes"
        printf 'Playable source pack: %s\n' "$archive"
        ;;
    api)
        db_env
        : "${LOCUS_DEV_API_CERT:?Set LOCUS_DEV_API_CERT to the trusted PEM certificate}"
        : "${LOCUS_DEV_API_KEY:?Set LOCUS_DEV_API_KEY to the private PEM key}"
        [[ -f "$LOCUS_DEV_API_CERT" && -f "$LOCUS_DEV_API_KEY" ]] || die "API TLS files missing."
        export ASPNETCORE_Kestrel__Certificates__Default__Path="$LOCUS_DEV_API_CERT"
        export ASPNETCORE_Kestrel__Certificates__Default__KeyPath="$LOCUS_DEV_API_KEY"
        export Attempts__HttpEnabled=true Delivery__HttpEnabled=true Publication__HttpEnabled=false
        exec dotnet "$dll" --urls https://127.0.0.1:5445
        ;;
    scheduler)
        db_env
        images
        exec dotnet "$dll" queues run "$stage" "$input"
        ;;
    stop-services)
        db_env
        local_docker
        id_compose stop
        db_compose stop
        ;;
    unmount)
        # Operator must stop the scheduler and reconcile containers first.
        [[ $# == 2 && "$2" == --scheduler-stopped ]] || die "Stop scheduler first; pass --scheduler-stopped."
        local_docker
        [[ -z "$(docker ps -aq --filter label=org.locus.worker=1)" ]] || die "Reconcile worker containers first."
        if mountpoint -q "$stage"; then sudo umount "$stage"; fi
        ;;
    help)
        printf '%s\n' "build | services | storage | migrate | provision SUBJECT NAME | demo PLAYER_UUID | api | scheduler | stop-services | unmount --scheduler-stopped"
        ;;
    *) die "Unknown command; use help." ;;
esac
