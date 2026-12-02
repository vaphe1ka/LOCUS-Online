# Online competition policy V1

This describes implemented private competition rules, not a calibrated human-skill model or anti-cheat guarantee. Worker and spectator share `core/score_verification` for replay settings, bounds and score reproduction.

| Setting | Eligible for verification | Effect |
| --- | --- | --- |
| NM (100%) | Yes | Normal timing |
| HT (50–99%) | Yes | Fixed rate; stars evaluated at rate |
| DT (101–150%) | Yes | Fixed rate; stars evaluated at rate |
| DC / NC | Same as HT / DT | Audio pitch only, not a score identity |
| EZ (1) | Yes | Window scale 1.5; PP multiplier 0.65 |
| HR (2) | Yes | Window scale 0.7 |
| HD (4) / FL (8) | Yes | Presentation; no PP bonus |
| MR (16) | Yes | Mirror; physical strain invariant |
| RD (32) | Yes | Deterministic seeded transform; stars evaluated on transformed chart |
| AT (64) | No | Assisted |
| SD (128) | Completed without misses | Failure disqualifies |
| PF (256) | All Perfect | Failure disqualifies |

EZ/HR, HD/FL, MR/RD and SD/PF are exclusive; unknown bits and nonzero seed without RD are rejected. Rates outside 50–150% are rejected. No variable rate, partial practice/TEST, incomplete or failed score. Offline records are not implicitly submitted. A viewer never issues a new attempt.

Replay format LOCREP04; current judgement V1, difficulty V7, PP V4. The score is bound to the exact issued revision, effective chart offset, duration, fixed rate, modifiers and seed. Device calibration is in calibrated song timestamps, not a modification of authored timing. Timestamp bounds are inclusive from minus (rate/100 + 1) seconds to duration plus that margin, allowing current +/-1s real calibration and final silent tail. Untimed Finish is forbidden online. Dispatch order is preserved, not sorted. Older unsupported rules are not silently reinterpreted.

A mathematical verification alone is not public board approval, rank approval or proof of human play. Visible approved Unranked scores may enter the map board but not global PP. Global PP requires eligible Ranked competition, approved score and active player. Visibility/hold/revocation constraints apply separately.

Automated regression fixtures cover the modifier/rate matrix and replay equivalence. Real player corpus, cross-platform decoder parity, formula calibration and resumable versioned projection rebuild remain W9.4 acceptance work.
