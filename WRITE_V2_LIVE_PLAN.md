# Write v2 — live and queued writes (plan rev 2, 2026-10-15)

Owner (2026-10-15): "we should support both — live writing, and this queue one too."

Rev 1 was reviewed by two critics (correctness; scope/UX). Rev 2 keeps what they agreed on and drops
what they showed to be fragile or not worth it. What changed and why is at the end.

## What the two modes mean

| | **live** | **queue** (default) |
|---|---|---|
| For | a person waiting in a dialog (the bank send dialog and drawer, for now) | bulk runs, the re-check ticker, every caller not yet updated, "send it when the computer is back" |
| Computer offline at send | refused at once (`connector_offline`), **nothing stored**; the answer offers «navbatga qo'yish» | accepted; the answer comes back **at once** as `queued`; the write runs when the computer is back (30 min expiry, as today) |
| Computer on but busy with a long read | waits inside the normal wait budget; if the write was still never taken when the budget ends → cancelled (atomic), `connector_busy`, offer the queue | waits inside the budget, then `pending` (as today) |
| Never runs later behind the user's back | yes: aiba-next cancels a live write nobody took (cancel is atomic against the lease); a 3-minute expiry is the backstop if aiba-next dies mid-wait | no: that is the point of the mode |
| After pickup | identical: same steps, report, retry rules, ledger, monitoring | identical |

These are SEND modes on a base whose write path is `native`. The base's other write path, `relay` (the Tauri
Connector's socket), is live by nature and stays as it is — both paths are supported (`WRITE_V2_CONTRACT.md` §0;
renamed 2026-10-23 from `v2` / `old`). An explicit `queue` request on a `relay` base is refused
(`queue_needs_native`, was `queue_needs_v2`), never silently sent live.

Contract decision 2 ("an offline v2 write is queued for 30 minutes; a stale connector does not refuse at submit")
stays the default; live is an explicit opt-in per send. Amended in `WRITE_V2_CONTRACT.md`.

## Who decides "online"

aiba-next, from `write-health`, per send (never cached):

- `online` = (`leaseAgeSecs` ≤ 30 **and** the stored capabilities include `write.v2`) **or** `busy`.
- `busy` = this connection has a command leased right now (`state = 'dispatched' AND lease_until > now()`): the
  desktop is alive but inside a long COM call, so its lease age can be old.
- The module computes `leaseAgeSecs` itself (no clock skew between hosts) and stamps `last_lease_at` at most every
  **10 s** (was 1 min) — the desktop polls every 2 s, so an idle online writer is never older than ~12 s.
- DB-backed, not hub memory: survives module restarts and is right with more than one replica.

## Design

### Module (`next-modules/_wt-onec-write-v2`)
1. `POST /api/internal/v2/writes` accepts `mode: "live" | "queue"` (absent = `queue`; anything else → 400
   `write_refused`). Stored in the new column `onec.write_v2.mode` (`NOT NULL DEFAULT 'queue'`; relay rows are
   `live`). Not part of the payload hash: the same write in the other mode is the same write.
2. The write object carries `mode`; `GET /writes?mode=` filters.
3. `write-health` adds `leaseAgeSecs` and `busy`.
4. `last_lease_at` throttle 1 min → 10 s.
5. Nothing else. No `not_after`, no priority column, no long-poll, no status long-poll (see "Cut").

### Desktop (`1c-arch`)
6. No change.

### aiba-next (`_wt-be-write-v2`)
7. `onec_write_v2::Mode { Queue, Live }` on `Submit` (default `Queue`). The submit body carries `mode`; a live
   submit carries `expiresAt` = now + 3 min (backstop only).
8. `write_path` already reads `write-health`; it now also returns the health object, so the online check costs
   no extra call. `connector_online(&health)` is pure and unit-tested.
9. `start()`: live + offline → `Sent::Away { busy: false }` before anything is submitted.
10. `finish()` takes the `Submit` (mode + connection):
    - **queue**: if the first read finds the write never taken and the computer offline → `Sent::Queued(id)` at
      once. Otherwise the existing wait (budget, then `Pending`).
    - **live**: the existing wait, plus the pickup rule — when the write is still never taken (`attempts = 0`,
      stage `queued`) at 30 s, aiba-next asks `write-health`: not busy → cancel; busy → keep waiting. At the end of
      the budget a still-never-taken write is cancelled. Cancel OK → `Sent::Away { busy }` (nothing ran). Cancel
      409 → the desktop took it in that instant: keep waiting, `Pending` at the end as today.
11. Callers map the two new outcomes. Sotuv / VED / avans / post-existing never send live (they keep `queue`, i.e.
    today's behaviour, until their dialogs get the queue button); `Queued` reads like `Pending` there.
12. Bank: `BankSendIn.write_mode: Option<"live" | "queue">` (absent = queue — bulk and the re-check ticker send
    none). Outcomes:
    - `Away` → dispatch row `failed` (sendable again), `{status: "error", error_code: "connector_offline" |
      "connector_busy", can_queue: true}`.
    - `Queued` → dispatch row stays `pending` with `request_id = v2:<id>` and stage `queued`; `{status: "queued",
      do_not_resend: true, write_id}`. The reconciler finishes the row as for any pending v2 write.
    - explicit `queue` on a `relay` base → `{status: "error", error_code: "queue_needs_native"}`.

### Frontend (`_wt-fe-write-v2`) — needs the owner's visual approval
13. The bank dialog and drawer send `write_mode: "live"`. Bulk sends none (queue).
14. New status `queued` («Navbatga qo'yildi — kompyuter yoqilganda 1C ga yoziladi»): its own copy, not the
    `uncertain` one; send control locked (`do_not_resend`).
15. `error_code` `connector_offline` / `connector_busy` + `can_queue`: our own translated sentence (not the server's
    Uzbek) and a «Navbatga qo'yish» button that resends the same target with `write_mode: "queue"`. The normal
    retry stays (it tries live again).
16. Monitoring page: the drawer shows the mode. i18n in all 4 locales; guide page `120-onec-writes` gets a
    «Jonli va navbat» section in all 4 locales.

## Tests
- Module DB tests: mode stored, echoed and filtered; bad mode refused; health `busy` true while a command is
  leased and `leaseAgeSecs` set after a lease; throttle stamps within 10 s.
- aiba-next unit tests: `connector_online` (fresh + v2, stale, no v2 cap, busy); submit body carries mode and the
  live backstop; caller mappings of `Away` / `Queued` (bank envelope, Sotuv, post-existing).
- Local HTTP e2e (module on 127.0.0.1:18113): live submit while the desktop leases → taken; live while offline →
  health says offline; queued write while offline → done after the desktop leases; live write never taken →
  cancel succeeds and the command is never leased afterwards.
- Frontend: send-body tests (dialog/drawer send live, bulk none, queue button sends queue), normalize
  `can_queue`, presentFor `queued`; tsc + vite build; screenshots for the owner.

## Cut / deferred (and why)
- **Long-poll lease** (rev 1 items 4, 8): saves ~1 s against a 6–8 s COM write; needs pg_notify + LISTEN, proxy
  idle-timeout care and a connection cap. Later, as its own change (desktop hook `CommandRunner.Wake()` exists).
- **Priority column** (5): bulk sends from the browser row by row, so a priority would rank bulk as high as a
  person; and `ORDER BY priority DESC` puts v1 NULLs first. Bulk now queues instead.
- **Status long-poll** (6): 1 s polling already adds ≤ 1 s; long-poll would cost 4× the reads and outlive
  aiba-next's 20 s call timeout.
- **`not_after` pickup deadline in the module** (3): the ticker runs every 60 s, so a 30 s deadline fired at
  30–90 s; and a busy desktop would expire online writes. aiba-next's cancel is atomic and exact instead.
- **In-memory presence** (2): lost on restart, wrong with replicas. DB `last_lease_at` + `busy` instead.
- **Live for Sotuv / VED / avans / post-existing**: only together with each dialog's queue button.
- **Bulk "stop and offer to queue the rest"**, **«until tomorrow» expiry**, **notifications when a queued write
  lands**, **cancel from the bank drawer** (the monitoring page already cancels): follow-ups after the pilot.
