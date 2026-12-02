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

## Existing WSL environments

Clone this repository beside `~/LOCUS` and stop the old foreground API and scheduler. Before switching, use the existing stand's documented backup command while the services are stopped. Keep the existing private root, credentials, Docker daemon, bootstrap files and volumes.

```sh
git clone https://github.com/vaphe1ka/LOCUS-Online.git ~/LOCUS-Online
cd ~/LOCUS-Online
export LOCUS_DEV_ROOT="$HOME/.local/share/locus-dev"
bash infra/dev/stand.sh build
bash infra/dev/stand.sh services
```

Use the same manual environment variables if the existing stand was provisioned manually. The generated stand derives Compose project names from the existing subject under `$LOCUS_DEV_ROOT/bootstrap`. The manual stand uses `locus-dev-db` and `locus-dev-identity`. Start `stand.sh api` and `stand.sh scheduler` in separate WSL terminals using the existing playtest instructions. On Windows, from `C:\Projects\LOCUS`, run `test_online.bat`.
