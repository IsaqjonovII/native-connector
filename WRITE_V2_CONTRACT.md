# Write v2 — frozen contract (P0b, 2026-10-14)

The one document the three tracks (onec module, aiba-next, desktop) code against. Design:
`WRITE_V2_DESIGN.md`; plan: `WRITE_V2_IMPL_PLAN.md`. A change here is a change in all three repos.

Owner decisions taken (the proposals of the plan, 2026-10-14; change them here first):
1. Retry / Cancel of a write: permission `avtoprovodka.edit` on the company. Write-path flip and the
   writer choice: tenant admin only.
2. Offline: a v2 write is queued with `expiresAt` = now + 30 min; a stale connector does not refuse at submit.
   Amended 2026-10-15 (owner: "support both — live writing and the queue"): that stays the default (`mode:
   queue`). A send may ask for `mode: live` (a person waiting): refused before submit when the computer is
   offline, cancelled by aiba-next when nobody took it (§11). `WRITE_V2_LIVE_PLAN.md`.
3. Desktop release: minimum-version notice only (no self-update). .NET 10 is a separate release.
4. HR: no exchange mode, ever. HR stays on the old path until phase 4.
5. Pilot: tenant `dev`, a test company bound to a bilimsrv copy base; test-owned data only.

## 1. Marker

- Token: `^AIBA_[A-Z]{1,6}_[A-Z2-7]{10}(S[1-9])?$` — exactly the generated shape, nothing looser (a looser
  shape made a customer's «Сторно AIBA_BANK_123456: …» look like AIBA's), e.g. `AIBA_BANK_7KQ2M3ABCD`.
  Built by the module only:
  `AIBA_<APP>_<base32(sha256(connectionId ‖ "|" ‖ idempotencyKey))[0..10]>`, APP from `sourceApp`
  (`bank`→BANK, `sotuv`→SOTUV, `avans`→AVANS, `edo`→EDO, `post`→POST, else the first 6 ASCII letters
  upper-cased; a name with no letter → `W`).
- Step `i > 0` gets `<token>S<i>` (i ≤ 9; a write has at most 10 steps).
- The module puts the token in `body._idempotencyMarker` and makes sure `body.Комментарий` CONTAINS it as a
  whole token (boundary = start/end or a char outside `[A-Za-z0-9_]`). The rest of the comment wording is the
  caller's (Sotuv's accountants refused a comment starting with `AIBA_`). When the caller gave no comment the
  module writes `<token>: <sourceLabel>`.
- The desktop: create needs `_idempotencyMarker` when the body comes from a v2 command; ownership of a
  document = its Комментарий contains a marker token by the boundary rule. Old bodies (`Комментарий` starting
  with `AIBA_`) keep working.

## 2. Capabilities

A v2 command row carries `requires` (string list). The lease hands it only to a lease body whose
`capabilities` contain every item, from the principal named in the connection's `writer`.

| capability | meaning on the desktop |
|---|---|
| `write.v2` | marker-token rule (§1), every v2 outcome reported incl. `retry` (§4), unknown `_` directive = error |
| `body.autofill` | `_autofill:false` honoured: no ВидОперации / bank account / doc-type guessing |
| `body.fillFromBasis` | `_fillFromBasis: {"docType": "...", "ref": "<guid>"}` → `Дата`, then `Заполнить(Основание)`, then the payload's fields (a section the payload gives replaces the filled one; no host fill-empty step) |
| `body.strict` | `_strict:true`: an unknown attribute or section is an error, not a warning |
| `read.v1` | `document.get`, `document.findByMarker`, `catalog.get`, `catalog.list`, `chart`, `tables`, `test` |
| `metadata.refresh` | snapshot of the write metadata as `META1C_WRITE_*` rows with stable keys |

Every v2 command requires `write.v2`; the module adds `body.*` for each directive the body uses.

## 3. Lease (desktop → module, `POST /api/sync/v1/connections/:conn/commands/lease`)

Request (all new fields optional; an old desktop sends none and never sees a v2 row):
```json
{ "max": 1, "leaseSeconds": 300,
  "capabilities": ["write.v2", "body.autofill", "body.fillFromBasis", "body.strict", "read.v1", "metadata.refresh"],
  "device": { "machine": "BUH-PC-3", "appVersion": "1.1.0" } }
```
Response: as today, each command adds `"writeId": "<id>" | "read:<key>" | null` (`read:` = a generic read,
§6 reads); the envelope adds `"minConnectorVersion": "<semver>" | null` (env `ONEC_MIN_CONNECTOR_VERSION`).
The health card (`connector_caps`, `last_lease_at`) is written only by the chosen writer's lease (by any
signed-in user's lease while no writer is chosen).

## 4. Report (desktop → module, `POST …/commands/:id/result`)

`state`: `succeeded` | `failed` | `retry` (`retry` only for v2 rows; a v1 row answers 400 `bad_state` as today).
`error` (failed / retry): `{ "layer": "<Layers.*>", "message": "...", "retryable": bool, "hostFatal": bool,
"kind": "notFound|forbidden|unprocessable"?, "started": bool?, "data": {...}? }`.
`started` (on `retry`): `false` only for `Busy` (the host's gate or a same-marker write kept the request
out); `true` for every other retryable outcome (timeout, broken pipe, host died) — the request may be inside 1C.

Module classification of a v2 report:

| report | create / catalog.create step | post / unpost / markDeleted / read step |
|---|---|---|
| `succeeded` | step done (result = `{ref, number, posted, warnings}`) | step done |
| `retry`, layer Transport / Busy / Cancelled, `started` not true | re-queued, `not_before` = now + 15 s × attempt | same |
| `retry`, layer Timeout or `hostFatal`, or `started` true | write `uncertain` (never auto-retried) | re-queued |
| `failed` | write `failed`; `error_class` = `user` for Validation / kind set, else `ops` | same |
| attempts ≥ 5 | write `uncertain` (an earlier call of its own may still be inside 1C) | write `failed`, code `too_many_attempts` |
| host write gate full | layer `Busy`, `started:false` → re-queued | same |

A v2 lease that runs out with no report: a create / catalog.create step makes the write `uncertain` at once
(the COM call may still be running on that machine — never re-run by itself); any other step is handed out
again after `lease_until + 10 min`, `failed` after 5 attempts. The ticker does this too when the Connector
stops asking for work. A replayed report after the module moved the step on answers 409 `lease_not_held` /
`command_not_running`: the desktop treats both as "already recorded".

## 5. Write states

`queued` → `running` → `done` | `done_with_warnings` | `saved_not_posted` | `partial` | `failed` | `uncertain`;
`queued` → `expired` | `cancelled`. Final: all but `queued`, `running`, `uncertain`.
`partial` = an earlier step landed, a later one failed. `uncertain` waits for a person (Retry replays the same
frozen body; the marker makes a duplicate impossible).

## 6. Module internal API (Service only: `X-Service-Secret` + `X-Tenant`)

Base path `/api/internal/v2`. Never reachable through aiba-next's user proxy.

- `POST /writes` body:
  ```json
  { "connectionId": 12, "companyId": 7, "kind": "document", "sourceApp": "bank", "sourceRef": "tx:123",
    "sourceLabel": "To'lov №45, 1 200 000 so'm, OOO Alfa", "idempotencyKey": "bank:tx:123:r1",
    "post": true, "createdBy": "aziz", "expiresAt": "2026-10-14T10:30:00Z", "mode": "queue",
    "steps": [ { "op": "create", "docType": "РеализацияТоваровУслуг", "body": { "Date": "2026-10-14", ... } },
               { "op": "create", "docType": "СчетФактураВыданный",
                 "body": { "Date": "2026-10-14",
                           "_fillFromBasis": { "docType": "РеализацияТоваровУслуг", "ref": {"$step": 0, "field": "ref"} } } } ] }
  ```
  Every created body carries its own `Date` (a `_fillFromBasis` body too — the host requires it).
  `op`: `create` (`docType`, `body`, step-level `post` default = write `post`), `post` / `unpost` /
  `markDeleted` (`docType`, `ref`), `catalog.create` (`catalog`, `body`). Placeholders
  `{"$step": n, "field": "ref"|"number"}` anywhere in a later step, n < i.
  → 202 `{ "writeId", "state", "deduplicated", "marker" }`. 409 `write_path_old` (the base is not on v2 —
  use the old path), 409 `idempotency_key_reused`, 409 `source_in_flight` `{writeId, state}` (the same
  `sourceApp`+`sourceRef` already has an open or uncertain write — one live write per source document),
  409 `marker_in_use`, 409 `connection_deleting`, 400 `write_refused` (validator), 400
  `company_not_on_connection`, 404 `connection_not_found`. `companyId` optional: absent = the connection's
  own partition. `expiresAt` is clamped to now + 1 min … now + 24 h (default 30 min); the next step of a
  chain and a re-queued step extend it by 30 min. `mode`: `queue` (absent) | `live`, anything else 400
  `write_refused`; recorded on the write, not part of the payload hash (aiba-next enforces live).
- `GET /writes/:id` → the write (§7).
- `GET /writes/:id/events` → `{ "events": [ {at, kind, attempt, device, durationMs, detail} ] }`.
- `POST /writes/:id/retry {by}` → only `failed` / `uncertain` / `partial` / `expired`; same frozen body;
  409 `not_retryable`, 409 `write_path_old`.
- `POST /writes/:id/cancel {by}` → only while no step is with the Connector (`queued`, or `running` with its
  step back in the queue; a landed earlier step makes it `partial`); 409 `not_cancellable` otherwise.
- `POST /connections/:id/reads {kind, payload, partition?, idempotencyKey}` → a generic read command
  (§2 `read.v1` kinds, `metadata.refresh`) → 202 `{commandId, state, deduplicated}`; the result is the command's
  `result` (`GET /api/sync/v1/connections/:conn/commands/:id` as the service).
- `GET /writes?from&to&connectionId&companyId&kind&state&path&mode&sourceApp&page&pageSize` (dates `YYYY-MM-DD`,
  Asia/Tashkent days) → `{ "items": [write…], "total", "page", "pageSize" }`.
- `GET /writes/stats?from&to&connectionId&companyId&path` → `{ "totals": {state: n}, "days": [ {day, total,
  done, failed, uncertain, …} ], "successRate", "avgQueueMs", "avgRunMs", "topErrors": [ {code, count} ],
  "byConnection": [ {connectionId, total, done, failed} ] }`.
- `GET /connections/:id/write-health` → `{ writePath, writer, lastLeaseAt, leaseAgeSecs, busy, device,
  appVersion, capabilities, queueDepth, oldestQueuedAt, uncertain, oldConnectorOnline, minConnectorVersion }`.
  `leaseAgeSecs` = seconds since the writer's last lease by the DB clock (stamped at most every 10 s; null =
  never); `busy` = the writer's pinned computer holds a command right now (before a pin: a v2 row or read).
  Also `writerMachine` and `computers: [{machine, user, appVersion, leaseAgeSecs, busy, writesV2, isWriter,
  pinned}]` — every computer that leased in the last 7 days.
- One pinned computer runs a base's v2 writes (owner, 2026-10-15): the first of the writer's computers with
  `write.v2` to lease takes `connection.writer_machine`; v2 rows and reads go only to it; the card above is
  only its. `PUT /connections/:id/writer-machine {machine, by}` moves it, only to a computer the writer leased
  from with `write.v2` (else 409 `not_a_writer_computer`); a new writer clears the pin. aiba-next: `PUT
  /api/v2/onec-writes/bases/:id/writer-machine {companyId, machine}`, `avtoprovodka.edit`.
- `PUT /connections/:id/write-path {path: "v2"|"old", writer?, by}` → preflight; 409 `preflight_failed`
  `{checks: [{name, ok, detail}]}` (the writer choice is saved even then). v2 needs: writer set, a lease from
  the writer < 5 min ago with `write.v2`, no old connector online on the base. `old` cancels queued v2 writes
  and ignores `writer`.
- Stats: `successRate` = (done + done_with_warnings) / finished, where `uncertain` is not finished; each day
  always carries `done`, `failed`, `uncertain` (0 when none); a range is at most 366 days.

## 7. Write object (module → aiba-next)

```json
{ "writeId": "…", "path": "v2|relay", "mode": "queue|live", "connectionId": 12, "companyId": 7, "kind": "document",
  "sourceApp": "bank", "sourceRef": "tx:123", "sourceLabel": "…", "marker": "AIBA_BANK_…",
  "state": "done", "stage": "queued|writing|posting|uncertain|done", "step": 0, "steps": 1, "attempts": 1,
  "post": true, "createdBy": "aziz", "device": "BUH-PC-3",
  "queuedAt": "…", "startedAt": "…", "finishedAt": "…", "expiresAt": "…",
  "outcome": { "success": true, "message": "…", "warnings": [], "errorCode": "", "errorClass": "",
               "posted": true, "ref": "<guid>", "number": "К0000004755" } }
```
`outcome.success` = state ∈ {done, done_with_warnings}; `saved_not_posted` → success false, posted false, ref set
(a draft exists — the old `document_saved_but_not_posted` meaning).

## 8. aiba-next envelope

aiba-next keeps every user-facing response shape. A v2 send waits on `GET /writes/:id` inside the existing
`WaitBudget` (stage changes count as signs of life), then builds the same `WriteOutcome` /
`StepOutcome` from §7. Past the budget it answers the existing pending state with `do_not_resend: true`;
a background reconciler finishes the source row when the module reaches a final state.
People routes (aiba-next, `/api/v2/onec-writes/...`): list, stats, events, health (company read access),
retry / cancel (`avtoprovodka.edit`), write-path (tenant admin).

## 9. Metadata rows (phase 1, off the pilot's critical path)

Tables `Meta1C_Write_Manifest|Schema|Enum|Chart` (entity types `META1C_WRITE_*`) in the command's partition,
one row per item, keys: `manifest`, `schema:<Документ>`, `enum:<Перечисление>.<Значение>`,
`chart:<План>:<Код>`. Shapes as operation_kinds.rs reads them (schema `{documentName, schema:{name, synonym,
attributes:[{name, dataType}], tabularSections:[{name, columns}]}}`, `dataType` = XML type names joined by
` | `; enum `{enumName, name, synonym, order}`). Only the Manifest row carries `configurationVersion`.
`metadata.refresh {docTypes?, enums?, charts?}` (none = the default documents + the enums they use +
Хозрасчетный) runs in the connection partition only; a refresh with refused rows reports `failed`
(`rows_rejected`). A read nobody leased within an hour is `dead`; reads, like writes, go only to the chosen
writer's Connector. Reconcile deletes a stored key only inside what this refresh read (the asked documents, the
enums read, the charts read); anything else stays. `CATALOG_CORE` is not written yet.

## 10. Relay ledger (old connector, P0c)

Every `write_to_1c` / `employee_write_to_1c` relayed through the module hub, for a connection that exists,
becomes a `path='relay'` write: queued at relay, `running` on `*_ack`, final on `*_result` (same success /
posted / ref / number reading as
aiba-next's `onec_write.rs`), `failed` on a route-class answer (`ROUTE_NOT_FOUND` etc.), `uncertain` when no
result arrived within 15 minutes. Observation only — the relay is unchanged, with ONE exception: a relayed
write for a base on write v2 (its connection or binding id) is refused with
`{action:"error", error:{code:"WRITE_PATH_V2"}}` — the old Connector writing next to the new one would make
two documents. The hub restores the v2 bases at boot and follows every write-path switch at once.

## 11. aiba-next send rules (both paths)

- `write-health` decides: `v2` → v2; an explicit old answer, 404, or a tenant with no onec module → old
  relay; any other failure (timeout, 5xx) → the send is refused as retryable, never guessed onto the relay.
- `POST /writes` without an answer is sent again once with the SAME key; still no answer → the source row is
  `uncertain` (held), never `failed`.
- The dispatch row (`km.prixod_dispatch`) gets `request_id = v2:<writeId>` before the wait; a write that
  outlives the wait is finished by the reconciler (every minute, all targets). Retry on the people page
  reopens a `failed` row to `uncertain`.
- A Реализация / Поступление write carries its registered счёт-фактура as step 2 (the old Connector did it by
  itself); an Авансовый отчёт with НДС carries its «Счет-фактура полученный» as step 2 (`_fillFromBasis`).
  A landed first step with a failed later step reads as Written + a warning.
- Modes. Online = (`leaseAgeSecs` ≤ 30 and `capabilities` has `write.v2`) or `busy`; a module that sends no
  `leaseAgeSecs` counts as online.
  - `queue` (default; every caller but the bank dialog/drawer): a write still never taken on the first read,
    with the computer offline, is answered at once as queued (the bank: `status: "queued"`, `do_not_resend`,
    dispatch row `pending`); otherwise the normal wait.
  - `live` (bank `write_mode: "live"`): offline → nothing submitted, `error_code: connector_offline`,
    `can_queue: true`, dispatch row `failed`. Submitted with `expiresAt` = now + 3 min (backstop). A live write
    never taken at 30 s is cancelled unless `busy`; one never taken at the end of the budget is cancelled too
    (`connector_busy` when busy was seen). A cancel 409 means the Connector took it: keep waiting. A live send
    never cancels a write submitted as `queue` that it found through `source_in_flight`.
  - An explicit `queue` on a base not on v2 → `error_code: queue_needs_v2` (the relay is live only).
