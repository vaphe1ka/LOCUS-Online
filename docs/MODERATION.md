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
