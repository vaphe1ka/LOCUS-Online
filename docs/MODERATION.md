# Moderation — private alpha

Independent capabilities, stored in PostgreSQL (not JWT roles):

| Capability | Permission |
| --- | --- |
| administrator | Grant/revoke capabilities |
| ranking-reviewer | Rank/unrank revisions, publish/approve/revoke scores |
| moderator | Unrank/revoke scores and revisions (negative decisions) |
| any of these | Read private moderation audit |

Positive review of one's own score or map is forbidden. Operator bootstrap
is deliberately outside HTTP: `dotnet Locus.Server.dll moderation grant PLAYER_UUID administrator "reason"`.
Use `moderation revoke PLAYER_UUID CAPABILITY "reason"` to remove it. Only a
trusted private operator can recover access if the last administrator revokes
their own capability. Roles are independent; administrator alone is not reviewer.

All HTTP writes require active JWT identity, revalidated issuer/subject
binding and live capability under the ranking transaction. The caller must
send the expected previous state and a bounded human reason. Stale decisions
return 409. No client-supplied actor identity. Successful decisions append
an audit row in the same transaction as the mutation and ranking projection.
Operator commands use an explicit operator actor kind, not a fictional player.
The audit is paginated by descending ID; never publicly exposed.

This is W10.1 server groundwork. Native moderation screens, review queues,
map status workflow, reports and account moderation are subsequent work.

## Competition review (schema 27)

The review state is canonical per immutable competition identity. Published
revision `ranked` flags are a synchronous DB projection of Ranked. Metadata-only
replacement preserves the competition; new gameplay starts Unranked. Owner
withdrawal/removal resets review state and logs it. Historical competitions are
not in the active queue. The client must use the exact current revision and
expected review version.

Owner: submit Unranked -> Pending; withdraw Pending/Qualified -> Unranked.
Independent reviewer: qualify Pending -> Qualified; rank Qualified -> Ranked;
love Pending/Qualified -> Loved; reject Pending/Qualified -> Unranked; unrank
Ranked/Loved/Qualified -> Unranked. Moderator may reject/unrank, not approve.
Loved has a public board but no global PP. Positive self-review is denied.
`GET /api/v1/revisions/{id}/competition` reads the current state; PUT submits
a version-bound decision with reason. `GET /api/v1/moderation/reviews` is a
bounded reviewer/moderator queue. The old HTTP ranking revision endpoint is
no longer writable; the private operator CLI override is still audited for
maintenance and private fixtures, not a normal review path.

Native ONLINE exposes COMPETITION on a selected map and REVIEWS for the
queue. Select an entry, enter a reason and use the enabled transition.
The worker refreshes capabilities, binds decisions to the rendered version,
and never resends an ambiguous PUT. Refresh to see the actual committed state.

## Moderation holds (schema 28)

Moderator-only GET/PUT `/api/v1/moderation/sets/{id}` and paginated GET
`/api/v1/moderation/sets/held` expose the held publication and visibility epoch.
PUT requires operation hold/release, publicationId, expectedVersion and reason.
A hold preserves the underlying owner visibility (published or withdrawn), revokes
existing attempt/publication epochs, resets competition reviews and removes PP
in the same transaction. Release restores only the underlying visibility, never
Ranked status. A moderator cannot release a hold on their own map. Legacy holds
without known underlying state remain fail-closed. No new delete operation.

## Reports and score evidence (schema 29)

Authenticated players can PUT `/api/v1/reports/{requestId}` with target
(revision/player/score), targetId and reason. A successful retry returns the
same case; conflicting reuse returns 409. At most ten new cases per rolling
24 hours, one unresolved case per target/reporter. Only the reporter can GET
their request or appeal a dismissed/resolved case once. Moderators list and
resolve/dismiss open or appealed cases by exact case ID and version. Reporters
cannot moderate their own cases. Case disposition never implicitly bans,
unranks or revokes; those independent audited actions are required. Evidence
is a bounded snapshot of server-known IDs and hashes, not user uploads.
Reviewers and moderators can inspect `/api/v1/moderation/score-evidence/{id}`
and the pending score queue. Replay reuse across players on identical gameplay
and audio is a review signal only; it is not proof of cheating.

## Account suspension (schema 30)

GET/PUT `/api/v1/moderation/accounts/{id}` requires moderator or administrator.
PUT uses active, expectedVersion and reason. A moderator may not change their
own account or a privileged account; only administrators may change privileged
accounts. Suspension removes capabilities with individual audit entries, hides
competitive contributions, and increments the durable account epoch. Existing
attempts/publication jobs bind the epoch at creation; queued work rejects at
verification/commit even after reinstatement. Already verified scores remain
retained and their prior approval becomes effective again on reinstatement;
use explicit score revocation for results that must stay hidden. Published maps
are not automatically withdrawn: map holds are independent. The signed identity
may GET `/api/v1/account/status` while suspended, but all active-player APIs
remain forbidden. No private investigation details should enter the reason.

Moderator report detail remains readable after disposition, and suspended accounts
have a private keyset-paginated list for reinstatement.

The ONLINE review pane also opens HELD SETS, SUSPENDED, CASES and SCORE REVIEW.
Selected maps expose MODERATE SET and other player profiles expose MODERATE.
Use the reason field and the authorized actions. A server rejection always
wins over local button visibility (for example map-owner score review or
privileged-account suspension). Refresh after an ambiguous response.

Players can report a selected map, profile or public score in ONLINE. The
worker creates one cryptographic request UUID; an ambiguous response is
reconciled by reading that UUID (never resending a write automatically).
MY REPORTS shows the account's own cases and supports the single appeal.
The server remains authoritative for admission limits and case transitions.

Suspension also closes queued/retryable work transactionally. Active upload
writers retain exclusive reservations until normal finalization; finalization
checks the account epoch under a player lock. Interrupted running claims are
closed only after normal scheduler reconciliation. No staging claim is stolen.

Native sign-in/restore/refresh reads own account status after a 403 and
shows a bounded suspension reason if confirmed by the signed-account API.
Failed credentials still follow the ordinary revocation/forget path; no
suspended session is published or remembered.

Routine account reinstatement requires a still-linked identity.
Approved offline privacy retirement deliberately removes that binding
and is not a reversible moderation suspension. See the controlled
operator procedure in ../infra/release/README.md.
