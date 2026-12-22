# Write v2 — frozen contract (P0b, 2026-10-14)

The one document the three tracks (onec module, aiba-next, desktop) code against. Design:
`WRITE_V2_DESIGN.md`; plan: `WRITE_V2_IMPL_PLAN.md`. A change here is a change in all three repos.

## 0. Write paths and send modes (renamed 2026-10-23)

Owner (2026-10-23): "that ain't old path … we should support both, one with queue and other live writes … rename the
paths". Two levels — never mix them, never call either path "old" / "legacy":

| Level | Values | What it means |
|---|---|---|
| **Base write path** (`onec.connection.write_path`, `writePath`) | `relay` | AIBA → onec hub → the **Tauri Connector**'s socket → oscript adapter → 1C. Always **live**. |
| | `native` | AIBA → this contract's command queue → the **native connector** (device lease) → OneC.Host → 1C. |
| **Send mode** (native bases only, per send) | `live` / `queue` | `live`: a person waits, refused when the computer is off. `queue`: written when the computer is back. §11, `WRITE_V2_LIVE_PLAN.md`. |

Before the rename the path values were `old` (= `relay`) and `v2` (= `native`). Every API still ACCEPTS those two
spellings on input and every consumer reads both, but everything now WRITES `relay` / `native` (DB rows migrated).
The same holds for a write's own `path` (§7). Renamed codes: `write_path_old` → `write_path_relay`,
`queue_needs_v2` → `queue_needs_native`, hub refusal `WRITE_PATH_V2` → `WRITE_PATH_NATIVE` (consumers map both).
"Write v2" stays the name of this command contract and of the desktop capability `write.v2` — not of a path.

Who switches: tenant admin, in the web («1C yozuvlari» → base card → «Yozish yo'li») or in the Connector app
(infobase «…» → «1C writes…»), both through `PUT /api/v2/onec-writes/bases/:id/write-path` (§6), with the same
preflight shown when AIBA refuses.

Owner decisions taken (the proposals of the plan, 2026-10-14; change them here first):
1. Retry / Cancel of a write: permission `avtoprovodka.edit` on the company. Write-path flip and the
   writer choice: tenant admin only.
2. Offline: a write on a `native` base is queued with `expiresAt` = now + 30 min; a stale connector does not refuse at submit.
   Amended 2026-10-15 (owner: "support both — live writing and the queue"): that stays the default (`mode:
   queue`). A send may ask for `mode: live` (a person waiting): refused before submit when the computer is
   offline, cancelled by aiba-next when nobody took it (§11). `WRITE_V2_LIVE_PLAN.md`.
3. Desktop release: minimum-version notice only (no self-update). .NET 10 is a separate release.
4. HR: no exchange mode, ever. HR stays on the `relay` path until phase 4 (switching a base that writes HR through
   the relay to `native` is blocked by the preflight `no_hr_writes`).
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
| `body.fillFromBasis.verify` | `_fillFromBasis.verify: {"<section>": ["<column>", …]}` — that section is NOT replaced: 1C's filled rows stay and the payload's rows are compared with them (§12.4); a difference refuses the write |
| `body.strict` | `_strict:true`: an unknown attribute or section is an error, not a warning |
| `body.duplicateGuard` | `_duplicateGuard: {"any": [[term, …], …], "allow"?: [guid, …]}` on `document.create` — a strict business duplicate check inside the write gate, before any reference is resolved (§12.8) |
| `body.duplicateGuard.rows` | `_duplicateGuard.rows: [{"header"?: [term, …], "sections": {"<section>": ["[?]<Column>", …], …}}, …]` — row-tuple clauses: one row of one listed section of an existing document must match ONE of this write's row tuples on every position (§12.8, D66). The module requires it for a body whose guard has `rows`, on top of `body.duplicateGuard` |
| `body.fitText` | `_fitText: ["<header field>", …]` (1–10 names) — those string fields are CUT to the field's length with an INFO `value_fitted`, as 1C's own form does; every other too-long value is still `value_too_long`. For a copy whose whole value lives elsewhere: a 1.3 СчетФактураПолученный keeps 10 characters of the ЭСФ number its receipt carries in full (KAN, 2026-12-03). Never `Комментарий`, `Номер`, or a header field the body's `_duplicateGuard` compares — refused at submit and by the host. Not a safety directive: a writer without it refuses the long value |
| `body.createdRefs` | a `document.create` whose body asks for catalog items to be created (`СоздатьНовый` / `forceCreate` / `allowCreate` / `СоздатьЕслиНетоПусто` true, at any depth) runs in ONE 1C transaction: the cards and the document land together or not at all (a document refused after its card was made rolls the card back; a failed rollback is session-fatal). The answer names every card made: `createdRefs: [{type: "CatalogRef.<name>", clientKey, ref, name}]` — `clientKey` is the caller's key from the create spec (`"clientKey": "product-line-0"`, the purchase receipt's 0-based product line; `"contract"`), never set on the item. The module adds it to `requires` for such a body (GPT order 6, 2026-12-03). A commit that throws is a plain failure only when the transaction was still active and is rolled back; otherwise the outcome is unknown (retryable with the write started, so `uncertain`, and the session is retired). A create that finds its own marker (a retry whose answer was lost), and a settle probe with `refsAt`, answer the cards too, read back from the document |
| `body.createSpec` | a created card's attributes are typed from 1C metadata (D57): a value with no `type` takes the attribute's own single type — an enum by name / synonym (`"СтавкаНДС": {"name": "НДС12"}` or `"НДС12"`), a catalog by the lookup rules (`"ЕдиницаИзмерения": {"name": "шт"}` or `"шт"`, never a nested create); a typeless object on a composite or primitive attribute is `reference_type_missing`, a `type` that is not the attribute's own is `reference_type_not_accepted` — never a silent skip. `Родитель` is found among FOLDERS (by code / name; an `id` stays authoritative), under the new card's owner. A `Справочник.Номенклатура` spec with `allowCreate` (`СоздатьЕслиНетоПусто`) is looked up by its exact `Наименование` (active, not a folder): one hit = that existing card, reused and NOT in `createdRefs`; several = `ambiguous_reference`; none = created as asked. A read-back (`refsAt`, the host's own marker hit) never reports such a place as created — the card there may be a reused one — and says `createdRefsIncomplete`; `refsAt` spots carry `conditional: true` for it (send it only to a Connector with this capability: an older one refuses the key). Values are checked before the card is made, so `document.validate` reports them too |
| `body.resolvedRefs` | the answer also names every EXISTING card a find-or-create spec (`allowCreate` / `СоздатьЕслиНетоПусто`, no `СоздатьНовый` / `forceCreate`) resolved to (D59): `resolvedRefs: [{clientKey, type: "CatalogRef.<name>", ref, resolution, name}]` — `resolution: "reused"` when this write found it (exact name, or a pinned `id`), `"recovered"` when it was read back by marker (a host marker hit, a settle probe's `conditional: true` `refsAt` spot) where created and reused cannot be told apart. `createdRefs` stays strictly the cards this write made; a recovered spot is never in it and the answer stays `createdRefsIncomplete`. Before an exact-name card is reused, every identity attribute the spec gives and the catalog has — the classifier code (`КодИзКлассификатора` / `КодИКПУ` / `ИКПУ` / `МХИК` / `КодМХИК`), the barcode (`Штрихкод` / `ШтрихКод`), `Услуга`, the unit (`БазоваяЕдиницаИзмерения` / `ЕдиницаИзмерения`: by the spec's `id`, else `Код`, else name) — is compared with the card's: a non-empty value that differs from a non-empty card value refuses the whole write, `catalog_identity_mismatch` (ERROR, field `<field>.<attribute>`, message names the card's Наименование and Код, the attribute, the card's and the line's value); the transaction rolls back, nothing is created. An empty value on either side is no conflict; two exact-name hits stay `ambiguous_reference`. `document.validate` reports the mismatch too |
| `document.validate` | the read command `document.validate {docType, body}`: every check of a create on an object never written (§12.9) |
| `metadata.catalogs` | `metadata.refresh {catalogs}` writes `schema:catalog:<name>` rows (§9); the module requires it on such a refresh, so an older Connector never leases one |
| `read.v1` | `document.get`, `document.findByMarker`, `catalog.get`, `catalog.list`, `chart`, `tables`, `test` |
| `metadata.refresh` | snapshot of the write metadata as `META1C_WRITE_*` rows with stable keys |

Every v2 command requires `write.v2`; the module adds `body.*` for each directive the body uses, and
`body.fillFromBasis.verify` when `_fillFromBasis` carries `verify` (an older Connector is never handed one).

A safety directive (aiba-next `onec_write_v2::CAPABILITY_DIRECTIVES`, today `_duplicateGuard`) is NEVER dropped to fit
an older Connector — the write would then run unprotected (GPT round 2, P0). `onec_write_v2::missing_capabilities`
names what the base's writer does not announce in `write-health.capabilities`:
- LIVE → refused before submit, `Sent::Refused("connector_update_required", …)` (Uzbek message: update the Connector or
  queue the write); nothing reaches 1C.
- QUEUE → submitted as is (a WARN in the backend log); the module requires the capability, so the write waits in the
  queue until a Connector that announces it leases it (or it expires).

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
| `retry`, layer Transport / Busy / Cancelled, `started` is the JSON boolean `false`, not `hostFatal` | re-queued, `not_before` = now + 15 s × attempt | same |
| `retry`, any other (layer Timeout, `hostFatal`, `started` true, **`started` missing / null / `"false"` / `0`**) | write `uncertain` (never auto-retried) | re-queued |
| `failed` | write `failed`; `error_class` = `user` for Validation / kind set, else `ops` | same |
| attempts ≥ 5 | write `uncertain` (an earlier call of its own may still be inside 1C) | write `failed`, code `too_many_attempts` |
| host write gate full | layer `Busy`, `started:false` → re-queued | same |

Only an explicit `started: false` proves a step never began (2026-12-02, P0-1): an unknown `started` may be
inside 1C, so it is treated like `true`. Code: `classify` in the module's `src/sync/writes.rs`.

A v2 lease that runs out with no report: a create / catalog.create step makes the write `uncertain` at once
(the COM call may still be running on that machine — never re-run by itself); any other step is handed out
again after `lease_until + 10 min`, `failed` after 5 attempts. The ticker does this too when the Connector
stops asking for work. A replayed report after the module moved the step on answers 409 `lease_not_held` /
`command_not_running`: the desktop treats both as "already recorded".

## 5. Write states

`queued` → `running` → `done` | `done_with_warnings` | `saved_not_posted` | `partial` | `failed` | `uncertain`;
`queued` → `expired` | `cancelled`; `uncertain` → `done…` (settled by its marker) | `resolved_not_landed` (a person,
with evidence, §6 resolve-not-landed). Final: all but `queued`, `running`, `uncertain`.
`partial` = an earlier step landed, a later one failed. `uncertain` waits for a person or the settle probes (a resend
of an uncertain write is refused until it is settled or resolved). `resolved_not_landed` = a person closed an uncertain
create as not in 1C on the module's evidence; not a success, Retry may send it again.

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
  → 202 `{ "writeId", "state", "deduplicated", "marker" }`. 409 `write_path_relay` (the base is on the `relay`
  path — send it through the relay; was `write_path_old`), 409 `idempotency_key_reused`, 409 `source_in_flight` `{writeId, state}` (the same
  `sourceApp`+`sourceRef` already has an open or uncertain write — one live write per source document),
  409 `marker_in_use`, 409 `connection_deleting`, 400 `write_refused` (validator), 400
  `company_not_on_connection`, 404 `connection_not_found`. `companyId` optional: absent = the connection's
  own partition. `expiresAt` is clamped to now + 1 min … now + 24 h (default 30 min); the next step of a
  chain and a re-queued step extend it by 30 min — EXCEPT a re-queued step 0 of a `live` write, which keeps its
  `expiresAt` (§12.3: the live admission deadline never moves; the +30 min is a completion window once a step landed). `mode`: `queue` (absent) | `live`, anything else 400
  `write_refused`; recorded on the write, not part of the payload hash.
  **Live admission (2026-12-03, GPT order 5)** — the module, not only aiba-next, refuses a `live` write nobody can
  start now; nothing is stored (a resend of the same key that already has a write is answered as before). Checked
  in this order: 409 `base_unresponsive` — the writer's pinned Connector reported this base `unavailable` on a
  device lease ≤ 30 s ago (`detail` carries its reason; checked first, because a Connector leaves an unavailable
  base out of its lease, so that base's lease age goes stale while the computer is on); 409 `connector_offline` —
  no lease from the writer's computer with `write.v2` in the last 30 s and no command in hand; 409
  `connector_update_required` — the writer's Connector does not announce `command.v2`. An accepted live write's
  steps get `command.v2` appended to `requires` (after the hash), so only a Connector that receives the start
  deadline (`deadline.expiresAt`, §12.3) can take them; a queued write keeps any Connector with `write.v2`.
- `GET /writes/:id` → the write (§7).
- `GET /writes/:id/events` → `{ "events": [ {at, kind, attempt, device, durationMs, detail} ] }`.
- `POST /writes/:id/retry {by, mode?}` → only `failed` / `partial` / `expired` / `resolved_not_landed` (`uncertain` → 409
  `reconciliation_required`); same write id, same frozen body, same marker; resumes at the failed step — earlier
  `done` steps keep their result and are never leased again (a sale's failed счёт-фактура retries alone, never a
  second realization); 409 `not_retryable`, 409 `write_path_relay`. Each retry is a new execution generation
  (`generation` on the write and the step's command, never reset; `attempts` counts deliveries within one): the
  lease token is derived from the command, its generation and its delivery, so a late report of an earlier lease is
  refused and never passes for the current one; every event carries the write's `generation`; the resolve audit names
  the `attemptGeneration`. The history stays in the events (`retried {by, step, from, mode}`). The resend's create
  always runs the FULL marker lookup (a retried write is never a `firstAttempt`, whatever its attempt counter) and the
  host's `_duplicateGuard` (its `body.duplicateGuard` stays in the step's `requires`, so a Connector without it never
  leases the step — the guard is never dropped), so a document that landed without its marker is refused as a
  business duplicate.
  **Mode (GPT review 2026-12-03):** the write keeps its own mode. A `live` retry is admitted like a live send (§6
  Live admission: 409 `connector_offline` / `connector_update_required` / `base_unresponsive`, nothing changed — a
  live write is never queued silently), gets `command.v2` in the step's `requires` and a 3 min start window. Queueing
  it is the person's explicit choice: `mode: "queue"` (or `"live"` for a queued one) changes `write_v2.mode` and
  records `mode_changed {by, from, to}`. Answer `{writeId, state, mode}`.
  **Retry vs rebuild:** a rebuild is a NEW write of the same source document (new id, body, marker). Once one exists,
  the old write's retry → 409 `superseded {writeId: <the newer one>}`; while another write of the same source is
  open, the retry → 409 `source_in_flight` (the unique open-source index) — the two never run side by side.
- `POST /writes/:id/resolve-not-landed {by, reason, commandId, confirm: true}` (D55 follow-up, 2026-12-03) → closes an
  `uncertain` document create as `resolved_not_landed`. `by` (a person), `reason` (≤ 500 plain chars), `commandId`
  (the step's current uncertain command — another attempt → 409 `attempt_changed`) and `confirm` are required (400
  otherwise). Evidence, all required, from the newest answered settle probe (`read:settle:<write>:<step>:<n>`):
  `found: false`; the Connector's FENCED `quiet` attestation (`fenced: true`; the probe asks with `attest: true`)
  with `hung`, `writing` and `otherProcesses` all 0 — the quiet is established BEFORE the search, under the base's
  write fence, so a write that commits during the search is still counted (GPT P0, 2026-12-03; IPC_CONTRACT
  `findMarker`); the probe ran on the SAME machine as the attempt (`onec.command.leased_by`, else
  `executor_changed`) and, unless it is the same Connector run (`leased_instance` = `quiet.executorInstance`, from
  `device.instance`), no host process of an earlier run is left (`quiet.foreignHosts` = 0, else
  `execution_may_continue` — a restarted Connector reporting 0 is not proof); answered after the attempt's command
  changed state in the ledger (`updated_at` — its report or its lease running out, NOT when its COM call ended, which
  nobody saw); at most 60 min old.
  Missing evidence → 409 `{error, message, probeQueued}` with `error` one of `probe_required`, `probe_stale`,
  `probe_before_attempt_ended`, `execution_may_continue`, `executor_changed`, `connector_cannot_attest` (Connector
  too old or the answer not fenced), `found` (the settle ticker lands it); a fresh probe is queued (unless one is
  open) for every one of these but `found` — ask again once it answered. Other 409s: `not_uncertain`,
  `not_probeable` (not a document create). On success, in one transaction under the write's locks: the original
  command → `failed` with `error.class = resolved_not_landed` (`by`, `reason`, `probe`), the step and the write →
  `resolved_not_landed` (`finished_at` set), an event `resolved_not_landed {by, reason, step, commandId,
  attemptLedgerEndedAt, attemptExecutor {machine, instance}, probe {commandId, answeredAt, quiet, executor {machine,
  instance}}}`. Nothing is retried or created. aiba-next: `POST /api/v2/onec-writes/:id/resolve-not-landed
  {companyId, commandId, reason, confirm}`, `avtoprovodka.edit`, native writes only.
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
  never); `busy` = the writer's pinned computer holds a command right now (before a pin: a write or read command).
  `writePath`: `relay` | `native` (§0).
  Also `writerMachine` and `computers: [{machine, user, appVersion, leaseAgeSecs, busy, writesV2, isWriter,
  pinned}]` — every computer that leased in the last 7 days.
- One pinned computer runs a base's v2 writes (owner, 2026-10-15): the first of the writer's computers with
  `write.v2` to lease takes `connection.writer_machine`; v2 rows and reads go only to it; the card above is
  only its. `PUT /connections/:id/writer-machine {machine, by}` moves it, only to a computer the writer leased
  from with `write.v2` (else 409 `not_a_writer_computer`); a new writer clears the pin. aiba-next: `PUT
  /api/v2/onec-writes/bases/:id/writer-machine {companyId, machine}`, `avtoprovodka.edit`.
- `PUT /connections/:id/write-path {path: "native"|"relay", writer?, by}` (`v2` / `old` accepted) → preflight;
  409 `preflight_failed` `{checks: [{name, ok, detail}]}` (the writer choice is saved even then). `native` needs:
  writer set, a lease from the writer < 5 min ago with `write.v2`, no Tauri Connector online on the base, no HR
  written through the relay in the last 90 days. `relay` cancels the base's queued writes and ignores `writer`.
  aiba-next: `PUT /api/v2/onec-writes/bases/:id/write-path {companyId, path, writer?}`, tenant admin.
- Stats: `successRate` = (done + done_with_warnings) / finished, where `uncertain` is not finished; each day
  always carries `done`, `failed`, `uncertain` (0 when none); a range is at most 366 days.

## 7. Write object (module → aiba-next)

```json
{ "writeId": "…", "path": "native|relay", "mode": "queue|live", "connectionId": 12, "companyId": 7, "kind": "document",
  "sourceApp": "bank", "sourceRef": "tx:123", "sourceLabel": "…", "marker": "AIBA_BANK_…",
  "state": "done", "stage": "queued|writing|posting|uncertain|done", "step": 0, "steps": 1, "attempts": 1,
  "post": true, "createdBy": "aziz", "device": "BUH-PC-3",
  "queuedAt": "…", "startedAt": "…", "finishedAt": "…", "expiresAt": "…",
  "outcome": { "success": true, "message": "…", "warnings": [], "errorCode": "", "errorClass": "",
               "posted": true, "ref": "<guid>", "number": "К0000004755" } }
```
`outcome.success` = state ∈ {done, done_with_warnings}; `saved_not_posted` → success false, posted false, ref set
(a draft exists — the old `document_saved_but_not_posted` meaning); `resolved_not_landed` → success false, no ref.
`stepResults: [{op, docType, state, result, error, commandId}]` — `commandId` is the step's current attempt, the one
a resolve-not-landed names. A create step's `result` carries `createdRefs: [{type, clientKey, ref, name?}]` when the
write made catalog items with its document (§2 `body.createdRefs`; only `CatalogRef.*` types and real GUIDs are kept,
≤ 200; `name` = the card's name as 1C holds it, trimmed, ≤ 300 chars, no control characters). `createdRefsIncomplete:
true` says the list is not everything the write created: the Connector could not verify every place it read back,
the body had more than 200 places (a marker settlement asks for the first 200), or entries were dropped here. The
caller records them against its own rows by `clientKey` (a created product card becomes that line's matched card —
aiba-next stamps it on `provodka_result.product_matches` only when the line's identity and the card's name agree,
`prixod::stamp_created_matches`), so a rebuild links the card instead of creating a second one. A refused document
reports none: nothing was kept. From a Connector announcing `body.resolvedRefs` (D59) the result also carries
`resolvedRefs: [{clientKey, type, ref, resolution: "reused"|"recovered", name}]` — existing cards a find-or-create spec
resolved to, never mixed into `createdRefs`.
- **Module (aiba-next):** the step result keeps `resolvedRefs` with the same shape rules as `createdRefs`
  (`sync::writes::resolved_refs`). Only `reused` and `recovered` entries are kept, and only those with a client key;
  at most 200.
- **Backend:** the backend stamps them on their create lines like created cards (`prixod::line_cards`). The match's
  `source` is `reused` or `recovered`.
- **Write view and lookup by key:** the write view carries `idempotencyKey`, and `GET /writes?idempotencyKey=` finds
  the write by its exact key. A durable deferred send (D60) uses this to tell an accepted attempt from one that never
  reached the module. `sent_record` uses it to link a crash-orphaned receipt send record.
- **Builder routes:** `POST /connections/:conn/purchase-receipt` (ПоступлениеТоваровУслуг) and
  `POST /connections/:conn/corporate-cheque` (`corporate_cheque.rs`: an АвансовыйОтчет, plus the СчетФактураПолученный
  filled from it when the cheque is a VAT invoice). The corporate-cheque route answers `{ok, steps:[{docType, body}],
  warnings, expected:[{dt, kt?, sum}]}` (D62).
  - **Lines.** Goods lines go to «Товары». Service lines (`service: true`) go to «Прочее» with `СчетЗатрат`: the line's
    `account` → its `mappedAccount` → the profile's `accountExpense` → refused. Each service line warns
    `expense_subconto_unverified`.
  - **Request fields the backend must send.** `cheque.hasVat` (bool), `cheque.total`, and for every line `service`
    (bool). `profile.accountSettlement` is optional: when present it adds `kt` to `expected`.
  - **Refusal codes:**
    - a missing ФизЛицо/Склад ref (`profile_ref_missing`);
    - an unmatched line (`line_unmatched`);
    - a line of unknown kind (`line_kind_unknown`);
    - an inconsistent line (`line_incomplete`, or `line_vat_invalid` when the VAT does not agree with its rate within one
      tiyin);
    - a service line without an expense account (`expense_account_missing`);
    - an unknown VAT registration (`vat_registration_unknown`);
    - VAT on a cheque registered without VAT (`vat_not_registered`);
    - a missing or non-numeric total (`totals_missing`);
    - a total that does not add up (`totals_mismatch`);
    - a currency other than the som (`unsupported_currency`);
    - an unknown chart (`chart_unverified`);
    - an account missing from the chart (`account_missing`);
    - a missing supplier ИНН (`counterparty_missing`).
  - **Shapes (`kind`, D63).** `per_cheque` (the default when absent) is the above. `card_advance` is the KREA-70
    corporate-card report (`corporate_advance.rs`). Any other `kind` is refused `400 unknown_kind`. Both answer
    `orgRef`, the organization the module resolved.
    - **`card_advance` request:** `{kind, companyId, cheque:{number, date, total, currency}, advance:{ref, day, number},
      holder, warehouse, department, responsible?, orgRef, seller:{ref}, accounts:{goods, vat, advance, settle,
      expense?}, lines:[{ref, name, service, quantity, gross, vat, vatPercent}], comment}`. The field names come from
      the base's `META1C_WRITE_SCHEMA` for АвансовыйОтчет; ref slots are checked by type. No account is assumed:
      each is verified in the chart.
    - **Body:** «Авансы» = the Списание + the cheque total; «Товары» with Чек ✓ / НомерЧека (6 digits) / ДатаЧека;
      «Прочее» for services; header advance + settlement accounts; `СубконтоРасчет1` = the holder where the base has
      it (3.0 family); Date = the Списание's day 23:59:59; `Пластик` false; no СФ step.
    - **`expected`:** per movement — `{dt: goods|expense|vat, kt: settle}` for each debit, plus
      `{dt: settle, kt: advance, sum: total}`.
    - **Refusals (in order):** cheque_number_missing, date_missing, unsupported_currency, advance_missing,
      holder_missing, profile_ref_missing, org_unresolved, chart_unverified, account_missing, line_unmatched,
      line_kind_unknown, line_incomplete, line_vat_invalid, expense_account_missing, totals_missing, totals_mismatch,
      schema_unknown, schema_missing, schema_type.
    - **Duplicate guard:** `[org, Авансы.ДокументАванса]` plus `[org, НомерЧека, ДатаЧека]` per filled section.
    - **Native reads (backend plan):** a native base runs QUERY only. The advance Списание's ref and Контрагент are
      read by number + day with `refs: guid` (`advance_ref_query`), never by a `documents/…` GET.
- **Corporate reconciliation (backend).** The backend reads the posted report's movements with `refs: guid` and keeps
  only those of the exact landed registrar. It compares, in decimals:
  - each Дт total, and any unexpected Дт;
  - the Кт side (the named `kt`, else one settlement account); a Дт booked against several Кт is compared per
    (Дт, Кт) pair, and `settlement` is reported only when there is one Кт;
  - the Кт subconto against the profile's ФизЛицо, and an EMPTY subconto on a Кт account that carries the person on
    other rows (D63).

  - each `expected` entry's declared required analytics (D64): `ktSubconto` / `dtSubconto`
    `{type, ref, required: true}` against `СубконтоКт1` / `СубконтоДт1` of that (Дт, Кт) pair. Empty is a mismatch,
    a different ref is a mismatch.

  The result is `movements: {checked, ok, review, mismatches, movements, settlement, organization, analytics}`.
  `analytics` is `mismatch | partial | verified | unverified | unavailable`: `partial` = an
  `expense_subconto_unverified` warning (the expense subconto is not checked from here), `unverified` = nothing
  declared, `unavailable` = the posting was not read. `ok: true` with `partial` is not full verification.
  `organization` is `{status: ok | mismatch | unverified, ref?}`: the landed document's Организация read by its exact
  ref against the module's `orgRef`. Missing evidence is `unverified`, never `ok`. A mismatch never fails a landed
  write.
- **Card VAT precedence (purchase receipt, Q2).** A new card's `card_defaults` win over the plan's derived `card_spec`
  values, except for reserved keys.
  - The resulting order: the invoice line's charged rate (KANSL-144) → the company's card policy → the base's habit
    → none.
  - The receipt row always carries the invoice line's own rate.
- **Deferred sends (D62).**
  - Dispatch mutations are fenced by lease renewal.
  - An ambiguous submission stays open for recovery.
  - An `uncertain` row on a recovery attempt whose key holds no module write is resolved by machine evidence
    (`write_ledger::resend_on_evidence`, audit `evidence_not_sent`).
  - Sections:

    | Section | Dispatch target | Revision |
    |---|---|---|
    | `kirim` | `1c` | `v2:` |
    | `avtoprovodka` | `1c` | `v2:` |
    | `corporate` | `1c_avans` | `c1:` (lines, totals, VAT registration, seller, number, date, payment) |

  - A corporate Queue send to an offline native base answers `{deferred:true, deferred_id, queued:true, status:"pending"}`.
    When the computer is back, the same send runs again under the operation's key.
  - **Preparing (D64).** While an execution prepares its send, the dispatch row is `claimed` / `pending`
    («tayyorlanmoqda»), never `failed`. Its `claim_token` is `deferred:<op id>:<attempt>`, with a 15-minute lease.
    Only that execution's own send takes it over (`write_ledger::claim_reclaiming`: state `claimed` + the same
    `request_id` key + the same token). A person's send, another operation or a stale attempt gets `InFlight`.

  The backend checks the posted report's actual Дт totals against `expected` (`corporate_chek::reconcile_movements`).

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

Catalog schemas (GPT A, 2026-12-02): `metadata.refresh {catalogs: [<Справочник>, …]}` (≤ 500 names) adds, in the same
`Meta1C_Write_Schema` table, one row per asked catalog keyed `schema:catalog:<name>` (a document name never holds a
colon, so the keys cannot collide): `{catalogName, configurationVersion, schema:{synonym, hasCode, hasOwner,
attributes:[{name, dataType}], tabularSections:[{name, columns}]}}`. Deliberately NO `documentName` and NO
`schema.name`: every document-schema reader (onec `operation_kinds::parse_document_schema`, backend
`ved_imp_common::parse_doc_schema`, `ved_realization::parse_doc_schema`) falls back to `schema.name` when a row has no
`documentName`, so a named catalog row would be taken for a document by readers already deployed. It is the native catalog WRITER's own schema
(`CatalogWriter.SchemaOf`: attributes + Наименование / Код when the catalog has them + `Владелец` as `AnyRef` when it
is subordinate — 1C does not expose the owner list over COM, so `hasOwner` says an owner is REQUIRED, not which types).
Enums a catalog attribute uses join the enum rows. A catalog not in the configuration → `missing: ["catalog:<name>"]`,
and its stored row is reconciled away. `configurationVersion` rides on each catalog row so a reader can tell a schema
read before a configuration update (compare with the Manifest's) — stale = not validated. Never derived from
catalog items (business rows). Capability-gated: such a refresh `requires` `metadata.catalogs`
(`commands.rs::read_requirements`), so a Connector that would skip the catalogs never leases it — it waits for one
that reads them, or goes `dead`. Native `WriteMetadata.Read(…, catalogs)`, `CommandRunner.MetadataRows` /
`ReadNamespaces`; module `commands.rs::validate_read` accepts `catalogs`. Tests `ACatalogSchemaIsAMetadataRowOfItsOwnKey`
(native), `a_preflight_is_a_create_body_checked_and_answered_honestly` (module, requirements).
aiba-next reader (GPT round 2 policy): `ved_onec_schema::catalog_attributes` → `Known(names)` (row at the manifest's
current revision) / `Stale` (another revision) / `Unverified` (a row but no manifest revision to compare — never
Known) / `Missing`. `refresh_catalog_schemas` queues `metadata.refresh {catalogs}` and WAITS for the command
(`GET /api/sync/v1/connections/:conn/commands/:id`, ≤ 45 s): concurrent callers for one base share one request (a
success is reused for 2 min), a failure is not asked again for 2 min (bounded backoff; a key per attempt, never one per
day). Consumer `bank_posting_dogovor_create::contract_schema`: Known → the body is fitted to it (what the catalog lacks
is left out, logged); not Known → refresh, re-read; still not Known → `Inferred` from one synced card, which may leave
out ONLY an entry of the explicit `KNOWN_OPTIONAL_CONTRACT_ATTRS` (today `ВедениеВзаиморасчетов`: БП 1.3 has it, 3.0
not) — every other business field is kept and the native writer names it if the base lacks it; nothing readable →
the body as built.

## 10. Relay ledger (the `relay` path — Tauri Connector, P0c)

Every `write_to_1c` / `employee_write_to_1c` relayed through the module hub, for a connection that exists,
becomes a `path='relay'` write: queued at relay, `running` on `*_ack`, final on `*_result` (same success /
posted / ref / number reading as
aiba-next's `onec_write.rs`), `failed` on a route-class answer (`ROUTE_NOT_FOUND` etc.), `uncertain` when no
result arrived within 15 minutes. Observation only — the relay is unchanged, with ONE exception: a relayed
write for a base on the `native` path (its connection or binding id) is refused with
`{action:"error", error:{code:"WRITE_PATH_NATIVE"}}` (was `WRITE_PATH_V2`) — the Tauri Connector writing next to
the native one would make two documents. The hub restores the native bases at boot and follows every
write-path switch at once. Its roster lists a `native` base as `connected` while its connector leased within the
last minute (the base pickers' "can write" light).

## 11. aiba-next send rules (both paths)

- `write-health` decides: `native` (or `v2`) → the command queue; `relay` (or `old`), 404, or a tenant with no
  onec module → the relay; any other failure (timeout, 5xx) → the send is refused as retryable, never guessed onto
  the relay.
- `POST /writes` without an answer is sent again once with the SAME key; still no answer → the source row is
  `uncertain` (held), never `failed`.
- The dispatch row (`km.prixod_dispatch`) gets `request_id = v2:<writeId>` before the wait; a write that
  outlives the wait is finished by the reconciler (every minute, all targets). Retry on the people page
  reopens a `failed` row to `uncertain`.
- A Реализация / Поступление write carries its registered счёт-фактура as step 2 (the old Connector did it by
  itself); an Авансовый отчёт with НДС carries its «Счет-фактура полученный» as step 2 (`_fillFromBasis`).
  A landed first step with a failed later step reads as Written + a warning.
- Modes. Online = (`leaseAgeSecs` ≤ 30 and `capabilities` has `write.v2`) or `busy`; a module that sends no
  `leaseAgeSecs` counts as online. `baseHealth {state: healthy|degraded|unavailable, reason, ageSecs}` (null =
  never reported) is what the writer's Connector last said about the base on its device lease (`health` map,
  §12 device lease; `{}` = all healthy, so an earlier `unavailable` clears as soon as the base answers). A live
  send with a fresh (`ageSecs` ≤ 30) `unavailable` is refused before submit as `base_unresponsive`
  (`Sent::BaseUnresponsive`, "the computer is on, 1C does not answer — check 1C or queue it"), ahead of the
  online check; the module refuses the same (§6) if the card changed in between.
  - `queue` (default; every caller but the bank dialog/drawer): a write still never taken on the first read,
    with the computer offline, is answered at once as queued (the bank: `status: "queued"`, `do_not_resend`,
    dispatch row `pending`); otherwise the normal wait.
  - `live` (bank `write_mode: "live"`): offline → nothing submitted, `error_code: connector_offline`,
    `can_queue: true`, dispatch row `failed`. Submitted with `expiresAt` = now + 3 min (backstop). A live write
    never taken at 30 s is cancelled unless `busy`; one never taken at the end of the budget is cancelled too
    (`connector_busy` when busy was seen). A cancel 409 means the Connector took it: keep waiting. A live send
    never cancels a write submitted as `queue` that it found through `source_in_flight`.
  - An explicit `queue` on a `relay` base → `error_code: queue_needs_native` (was `queue_needs_v2`; the relay is
    live only).
- A sale's realization on an order GUID (Sotuv and Kirim's sale, one function: aiba-next
  `accounting::sotuv::native_body`) is sent as `_fillFromBasis {docType: ЗаказПокупателя, ref, verify: {Товары:
  [Номенклатура, Количество, Сумма]}}` with its Товары rows trimmed to those three columns (§12.4).
- «По данному заказу … уже существует» on a realization (1C's one-realization-per-order rule): aiba-next
  (`write_prebuilt_v2`) reads back the live realizations whose Сделка is an order, dated ±62 days of the sale
  (`refs: "guid"`), and keeps the ONE whose Сделка is this order → Written {ref, number, posted} + a warning. None,
  several, or a failed read → the plain AlreadyExists answer (sent, empty ref) as before — never a guess.

## 12. Correctness rules (tech-lead P0/P1 review, 2026-12-02)

Where each rule lives in code, so a bug fix starts in the right place.

### 12.1 Safe retry needs proof (module `src/sync/writes.rs::classify`)
See §4: only `error.started === false` (JSON boolean) + layer Transport/Busy/Cancelled + not `hostFatal` re-queues.
Busy is the only outcome the native host reports as not started; Timeout / Transport / host died report
`started: true`.

### 12.2 Duplicate check at execution time (native `DocumentWriter.Create`, module `command_v2.rs`)
- The host looks for the step's marker BEFORE creating anything: first in the body date ±1 day (W1 — cheap, a retry
  carries the same date), then, unless the delivery is a proven first attempt, in the whole table (an earlier attempt's
  document may have been re-dated in 1C since). A hit returns that document (`idempotent: true`), nothing new.
- `firstAttempt: true` is set on the v2 lease row only when ALL hold: a write step, `attempts == 1`, and the write has
  no `retried` event (`Leased::first_attempt`). Native: `CommandEnvelope.FirstAttempt` (a JSON boolean or refused) →
  `CommandRunner` passes it to `document.create` only. Any doubt = full scan. So a QUEUE write delivered hours later
  after a lost lease still checks the whole table.
- Q5 (changed 2026-12-02, GPT review): a deletion-marked document carrying the marker REFUSES the write — ERROR
  `marker_document_deleted`, unprocessable, nothing created. Someone deleted what this write already made; recreating
  it silently would undo that. To rebuild it, send it again from AIBA: a new send has a new key and a new marker.
- The marker only proves THIS write ran before. A payment the accountant entered by hand, or an import, has no marker:
  that is the business duplicate check, §12.8.

### 12.3 Three different clocks (module `writes.rs` Requeue SQL, native `CommandRunner`)
| Clock | Value | Who enforces |
|---|---|---|
| Live admission deadline | the write's `expiresAt` → v2 row `deadline.expiresAt` | native: before the ack, and AGAIN after the ack lands (an ack past the deadline never starts the command: `Refused`, `started:false`); the host write gate waits only until `min(now + GateTimeout, startBy)`. `startBy` = the deadline, sent on EVERY live mutation (`create`, `post`, `catalog.create`, …; `CommandRunner` when `Mode == Live && ExpiresAt && IsWrite`), never on a read. The host keeps it per request in `WriteWait.StartBy` (AsyncLocal), so every write budget of that request (`DocumentWriter`, `CatalogWriter`, `WriteService.RunGated`) is capped by it, and no other request's |
| Completion window | +30 min once a step landed (next step of a chain, a re-queued later step) | module |
| Queue expiry | `expiresAt` (default 30 min), extended +30 min on requeue | module ticker |
A re-queued step 0 of a LIVE write never moves `expiresAt` (a person is waiting; retrying must not outlive their wait).

### 12.4 `_fillFromBasis.verify` — rows proven, not dropped (native `DocumentWriter.VerifyBasisRows`)
After `Заполнить(Основание)`, a verified section is not cleared: 1C's rows stay (accounts, units, write-off method are
the configuration's). The payload's rows are compared with 1C's on the listed columns: non-number columns form the
key, number columns are SUMMED per key — so a fill that joins two rows of one item card (or keeps them apart) still
matches, and a changed item / quantity / sum, a missing or extra row does not. Mismatch → ERROR `basis_rows_differ`
(first 3 differing keys, both sides), nothing written: an order edited in 1C since the payload was built (another
item, quantity, price, a partial shipment) refuses instead of booking rows nobody sent. A verify section with no
payload rows → ERROR `basis_verify_rows_missing`; a payload row missing a verify column →
`basis_verify_column_missing`. Match → INFO `basis_rows_verified`. Live-proven on KAN 2026-12-02 (match: E2E20260003;
mismatch qty 2 vs 3: refused, nothing written).

Which columns the sale sends (aiba-next `sotuv.rs::basis_verify_columns`): always Номенклатура, Количество, Сумма; plus
СтавкаНДС, СуммаНДС and Размещение when EVERY row carries them. Not verified, on purpose: Цена (summed per item it would
refuse a legitimate row join; quantity + sum per item pin it), discounts (no discount column; Сумма is after discount),
the unit (1C keeps the order's unit). A partial or edited shipment is NOT supported: aiba-next shows
`basis_rows_differ` as «1C dagi buyurtma bu sotuvdan farq qiladi … qisman jo'natma qo'llab-quvvatlanmaydi».

After 1C answers «already exists» (one realization per order), aiba-next links the sale to the realization 1C holds for
that order only when its rows (item, quantity, sum, per item) equal the ones sent (`sotuv.rs::existing_realization_for_order`,
`Existing::Same`); other content → `Existing::Differs`, a warning, the row is not linked.

### 12.5 Bank account by history, bounded (native `RefResolver.LastUsedAccount`)
When several active bank-account cards share one НомерСчета, the host picks a card only if exactly one of THE
CANDIDATES appears on posted documents of THIS document type, THIS organization, dated within 365 days before the
document date (+1 day). Two → INFO `duplicate_bank_account_history`, no pick (refusal path). Never "most used ever".
No organization resolved on the document → no history is read at all (INFO `duplicate_bank_account_history`, no pick):
another organization's payments say nothing about this one's account (`RefResolver.CanReadHistory`).

### 12.6 Currency and rate with a basis (native `DocumentWriter`, unchanged — documented because it was questioned)
FillEmpty (which includes the currency/rate fill) runs only when there is NO `_fillFromBasis`. With a basis only a
still-empty header currency is filled after `Заполнить`. Precedence: payload > basis fill > contract
ВалютаВзаиморасчетов > regulated currency. Rate (`DocumentWriter.RateVerdict`, 2026-12-02):
- regulated currency: a positive rate is kept; a payload-given rate is kept as sent; otherwise 1/1 is filled;
- foreign currency: a positive rate from the payload or the basis is kept; otherwise nothing is invented — WARN
  `currency_rate_missing` (never 1), and 1C's own rules decide at posting.

### 12.7 Base unit (native `RefResolver.BaseUnit`)
A row with an item and no unit takes the item's own base unit (1.3 `БазоваяЕдиницаИзмерения`, 3.0 `ЕдиницаИзмерения`)
when the column takes its type; Коэффициент 1. Read once per item GUID + column types per operation (a miss kept).

### 12.8 Business duplicate guard (native `DocumentWriter.CheckBusinessDuplicate` / `GuardQuery`, `WriteBody.DuplicateGuard`)
The marker (§12.2) cannot see a document nobody wrote through this write — a payment the accountant entered by hand or
imported from Klient-Bank while the write waited in the queue. aiba-next's send-time probe
(`bank_posting_onec_dup::probe_query_where`, `onec_dup_gate`) asks the base before submitting; the guard asks the SAME
rule again inside the host's write gate, right after the marker check and before `СоздатьДокумент`.

Shape: `_duplicateGuard: {"any": [[term, …], …], "allow"?: [guid, …]}`, 1–4 clauses (OR) × 1–12 terms (AND), 1–10
allowed documents; module validator `commands.rs::guard_term_ok` / `guid_ok`, capability `body.duplicateGuard`.
Row-tuple clauses (`"rows"`, capability `body.duplicateGuard.rows`) are described below; they count toward the 4.
Term = `[?]Field[.Column][:mode][|Alt…]`:
- plain — equal to this write's own value;
- `:day` — same calendar day; `|Alt` = other date fields of the existing document (only on a header `:day` term), e.g.
  `Дата:day|ДатаВходящегоДокумента` (an import keeps the bank's date there);
- `:near` — within max(1, 0.1 %) in whole tiyin, the twin of aiba-next `near_cents`;
- `:empty` — the existing document's string field is empty;
- `Section.Column` — some row of the existing document has it (EXISTS subquery); plain or `:near` only. Rows of this
  write that disagree (a split payment) → the term matches a document with ANY of them (`(Т.X = &p_0 ИЛИ Т.X = &p_1)`);
- `?` prefix — the field may be absent from THIS configuration's metadata; only then is the term left out. When the
  configuration has the field the term is required like any other. Never "absent from the write".

**Row-tuple clauses (`rows`, capability `body.duplicateGuard.rows`, D66, 2026-12-03).** `Section.Column` terms are
checked independently, each against the set of this write's values — fine for a bank payment, wrong for a document that
aggregates many items: a monthly АвансовыйОтчет with cheque A (A-1, 5 Nov) and cheque B (B-2, 20 Nov) "matched" an
existing report holding A-1 on one row and 20 Nov on another (false `business_duplicate`). A rows clause keeps each
row's identity as a tuple:

```json
"_duplicateGuard": {
  "any":  [ ["Организация", "Авансы.ДокументАванса"] ],
  "rows": [ { "header": ["Организация"],
              "sections": { "Товары": ["НомерЧека", "ДатаЧека", "?Поставщик"],
                            "Прочее": ["НомерЧека", "ДатаЧека", "?Поставщик"] } } ],
  "allow": [ "<guid>" ]
}
```

- `any` and `rows` are both optional, at least one is given; together 1–4 clauses (OR). A rows clause: `header` 0–12
  header terms (the same syntax and rules as above; `Section.Column` is refused there), `sections` 1–4 sections, each a
  list of 1–12 columns (`[?]Name`, no modes). The lists are POSITIONAL — position i is the same identity field in every
  section — so they must all have one length; each needs at least one required column; a column named twice is refused.
- A document matches a rows clause when it is active, ALL header terms match, AND one row of ANY listed section of it
  matches ONE of this write's tuples on ALL of the tuple's positions on that same row:
  `header И (Д.Ссылка В (ВЫБРАТЬ Т.Ссылка ИЗ Документ.<Doc>.<S1> КАК Т ГДЕ (tuple 1) ИЛИ (tuple 2) …) ИЛИ Д.Ссылка В (… <S2> …))`.
  A date column compares by calendar day (`>= day И < day+1`), any other by equality (a reference by reference). Values
  only as parameters (`g<clause>_t<tuple>_<position>`).
- This write's tuples: every row of every listed section the write fills, each value read with the same non-creating
  resolver as a term. Distinct tuples only, at most 200 (more → unavailable). A required column with no value, or one
  that cannot be read → the clause is UNAVAILABLE (never "drop that position"). An optional `?Column` with no value in a
  row — or with a value 1C does not hold yet (a `?Поставщик` the write would create) — is left out of THAT row's tuple
  only (a wider match, never a narrower one): the required columns still identify the row. A row holding a REQUIRED value
  1C does not hold yet cannot be on an existing row: that tuple is skipped; when every tuple is skipped the clause cannot
  match (counted, as above). A write that fills none of the listed sections → unavailable. Every listed section is
  searched, also one this write does not fill (a cheque written to Товары is found under Прочее).
- The existing side, checked FIRST: every listed section must exist in this configuration and carry every required
  column (else unavailable — a required protection never downgrades, also when every tuple of this write would be
  skipped); an optional column the section lacks is left out for that section only. A tuple left with no column in a
  section → unavailable.
- `allow`, `duplicate_match`, `business_duplicate`, `duplicate_check_unavailable`, `duplicate_guard_clear` work as for
  `any`; the refusal's wording names the clause as `Организация + same row of Товары(НомерЧека + ДатаЧека + ?Поставщик)
  or Прочее(…) [N row tuple(s) of this write]`.
- A Connector without `body.duplicateGuard.rows` refuses a body with `rows` at parse (unknown key in `_duplicateGuard`),
  so the module must require the capability; it must never re-send such a guard as `any` terms.

**Strict (GPT round 2, P0).** Every term is required; none is ever dropped (dropping widened the clause into false
matches, and with every term gone the check was skipped — both fail-open, both seen live). A term that cannot be asked
— the document type lacks the field (no `?`), this write has no value for it, its value cannot be read, the mode does
not fit the type — makes its clause UNAVAILABLE. The other clauses are still asked (a duplicate they find is the more
useful answer); then, if any clause was unavailable: ERROR `duplicate_check_unavailable` (unprocessable, nothing
written, every reason listed). A guard value the write itself gets wrong (a reference not found, a malformed date) is
refused with the write's own diagnostic, not as "unavailable".

**Before any reference is created (GPT round 2, P1).** `CreateIn` runs the guard before the header and rows are
converted: resolving may create catalog items (a counterparty, a contract), and a refused duplicate must leave nothing
behind. The guard reads its own values through a second `RefResolver` with `DryRun = true` (owners first: a contract /
account under its Организация / Контрагент; scratch diagnostics). A reference 1C does not hold yet (`would_create`) —
or a contract / account whose owner is new — cannot be on an existing document: its clause cannot match (counted, said
in the clear INFO, never refused). Enum values count as filled (`RefResolver.IsFilledRef`: an enum's XMLСтрока is its
name, not a GUID — before the fix every `ВидОперации` term was silently dropped, seen live on Kanstik).

Deletion-marked documents never count. A hit → ERROR `business_duplicate` (unprocessable, nothing written, first 3 hits
named: number, date, posted). Clean → INFO `duplicate_guard_clear`.

**allow (audited override, GPT round 2, P1).** An accountant who was shown a matching 1C document and confirmed this
payment is separate sends `allow: [<that document's GUID>, …]`. Only those documents are let through (INFO
`duplicate_guard_allowed` names them); any OTHER matching document still refuses the write. The query asks
`ПЕРВЫЕ 3 + |allow|` so allowed documents do not hide others. A confirmation never removes the guard.

**duplicate_match (machine-readable refusal, GPT fence-pack review, 2026-12-03).** A `business_duplicate` refusal
also carries one INFO diagnostic per matching document that was not allowed: `{code: "duplicate_match", message:
"№… of dd.mm.yyyy (posted|not posted)", ref: "<GUID, lower-case>"}` (in the stored error's `data.fillDiagnostics`).
These refs are exactly what an accountant may confirm; the backend's EDO override (aiba-next
`onec_dup_override.rs`) offers them, binds the confirmation to refs + company + base + document + user + body hash
(the step body with its guard rule; only `allow` is outside the hash) for ≤ 24 h, needs the confirmer to hold
`avtoprovodka.dup_override`, and spends it on one logical write (idempotency key `kirim:<doc>:1c:dupov-<id>`, so a
resend, a concurrent send or a replay after a lost answer is the same module write; its frozen body keeps the
`allow`, so retries need no new confirmation). A send that used an override and is refused for a NEW match gets an
offer of the whole current set (`supersedes` the earlier one); a queued write refused later gets its offer from the
reconciler (`km.onec_dup_send`), shown by `GET …/documents/:doc/duplicate-override?infobase_id=`.
Live on signum: TA000000521 refused the second write with `duplicate_match` = its GUID; `allow` = that GUID wrote
TA000000522; the same `allow` once more was refused because TA000000522 was a new, unconfirmed match.

Bank payments (aiba-next `bank_posting_onec_dup::native_guard(key, payload, allow)`, sent by
`bank_posting_write::send_bank_v2`; every term names something the payload carries):
- a real Вх.номер on the payload: `[Дата:day|ДатаВходящегоДокумента, ВидОперации, СуммаДокумента:near, НомерВходящегоДокумента]`;
- always: `[Дата:day|ДатаВходящегоДокумента, ВидОперации, СуммаДокумента, Контрагент, РасшифровкаПлатежа.ДоговорКонтрагента]`
  (ВидОперации / Контрагент / contract only when the probe key has them — the key's sides come from the payload,
  `DupKey::of_write`; `СчетОрганизации` joins both on a credit_savings write). The payload puts the contract on the
  rows only, so a header `ДоговорКонтрагента` is never asked.
- `allow` = the GUIDs of the documents the send-time probe found at the confirmed send (`onec_dup_gate`; the probe asks
  `Д.Ссылка` with `refs: "guid"`, `OnecDoc::reference`). They are written to the confirmation's audit row
  (`km.activity_log` `confirm_resend`, `metadata.allowed_documents`). A document whose reference was not read is not
  allowed — the guard still refuses it. Never-before-seen matches refuse too: the accountant confirmed only what they saw.
- The second clause is stricter than the probe (the probe skips a document whose own Вх.номер differs). Two real
  payments to one counterparty under one contract, of one sum on one day, are therefore refused and wait for the
  accountant's confirmation instead of being written twice.
- The guard compares НомерВходящегоДокумента as the exact string; the probe normalises it (no spaces, «№» or leading
  zeros). A Klient-Bank import that wrote «000123» for our «123» is caught by the send-time probe, not by the guard.
- A Connector without `body.duplicateGuard` never runs a guarded write (§2): live refused, queued waits.
- Two simultaneous submissions from separate devices: a base's v2 writes are leased only by its ONE pinned writer
  machine (module `commands.rs::lease_prologue`: the writer's first `write.v2` computer takes `writer_machine`, the
  others stand by until a person moves the pin), and the host runs every create of a base inside that base's write
  gate — so two guarded creates of one base are serialised and the second one's guard sees the first document.
  Residual risk: (1) a desktop that names no machine counts as the pinned one (`on_pinned`); every native Connector
  names its machine, and a desktop without `write.v2` is never handed a v2 row; (2) a person booking the same payment
  in 1C between the guard's query and `Записать` (milliseconds, outside AIBA) is not covered.
- Not yet on kansler_bank (`kansler_bank_write.rs`): it has no send-time probe and no confirm/override path, so a
  refusal there would have no way out. Decided with that workflow (GPT order item 1).

### 12.9 Preflight validation (native `DocumentWriter.Validate`, module `POST /connections/:conn/validate`)
`document.validate {docType, body}` runs the body through `CreateIn` with `dryRun: true`: schema and types, `_strict`,
reference resolution (an item the payload asks to create → INFO `would_create`, never made — `RefResolver.DryRun`), the
marker (when the body carries one), the business guard (§12.8), `Заполнить(Основание)` and its verify (§12.4) on an
in-memory object, then 1C's own `ПроверитьЗаполнение()` (`CheckFilling`: false → WARN `fill_check_failed` with 1C's
messages — 1C runs that check at posting; unavailable → INFO `fill_check_unavailable`). The object is never written.
It runs inside the base's write gate (it sees the base the next write will; it can wait behind a write).

Host answer: `{valid, postingChecked: false, document, existing?: {id, number}, diagnostics}`. `existing` = the
body's marker is already on a document (a create would return it). A refusal (`WriteRejected`) is `valid: false`
with its diagnostics.

Module (`sync/writes.rs::validate_document`, read kind `document.validate`, capability `document.validate`): checks the
body like a create (directives, text; the marker optional — before the first send there is none), refuses a relay base
(409 `not_native`), and answers 200 with `state`:
- `validated` / `invalid` — the host's verdict and diagnostics, plus what they mean, told apart (GPT round 2, P1;
  `writes.rs::preflight_checks`, derived from the diagnostics):
  - `verdict`, worst first: `invalid` (an ERROR) · `draft_valid_depends_on_creation` (the write would create catalog
    items — `would_create`; the preflight left those fields unset, so 1C's fill check is not conclusive) ·
    `draft_valid_fill_failed` (`ПроверитьЗаполнение` failed: a save may pass, posting would be refused) ·
    `draft_valid_fill_unchecked` (the fill check could not run, or said nothing) · `draft_valid` (all ran and passed);
  - `checks: {draft: valid|invalid, fill: passed|failed|unavailable|not_run, dependsOnCreation: [{field, message}],
    duplicate: clear|duplicate|unavailable|allowed|not_asked, posting: "not_checked"}`.
  `valid: true` alone only means a draft save would be accepted;
- `validation_failed` — the Connector could not run it (an unknown document type, a COM failure);
- `validation_pending` — no writer with the capability leased in the last 30 s (`connector_offline`), or no answer in
  60 s (`timeout`; a still-queued command is retired). NOTHING was validated then; the write itself still makes every
  check when it runs.
`postingChecked` is always false: `validated` is not a promise that 1C writes or posts the document (its own
ОбработкаПроведения, period locks and balances are only met at the real write).

aiba-next: `onec_write_v2::validate` / `read_validation` (a module validator refusal → `invalid`; an old module or any
failure → `validation_pending`; a relay base → none). The bank dry run asks it when the request says `preflight: true`
(`BankSendIn::preflight`, only with `dry_run`) and the send would go at all, with the exact body a native send writes
(guard included); the answer rides as `preflight` (null = not asked).
