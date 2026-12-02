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
bootstrap="$root/bootstrap"
auto_config(){
    [[ -d "$bootstrap" && ! -L "$bootstrap" &&
        "$(stat -c '%u:%a' -- "$bootstrap")" = "$(id -u):700" &&
        -f "$bootstrap/generated" && ! -L "$bootstrap/generated" &&
        -f "$bootstrap/env.sh" && ! -L "$bootstrap/env.sh" &&
        "$(stat -c '%u:%a' -- "$bootstrap/env.sh")" = "$(id -u):600" ]] ||
        die "Incomplete or non-private bootstrap; inspect $bootstrap."
    # This is our generated, owner-only local shell configuration.
    source "$bootstrap/env.sh"
}
if [[ -e "$bootstrap" || -L "$bootstrap" ]]; then
    case "${1:-help}" in init|help) ;; *) auto_config ;; esac
fi
# Distinct compose projects for the automatic stand; never reuse the
# previous manually provisioned realm or database by accident.
if [[ -f "$bootstrap/generated" && "${1:-help}" != init && "${1:-help}" != help ]]; then
    [[ "$LOCUS_DEV_SUBJECT" =~ ^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$ ]] ||
        die "Invalid generated subject."
    project="locus-playtest-${LOCUS_DEV_SUBJECT//-/}"
    db_compose(){ docker compose -p "$project-db" -f "$repo/infra/dev/compose.yaml" "$@"; }
    id_compose(){ docker compose -p "$project-identity" -f "$repo/infra/identity/compose.yaml" "$@"; }
fi
self="$repo/infra/dev/stand.sh"
export LOCUS_DEV_ROOT="$root"
case "${1:-help}" in
    init)
        local_docker
        private_dir "$root"
        [[ ! -e "$bootstrap" && ! -L "$bootstrap" ]] || die "Bootstrap already exists; do not regenerate it over existing volumes."
        [[ -z "$(find "$root" -mindepth 1 -maxdepth 1 -print -quit)" ]] ||
            die "Use an empty private root for automatic setup; do not reuse manual data."
        python3 "$repo/infra/dev/bootstrap.py" "$root"
        printf 'Generated private setup: %s\n' "$bootstrap"
        printf 'Next: bash infra/dev/stand.sh trust-linux; trust only ca.crt on Windows.\n'
        ;;
    trust-linux)
        auto_config
        # Explicit command only. Trust the generated public CA, never the
        # signing key or a remotely supplied certificate.
        [[ -f "$bootstrap/ca.crt" && ! -L "$bootstrap/ca.crt" ]] || die "Missing CA."
        fingerprint="$(openssl x509 -in "$bootstrap/ca.crt" -noout -fingerprint -sha256 | cut -d= -f2 | tr -d :)"
        [[ "$fingerprint" =~ ^[A-F0-9]{64}$ ]] || die "Invalid CA fingerprint."
        printf 'Installing local playtest CA SHA-256: %s\n' "$fingerprint"
        sudo install -m 0644 "$bootstrap/ca.crt" "/usr/local/share/ca-certificates/locus-playtest-$fingerprint.crt"
        sudo update-ca-certificates
        ;;
    prepare)
        auto_config
        db_env
        local_docker
        [[ -f "$dll" && -x "$build/locus_worker_fixture" ]] || die "Run stand.sh build first."
        images
        [[ "$LOCUS_DEV_SUBJECT" =~ ^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$ &&
           "$LOCUS_DEV_DEMO_REQUEST" =~ ^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$ ]] ||
            die "Invalid generated identities."
        # Single bootstrap writer. Kernel releases this lock on failure.
        exec 9>"$bootstrap/prepare.lock"
        flock -n 9 || die "Another preparation is running."
        bash "$self" services
        bash "$self" storage
        bash "$self" migrate
        for ((n=0;n<120;n++)); do
            if curl --fail --silent --max-time 3 "$Auth__Issuer/.well-known/openid-configuration" >/dev/null; then break; fi
            sleep 1
        done
        ((n<120)) || die "Keycloak discovery failed; check the service and Linux CA trust."
        # Only in the generated disposable DB. Match exact immutable
        # subject, issuer, active account and expected handle. A duplicate
        # or disabled user fails via the existing strict provision command.
        ensure_player(){
            local subject="$1" name="$2" found
            [[ "$subject" =~ ^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$ ]] ||
                die "Invalid generated subject."
            [[ "$name" == TestPlayer || "$name" == TestPlayer2 ]] || die "Invalid generated name."
            found="$(db_compose exec -T postgres psql -X -qAt -v ON_ERROR_STOP=1 -U locus -d locus -c "
                SELECT p.id FROM player_identities i JOIN players p ON p.id=i.player_id
                WHERE i.issuer='https://127.0.0.1:5444/realms/locus'
                  AND i.subject='$subject' AND p.active AND p.display_name='$name'")"
            if [[ -z "$found" ]]; then
                found="$(bash "$self" provision "$subject" "$name")"
            fi
            [[ "$found" =~ ^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$ ]] ||
                die "Unexpected provisioning result."
            printf '%s\n' "$found"
        }
        player="$(ensure_player "$LOCUS_DEV_SUBJECT" TestPlayer)"
        if [[ -n "${LOCUS_DEV_SECOND_SUBJECT:-}" ]]; then
            [[ "$LOCUS_DEV_SECOND_SUBJECT" != "$LOCUS_DEV_SUBJECT" ]] || die "Duplicate generated subject."
            second_player="$(ensure_player "$LOCUS_DEV_SECOND_SUBJECT" TestPlayer2)"
            [[ "$second_player" != "$player" ]] || die "Duplicate generated player."
            printf 'Second player UUID: %s\nSecond login file: %s\n' "$second_player" "$bootstrap/login2.txt"
        else
            printf '%s\n' "Existing single-account bootstrap: provision a second identity manually (see README)."
        fi
        demo="$bootstrap/demo"
        archive="$demo/online-test.locuspack"
        if [[ ! -e "$demo" ]]; then
            private_dir "$demo"
            "$build/locus_worker_fixture" --playable "$demo"
        fi
        [[ -f "$archive" && ! -L "$archive" ]] || die "Incomplete demo generation; inspect $demo."
        digest="$(sha256sum "$archive" | cut -d ' ' -f 1)"
        bytes="$(stat -c %s "$archive")"
        dotnet "$dll" publication-queue enqueue-file "$player" "$LOCUS_DEV_DEMO_REQUEST" "$archive" "$digest" "$bytes"
        printf 'Player UUID: %s\nLogin file: %s\nStart scheduler and API in two terminals.\n' "$player" "$bootstrap/login.txt"
        ;;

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
        if [[ -f "$bootstrap/generated" ]]; then
            # Keycloak's unprivileged container user reads group 0 files.
            # Only the generated identity files (not the API key) are shared.
            sudo chgrp 0 "$LOCUS_IDENTITY_TLS_DIR" "$LOCUS_IDENTITY_TLS_DIR/tls.key" "$LOCUS_DEV_REALM_FILE"
            chmod 0750 "$LOCUS_IDENTITY_TLS_DIR"
            chmod 0640 "$LOCUS_IDENTITY_TLS_DIR/tls.key" "$LOCUS_DEV_REALM_FILE"
            chmod 0644 "$LOCUS_IDENTITY_TLS_DIR/tls.crt"
        fi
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
    ranking)
        db_env
        dotnet "$dll" ranking "${@:2}"
        ;;
    refresh-ranking)
        db_env
        dotnet "$dll" refresh-ranking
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
        dotnet "$dll" publication-queue enqueue-file "$2" "$(cat /proc/sys/kernel/random/uuid)" "$archive" "$digest" "$bytes"
        printf 'Playable source pack: %s\n' "$archive"
        ;;
    api)
        db_env
        : "${LOCUS_DEV_API_CERT:?Set LOCUS_DEV_API_CERT to the trusted PEM certificate}"
        : "${LOCUS_DEV_API_KEY:?Set LOCUS_DEV_API_KEY to the private PEM key}"
        [[ -f "$LOCUS_DEV_API_CERT" && -f "$LOCUS_DEV_API_KEY" ]] || die "API TLS files missing."
        export ASPNETCORE_Kestrel__Certificates__Default__Path="$LOCUS_DEV_API_CERT"
        export ASPNETCORE_Kestrel__Certificates__Default__KeyPath="$LOCUS_DEV_API_KEY"
        case "${LOCUS_DEV_HTTP_PUBLICATION:-0}" in
            0) export Publication__HttpEnabled=false ;;
            1) export Publication__HttpEnabled=true ;;
            *) die "LOCUS_DEV_HTTP_PUBLICATION must be 0 or 1." ;;
        esac
        export Attempts__HttpEnabled=true Delivery__HttpEnabled=true
        exec dotnet "$dll" --urls https://127.0.0.1:5445
        ;;
    scheduler)
        db_env
        images
        case "${LOCUS_DEV_AUTO_RANK:-0}" in
            0|1) export LOCUS_PRIVATE_AUTO_RANK="${LOCUS_DEV_AUTO_RANK:-0}" ;;
            *) die "LOCUS_DEV_AUTO_RANK must be 0 or 1." ;;
        esac
        exec dotnet "$dll" queues run "$stage" "$input"
        ;;
    object)
        [[ $# -ge 2 ]] || die "Usage: stand.sh object inventory|reference-audit|reap-pending|scrub|quarantine-orphans|sweep-orphans|restore-orphan ..."
        case "$2" in
            reference-audit|quarantine-orphans|sweep-orphans) db_env ;;
            inventory|reap-pending|scrub|restore-orphan) ;;
            *) die "Unsupported maintenance command." ;;
        esac
        exec dotnet "$dll" object "${@:2}"
        ;;
    queue-status)
        db_env
        exec dotnet "$dll" queues status
        ;;
    status)
        db_env
        local_docker
        db_compose ps -a
        id_compose ps -a
        if mountpoint -q "$stage"; then
            printf '%s\n' "Stage mounted: $stage"
        else
            printf '%s\n' "Stage not mounted: $stage"
        fi
        failed=0
        if curl --fail --silent --show-error --max-time 5 "$Auth__Issuer/.well-known/openid-configuration" >/dev/null; then
            printf '%s\n' "Identity HTTPS discovery: OK"
        else
            failed=1
        fi
        printf '%s\n' "API readiness (including schema):"
        if curl --fail --silent --show-error --max-time 5 https://127.0.0.1:5445/health/ready; then
            printf '\n'
        else
            failed=1
        fi
        printf '%s\n' "Queue and storage status:"
        if ! dotnet "$dll" queues status; then failed=1; fi
        printf '%s\n' "Scheduler: inspect its foreground terminal for job results/errors."
        exit "$failed"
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
        printf '%s\n' "init | trust-linux | build | prepare | api | scheduler | status | queue-status | object COMMAND | stop-services | unmount --scheduler-stopped" "Manual setup: services | storage | migrate | refresh-ranking | ranking revision UUID rank|unrank | ranking score UUID approve|publish|revoke | provision SUBJECT NAME | demo PLAYER_UUID"
        ;;
    *) die "Unknown command; use help." ;;
esac
