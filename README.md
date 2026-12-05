# LOCUS-Online

ASP.NET Core backend, OpenAPI, PostgreSQL, Keycloak, worker processes and deployment for [LOCUS](https://github.com/vaphe1ka/LOCUS). The game owns the native client, charts, package codec and gameplay rules. This repository owns the online HTTP contract and server-side policies.

- [Architecture](docs/ONLINE_ARCHITECTURE.md)
- [OpenAPI](protocol/openapi.yaml)
- [Backend and tests](server/README.md)
- [C++ worker](workers/README.md)
- [Local WSL playtest](infra/dev/README.md)
- [Linux deployment and recovery](infra/release/README.md)

## Build

On Linux or WSL2, with .NET 10, CMake 3.25 and a C++17 compiler:

```sh
dotnet build server/Locus.Server.csproj -c Release
cmake -S . -B build/worker -DCMAKE_BUILD_TYPE=Release -DLOCUS_BUILD_TESTS=ON
cmake --build build/worker --parallel 2
ctest --test-dir build/worker --output-on-failure --no-tests=error
```

The server workflow runs the PostgreSQL, identity, worker, storage, policy and release checks. The SDK SHA lives in `cmake/locus_sdk.cmake`. Bump it in a dedicated commit after testing the worker protocol and backend workflows. Use `-DFETCHCONTENT_SOURCE_DIR_LOCUS_SDK=/absolute/path/to/LOCUS` to test local changes.

For routine local development, use `bash build_and_run.sh` to pull the
current upstream fast-forward-only and build the worker images and backend.
Stop the old API and scheduler first; optionally use `bash build_and_run.sh api`
or `bash build_and_run.sh scheduler` to build and start that foreground role.
The launcher refuses dirty/diverged checkouts; set `LOCUS_SKIP_PULL=1` for
an intentional local or pinned build. It never initializes, migrates or resets
storage, credentials, Compose volumes or databases. Use the existing stand
commands for recovery and deliberate deployment at an exact SHA.

## Existing WSL environments

Stop the old foreground API and scheduler. Keep the existing private root,
credentials, Docker daemon, bootstrap files and volumes. The commands below
use the original generated stand. If it was provisioned manually, keep using
its existing environment variables and the backup procedure for that setup.

```sh
export LOCUS_DEV_ROOT="$HOME/.local/share/locus-dev"
git -C ~/LOCUS fetch origin migration/baseline-1c2add18
git -C ~/LOCUS worktree add --detach ~/LOCUS-pre-split FETCH_HEAD
mkdir -m 700 -p ~/locus-backups
(
  cd ~/LOCUS-pre-split
  bash infra/dev/stand.sh stop-identity
  bash infra/dev/stand.sh backup "$HOME/locus-backups/pre-split" --offline
  bash infra/dev/stand.sh verify-backup "$HOME/locus-backups/pre-split"
)
```

```sh
git clone https://github.com/vaphe1ka/LOCUS-Online.git ~/LOCUS-Online
cd ~/LOCUS-Online
bash infra/dev/stand.sh build
bash infra/dev/stand.sh services
bash infra/dev/stand.sh storage
bash infra/dev/stand.sh migrate
```

The generated stand derives Compose project names from the existing subject
under `$LOCUS_DEV_ROOT/bootstrap`. The manual stand uses `locus-dev-db` and
`locus-dev-identity`. Start `stand.sh api` and `stand.sh scheduler` in
separate WSL terminals using the existing playtest instructions. On Windows,
from `C:\Projects\LOCUS`, fast-forward `main` and run `test_online.bat`.

## Product integration

`ci/product-refs.json` pins the LOCUS and LOCUS-Converter revisions. The
full workflow runs from a specific LOCUS-Online commit, builds those pins,
converts an original OSZ test track, imports its pack using the game's
library code, opens it in the editor model and creates the client replay.
The HTTP test then publishes the same pack, downloads it as a different
player and compares the verified result to the game score.

In Actions, run **LOCUS private backend** with **verify_product** enabled.
For the conversion and game-side segment alone, run
`bash ci/check_product.sh` from the Online checkout.
