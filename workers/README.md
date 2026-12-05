# Internal verification worker — protocol 2

This executable is the first implemented backend process boundary, not a
network server. It links the portable production package and scoring code.
Build on Linux (or Windows) without desktop dependencies:

```sh
cmake -S . -B build-worker -DLOCUS_BUILD_TESTS=ON -DCMAKE_BUILD_TYPE=Release
cmake --build build-worker --config Release --target locus_worker locus_worker_fixture
ctest --test-dir build-worker -C Release -R locus_worker_protocol_v1 --output-on-failure
```

## Invocation

```text
locus_worker inspect ARCHIVE EMPTY_STAGE
locus_worker validate-timing STAGE SAMPLE_FRAMES SAMPLE_RATE
locus_worker verify STAGE DIFFICULTY_ID GAMEPLAY_SHA256 AUDIO_DURATION_MS RATE_PERCENT MOD_FLAGS MOD_SEED REPLAY
locus_worker recalculate STAGE DIFFICULTY_ID GAMEPLAY_SHA256 AUDIO_DURATION_MS RATE_PERCENT MOD_FLAGS MOD_SEED REPLAY
```

Use a process argument array, not a shell command assembled from user
input. The calling service owns a fresh private staging directory and its
cleanup (also after any error). Paths, digest, independently decoded
duration, rate, flags and seed come from trusted publication/attempt
records, never directly from a submitted client's arguments. The stage
must remain immutable during evaluation; no concurrent writers or
untrusted filesystem access. Reopened stages enforce the same total
byte/count budgets as archive extraction.

Each invocation emits one UTF-8 JSON object on stdout with
`protocolVersion: 2` and `ok`. Exit codes: 0 success, 2 rejected job/input,
64 invalid command, 1 internal exception. Treat unexpected exit,
malformed/oversized stdout or timeout as an internal failure. The
server adapter validates the exact typed schema, field bounds, versions
and score/request consistency before emitting validated DTOs. The CLI
alone provides no sandbox;
the private Linux [container adapter](../infra/worker/README.md) enforces
CPU, memory, process, disk and wall-time budgets.
Do not pass worker error text directly to public HTTP clients.

- `inspect`: extracts store-only archive, validates all charts against
  shared timing and rejects any direct 180-degree reversal (including the
  initial heading), returns authoring IDs, titles, mapper, tags, asset SHA-256/size and
  each difficulty's effective gameplay digest, physical stars and key
  count. `kind: "packageInspection"`, `mediaValidated: false`. No full
  media decode in this process, duration verification, ownership or publication.
- `verify`: validates expected digest against actual effective chart and
  audio bytes, uses trusted audio duration to prepare the playable chart,
  checks exact replay rules/rate/mods/seed/offset, rejects empty traces,
  unbounded timestamps and untimed Finish events, rejects authored reversals
  and Random transformations containing reversals, then rejudges using
  TurnJudge and derives stars, grades, accuracy, max combo, timing
  statistics and experimental PP with versions. `kind: "scoreEvaluation"`,
  `rankApproved: false`. No client summary or PP input.
  Current timestamp envelope is [-rate-1, duration+rate+1] seconds
  (rate is the playback multiplier); order is preserved because native
  timestamps can arrive out of order. This is an initial private-worker
  policy, not a final ranked transport contract.

The private `recalculate` command is reserved for previously verified
scores loaded by the operator's `recalculate-scores` workflow. It preserves
historical reproduction even for legacy reversals; no new publication or
score can use this exception. Existing archives and score records are not
rewritten. Chart, replay, Difficulty V7 and Performance V4 versions are
unchanged; rebuild the worker image and backend together when deploying.

A mathematically correct replay can be fabricated. This worker does not
prove human input, authenticate users, issue server revision IDs, implement
idempotency, decide rank eligibility or write a database. Independent media inspection is implemented as a separate image/operator
command (see [isolation](../infra/worker/README.md)); server-issued attempts, durable replay admission and private scheduled verification now bind this worker to immutable package assets and atomic score persistence. Ranking policy and native submission integration remain separate gates.
The initial operator-only Linux container isolation is implemented.
The worker currently revalidates and hashes the whole staged package on
each job. The scheduler reconstructs it from verified individual blobs,
not repeated ZIP extraction or FFmpeg decoding. Cache immutable verified revisions only after a measured need
and an explicit trusted-storage boundary.

The read-only validate-timing command returns a timingValidation envelope
with sample frames/rate and the same structural inspection. It checks every
chart using the smaller of the exact decoded duration and its rounded-ms
score-job representation. The server preparation orchestrator compares the
inspection and inventory against the original extraction before accepting.
