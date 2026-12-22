# IPC contract — v1

Transport decision: DECISIONS D28 — named pipes between supervisor and hosts, one HTTP
endpoint on the supervisor. This document is the contract both sides implement. It is v1:
additive changes are fine; a breaking change bumps `v`.

```
WinUI / cloud relay / curl
        │  HTTP/1.1 JSON, 127.0.0.1 only, X-AIBA-Token
        ▼
  OneC.Supervisor  ──────── named pipe per host (per-user ACL) ────────►  OneC.Host (8.3.15)
                   └─────── named pipe per host ──────────────────────►  OneC.Host (8.3.18)
```

## 1. Pipe transport (supervisor ↔ host)

- **Name**: `aiba-onec-<hostKey>-<supervisorPid>-<nonce>`, e.g.
  `aiba-onec-8.3.15.1565-x64-4120-3f9a1c2e`. The nonce is fresh for every host instance, so a
  restarted or recycled host, a second supervisor in the same process, or a stale host from a
  dead supervisor can never be reached by mistake.
- **Who listens**: the host creates the pipe server. **ACL**: current user only (plus
  SYSTEM); `FILE_FLAG_FIRST_PIPE_INSTANCE` so nothing can squat the name first.
- **Bootstrap**: the host is started with `serve --pipe <name>`. Its first stdin line is the
  config JSON (comcntr path, bases with credentials, budget). Credentials never touch disk
  and never cross the pipe. After that stdin carries nothing; **stdin EOF = supervisor gone
  → host exits.**
- **Framing**: each message is `uint32 little-endian length` + `length` bytes of UTF-8 JSON.
  Max frame 64 MB; a larger frame is a protocol error and closes the connection.
- **Multiplexing**: one connection carries many requests concurrently. Requests carry an
  `id`; responses echo it; responses may arrive in any order. Writes are serialised per side.

## 2. Envelope

Request:

```json
{ "v": 1, "id": 42, "op": "read", "base": "kansler", "deadlineMs": 30000, "args": { } }
```

Response:

```json
{ "v": 1, "id": 42, "ok": true, "elapsedMs": 3, "result": { } }
{ "v": 1, "id": 42, "ok": false, "elapsedMs": 9, "error": { } }
```

Events (host → supervisor, `id` absent): `{ "v": 1, "event": "ready", ... }` once after the
pipe is up.

## 3. Operations

| op | base | args | result |
|---|---|---|---|
| `health` | — | — | `{ pid, comcntr, comcntrVersion, uptimeMs }` |
| `stats` | — | — | resource sample + pool stats per base |
| `version` | yes | — | `{ platformVersion }` (1C's own `ВерсияПриложения`) |
| `test` | yes | — | `{ configuration, synonym, configurationVersion, platformVersion, ms }` (metadata probe, D32) |
| `read` | yes | `entity, fields[], limit, orderBy?, desc?, from?, to?, refs?` | `{ rows: [ {field: value} ], sessionId }` |
| `catalog` | yes | `catalog, limit?=100, offset?, fields[]?, filters{}?, after?, skipTotal?` — or `catalog, id` | `{ rows, totalCount, next, ignoredFields, sessionId }` — or `{ row }` (D33) |
| `slices` | yes | `kind (information\|accumulation\|accounting\|document), name, parts?=4, from?, to?` | `{ slices: [{ from, to, rows }] }` — balanced period slices for a parallel cold read (D35) |
| `tables` | yes | — or `details: [table…]` | `{ tables: [{ table, name, synonym, family, isMovement }] }` — every catalog, document, chart of accounts and register (names + synonyms, cached like schemas; 1 656 on bilim in 3 s); with `details`, the given tables with `family` (`reg_info_recorded` / `reg_info_independent`) and `isMovement` read from 1C — Sync "Add table" (2026-10-01) |
| `register` | yes | `kind (information\|accumulation\|accounting), register, limit?=100, offset?, cursorDate?, order?=desc, to?, skipTotal?, recorderDocument?, recorderId?` (the last two: one document's movements, 5.9); sync (S3): `syncKeys?` (every recorded row gets `recorderRef`, `lineNo`, every row with an organisation `orgRef`; independent information registers page by natural key and each row gets `naturalKey`), `afterLine?` (by-recorder page after that НомерСтроки), `afterKey?` (independent register page after that key) | `{ rows, totalCount, nextCursorDate, nextCursorSkip, hasMore, sessionId, nextLine?, nextKey? }` (D34) |
| `versions` | yes | `table (Документ.X\|Справочник.X\|ПланСчетов.X), after?, limit?=5000` — or `table, ids[]` | `{ rows: [{ id, version }], next, sessionId }` — or `{ rows }` (ids missing from the answer are gone from 1C). Sync §6/§12 |
| `chart` | yes | `chart, limit?=1000, offset?` | `{ rows, totalCount, hasMore, sessionId }` — the old `/api/charts/{name}` rows (every column of `ВЫБРАТЬ *`, by Код) |
| `document` | yes | `document, limit?=100, offset?, fields[]?, filters{}?, cursorDate?, order?=desc, after?, tabular?=true, from?, to?, skipTotal?` — or `document, id` — or `document, ids[]` | `{ rows, totalCount, nextCursorDate, nextCursorSkip, next, ignoredFields, document, sessionId }` — `{ row }` — `{ rows }` (D33) |
| `create` | yes | `docType, body{}, post?=true, exchange?` — body = the old adapter's create body (D38) | `{ id, number, date, posted, created, idempotent, document, requestedDocumentName?, fillDiagnostics?, sessionId, createdRefs?, createdRefsIncomplete?, resolvedRefs? }` — `createdRefs [{type, clientKey, ref, name}]` = cards this write made; `resolvedRefs [{clientKey, type, ref, resolution, name}]` = existing cards a find-or-create (`allowCreate`) spec resolved to, `resolution` `reused` (found by this write) or `recovered` (an idempotent hit read back by marker, created or reused unknown) — D59. An exact-name card whose identity attribute (classifier code, barcode, `Услуга`, unit) contradicts the spec refuses the write: `catalog_identity_mismatch` |
| `update` | yes | `docType, ref, fields{}, post?, autoUnpost?=false` | `{ id, updated, posted, autoUnposted, reposted, fillDiagnostics?, sessionId }` |
| `post` | yes | `docType, ref` | `{ id, posted, number, sessionId }` |
| `unpost` | yes | `docType, ref` | `{ id, unposted }` |
| `markDeleted` | yes | `docType, ref, mark` | `WriteResult` |
| `delete` | yes | `docType, ref, hard?=true` (false = deletion mark) | `{ id, deleted }` / `{ id, marked }` |
| `findOwned` | yes | `docType, prefix` | `{ refs: [guid] }` |
| `findMarker` | yes | `docType, marker, date?, attest?, refsAt?` | `{ found: true, id, number, posted, document, date, createdRefs?, createdRefsIncomplete?, resolvedRefs? }`, or `{ found: false }`; `refsAt: [{field, section?, row?, type?, clientKey?, name?, conditional?}]` (≤ 200; `section` + 0-based `row` together; `conditional: true` = the spec only had `allowCreate`, so the card there may be a reused one: never reported as created, the answer is `createdRefsIncomplete` — D57 — and its verified card comes back in `resolvedRefs [{clientKey, type, ref, resolution: "recovered", name}]` — D59) names where the write's body asked to create a card — a found answer then carries `createdRefs [{type, clientKey, ref, name}]` read from the document at those places (the cards landed in the same transaction; an empty place is skipped), so a write whose answer was lost settles with its cards (GPT fence-pack review, 2026-12-03); a malformed `refsAt` refuses the call; with `attest: true` (the module's settle probe, `document.findByMarker`) a not-found answer is `{ found: false, quiet: { hung, writing, atUtc, fenced: true, otherProcesses, foreignHosts, executorInstance } }` — D55 `resolve_not_landed` evidence, established BEFORE the search (GPT P0, 2026-12-03): the host closes the base's write fence (`WriteGates.Quiesce`: no new write enters — one that arrives waits within its own budget and is answered Busy, nothing started), waits up to `ReconcileDrain` (10 s) for the writes already in flight (arrived, waiting for their gate, or running) to leave, and only then searches; the search itself passes its own fence (thread-bound owner). `writing` = writes of the base still in flight when the drain ended; `hung` = calls of the base still inside 1C, max of before and after the search (an abandoned call is counted hung on its renter's thread before its gate is left, so no call is ever neither); `otherProcesses` (supervisor, max of before and after) = retired host processes that served the base and still run; `foreignHosts` (supervisor) = `OneC.Host` processes on the computer this supervisor does not own (an earlier Connector run's); `executorInstance` = this Connector run (`Supervisor.Instance`, also sent as `device.instance` on every device lease). All of `hung`, `writing`, `otherProcesses` 0 and `fenced` = no write of the base can still land through this Connector run |
| `sweep` | — | — | `{ retired }` |
| `cancel` | — | `targetId` | `{ cancelled: bool }` |
| `fault` | yes | `hangMs, count?=1` | `{ armed, hangMs, count }` — D55 dev fault: the base's next `count` calls sleep `hangMs` inside the session thread. A host started without `AIBA_HOST_FAULTS=1` refuses it |
| `budget` | — | `maxSessions, maxWorkingSetMb` (both ≥ 1) | `{ maxSessions, maxWorkingSetMb }` — D55: moves the host's ceilings at run time while one platform's budget is split between its processes. Lowering never closes a session in use; new ones are refused (idle ones of other bases evicted) until the host is back under it |

Pool stats per base (in `stats`) carry, besides the counters, D55's health: `state`
(`healthy | degraded | unavailable`), `stateReason`, `hung` (calls still inside 1C after their callers gave
up), `hungSinceUtc`, `connectingMs` (the oldest Connect still running, null when none), `lastConnectMs`.
`stats` itself carries the host's ceilings: `budgetSessions`, `budgetWorkingSetMb`.

**Pool events (stderr).** The host writes one line per pool event to stderr, prefixed `POOL `:
`<event> base=<name> key=value …`. Events: `connect_start sessions`, `connect_end session ms sessions`,
`connect_failed ms error`, `connect_handoff session ms`, `connect_late_end` / `connect_late_failed session ms sessions`,
`call_hung session busyMs hung`, `hung_returned session ms hung`, `probe_failed session`,
`session_closed session reason sessions` (`idle | recycle | evict | broken`), `budget_refused reason` (when refusals
start, not per renter), `breaker_open failures cooldownS error`, `breaker_closed`. `error` is the category and the
first line of the message only (≤ 160 chars) — never a connection string, payload or document content. Successful
queries are never logged. The supervisor adds `pool <hostKey> pid=<pid>` and keeps them in `/v1/events`; its own
host lifecycle (start, ready with budget, isolation, routes moved, retirement, budget changes) is logged there too.

`WriteResult`: `{ ref, number, kind, sessionId }`. Values: strings, numbers, booleans,
ISO-8601 dates, `null`.

`create` body (D38) — the old keys: `Date` (required, `yyyy-MM-dd[THH:mm:ss]`), `Номер`,
`Комментарий` (required, starts with the AIBA marker), `_idempotencyMarker` (`AIBA_<KIND>_<id>`,
which `Комментарий` must contain followed by `:`), any attribute, `tabularSections` or bare
section arrays. A reference is `{ "type": "CatalogRef.X" | "ChartOfAccountsRef.X" |
"DocumentRef.X" | "EnumRef.X" | …, id | ИНН/tin | Код/code | Номер | Наименование/name |
НомерСчета | Владелец/owner | value }` or a bare string (exact name or code; enum name or
synonym); `type` may be left out when the field has one reference type. A value that cannot be
used refuses the whole document: HTTP 422, `error.kind = "unprocessable"`,
`error.data.fillDiagnostics = [{ code, level, field, message }]` — nothing is written. A 1C
refusal of the write is `Runtime` (422) with 1C's messages in `error.message` and the same
`error.data`. An existing active document carrying the marker is returned with
`idempotent: true, created: false` (201), as it is — a draft is not posted. Reference columns in `read` depend on `refs`: `"text"` (default) —
1C's presentation, computed in the query; `"guid"` — the reference GUID; `"both"` —
`{ "ref": guid, "text": presentation }`. Writes accept scalar fields only (D19).

`catalog` rows have the old adapter's shape and value rules (D33): `id, code, name,
deletionMark, parent, isFolder, Владелец, <attributes>, orgRef, tabularSections`; references
as Наименование → Код → Номер → GUID, enums as value names, dates `yyyy-MM-ddTHH:mm:ss`;
an empty reference or Неопределено is `null`, while an empty date and 1C NULL (an attribute
that does not apply to the row) are `""` — as the old adapter sends them (same rules for
`document` and `register` rows).
`limit: 0` = count only. `after` = GUID of the previous page's last row (zero GUID = first
page); `next` is that GUID for the page just returned, `null` at the end. `totalCount` is `-1`
when skipped (`skipTotal`, or any filter). `fields: []` = base fields only, no tabular
sections; names that are not attributes come back in `ignoredFields`. `filters` are equality
on field paths; `_ownerInn` means `Владелец.ИНН`.

`document` rows: `id, number, date, posted, deletionMark, <attributes>, orgRef,
tabularSections`. A list row has only non-empty sections; `id` / `ids` rows have every
section (`[]` when empty) — the old routes' two shapes. Date-cursor paging: send the previous
page's `nextCursorDate` as `cursorDate` and `nextCursorSkip` as `offset` (same `order`).
Keyset paging: `after` / `next` as for catalogs. `totalCount` counts the `[from, to)` window
only (not filters), `-1` when `skipTotal`. Filters: `date` (a whole day), `period_start`,
`period_end`, `contract_number`, `contract_date`, the aliases `posted`, `deletionMark`,
`number`, or a field path. `ids` returns found documents in request order; unknown ids are
absent. Bank types answer to either configuration's name; `document` in the result is the
resolved one.

`register` rows: every column of `ВЫБРАТЬ *` in order (old keys), accounting rows plus
`СчетДтКод`, `СчетКтКод`, `recorderRef`, `lineNo`, `orgRef`. Paging for every kind: send
`nextCursorDate` as `cursorDate` and `nextCursorSkip` as `offset` (same `order`) while
`hasMore`; `to` is an exclusive upper bound on Период (a cold-read slice).

## 4. Errors

`error` mirrors `OneCException` field for field (D14):

```json
{
  "layer": "Runtime", "hr": "0x80020009", "oneCCode": 1001, "scode": "0x00000000",
  "source": "1C:Enterprise 8.3.15.1565", "message": "Failed to post: \"…\"!",
  "op": "Invoke", "member": "Записать", "base": "kansler", "platformVersion": "8.3.15.1565",
  "retryable": false, "sessionFatal": false, "hostFatal": false
}
```

With `kind: "notFound"`, `notFoundScope` says what is missing: `object` (the table exists, the
GUID does not — the only not-found a sync may turn into a delete) or `metadata` (no such table).

Extra layers for transport-level failures:

| layer | when |
|---|---|
| `Validation` | bad arguments — never reached 1C |
| `Timeout` | the deadline passed |
| `Cancelled` | a `cancel` for this id arrived first |
| `Busy` | host in-flight limit reached (backpressure); `retryable: true` |
| `Transport` | pipe broken, host gone (supervisor side only) |

## 5. Deadlines and cancellation

- Every request has a deadline (`deadlineMs`, default 60 000, max 600 000). The host starts
  a `CancellationTokenSource` with it; `cancel` trips the same source.
- A 1C COM call already running **cannot be interrupted**. Cancellation takes effect before
  the call starts, between calls (e.g. between rows of a read), and while waiting for a
  session or a write gate. A session whose work was abandoned mid-call is retired (D07
  follow-up), never reused. It keeps its budget slot until 1C returns (D55). While half the base's sessions
  are stuck that way, or a Connect has run past `ConnectWait` (120 s), the base answers at once with a
  retryable error, `category: "unresponsive"`, and nothing is started.
- The response is still sent (`Timeout` / `Cancelled`), so the caller's `id` always resolves.
- The supervisor applies its own deadline + 5 s; if the host says nothing by then the caller
  gets `Transport` and the host is health-checked.

## 6. Backpressure

- Host: at most `GlobalMaxSessions × 4` requests in flight (32 by default). One more gets an
  immediate `Busy` error — the host never builds an unbounded queue.
- Beyond that, waits are bounded by the pool's `RentTimeout` and the write gates' timeout,
  both inside the request's deadline.

## 7. HTTP edge (supervisor)

Binds `127.0.0.1` only. Every endpoint except `GET /v1/health` requires header
`X-AIBA-Token: <token>`; the token is generated at supervisor start (or passed in by the
process that launches it, e.g. the WinUI app).

| method | path | pipe op |
|---|---|---|
| GET | `/v1/health` | — (supervisor itself) |
| GET | `/v1/hosts` | `stats` on each host + supervisor view |
| GET | `/v1/bases` | — (plan + D55 health: `state`, `reason`, `hung` per base) |
| POST | `/v1/dev/bases/{b}/hang?ms&count` | `fault` — mapped only when the supervisor runs with `AIBA_HOST_FAULTS=1` |
| GET | `/v1/events`, `/v1/activity`, `/v1/supervisor` | — (supervisor's own log, request log, state) |
| GET | `/v1/sync` | — Sync (D42/D48, `run --sync-config f.json`): per base `mode, reason, pendingWork, deadLetters, warning, cursor, lastEventAt, active, lastError, unmappedOrgs`; 404 when not running |
| GET | `/v1/sync/bases/{b}/dead-letters` | — the base's dead letters |
| POST | `/v1/sync/bases/{b}/pause` · `/resume` | — user pause / resume (resume continues an unfinished snapshot) |
| POST | `/v1/sync/dead-letters/{id}/retry` · `/approve` · `/dismiss?who=` | — back to the queue · approve a `needs_approval` delete · accept the cloud as it is (recorded) |
| POST | `/v1/sync/bases/{b}/tables/{t}/rebuild?confirm=true` | — D-3 per-table rebuild; 409 without `confirm=true`, when the target cannot purge (Python v2 backend), or on the shared dev target (refused there, D47) |
| GET | `/v1/sync/bases/{b}/tables` | — per configured table: `table, family, state (missing / waiting / copying / synced), missing, rows, copiedSoFar, pending, failed, lastSentAt` (the base's sync screen) |
| GET | `/v1/sync/http?clear=` | — S12: the target's HTTP calls (`method, path` without ids, `status, ms, requestBytes, responseBytes`) and the armed faults; `clear=true` empties the list |
| POST | `/v1/sync/faults?fail503=&failNetwork=&badToken=&reject400=&crashOnComplete=` | — S12 failure tests, only with `faults: true` on a non-stub target (409 otherwise); injected locally, never sent |
| GET | `/v1/bases/{b}/tables[?details=T1,T2]` | `tables` — every catalog / document / chart / register of the configuration (`table, name, synonym, family, isMovement`; names + synonyms only, host-cached); with `details`, those tables with their family and movement flag read from 1C |
| POST | `/v1/bases/{base}/read` | `read` |
| GET | `/v1/bases/{base}/version` | `version` |
| GET | `/v1/bases/{base}/test` | `test` |
| GET | `/v1/bases/{base}/catalogs/{name}?limit&offset&fields&after&skipTotal&<field>=<value>` | `catalog` (old adapter's query parameters; every other parameter is a filter; `fields=-` = base fields) |
| GET | `/v1/bases/{base}/catalogs/{name}/{id}` | `catalog` with `id` |
| GET | `/v1/bases/{base}/slices/{kind}/{name}?parts&from&to` | `slices` |
| GET | `/v1/bases/{base}/changes?cursor&maxBytes` | — (supervisor reads the event log itself, D36): `{ events: [{ts, kind, metadata, ref}], cursor, reset, resetReason, more, records }`; no cursor = start at the tail; 409 when the log is not readable here (remote server, no log) |
| GET | `/v1/bases/{base}/registers/{name}` (accounting) · `/v1/bases/{base}/registers/{info\|information\|accumulation\|accounting}/{name}` — `?limit&offset&cursorDate&syncOrder&to&skipTotal` | `register` |
| GET | `/v1/bases/{base}/documents/{docType}?limit&offset&fields&cursorDate&syncOrder&tabular&from&to&after&skipTotal&<field>=<value>` | `document` (old adapter's parameters; every other parameter is a filter) |
| GET | `/v1/bases/{base}/documents/{docType}/{id}` | `document` with `id` |
| POST | `/v1/bases/{base}/documents/{docType}/batch` body `{ "ids": [guid…] }` | `document` with `ids` |
| POST | `/v1/bases/{base}/documents/{docType}?post&exchange` body = the document | `create` → 201 |
| PUT | `/v1/bases/{base}/documents/{docType}/{ref}?post&autoUnpost` body = the fields (old PUT) | `update` |
| PATCH | `/v1/bases/{base}/documents/{docType}/{ref}` body `{ fields, post?, autoUnpost? }` | `update` |
| POST | `/v1/bases/{base}/documents/{docType}/{ref}/post` | `post` |
| POST | `/v1/bases/{base}/documents/{docType}/{ref}/unpost` | `unpost` |
| POST | `/v1/bases/{base}/documents/{docType}/{ref}/mark-deleted` | `markDeleted` |
| DELETE | `/v1/bases/{base}/documents/{docType}/{ref}?hard` | `delete` (default: deletion mark, as the old route) |

Header `X-AIBA-Deadline-Ms` sets `deadlineMs`. Response body is the pipe response's
`result` on success, `{ "error": … }` on failure.

| error | HTTP status |
|---|---|
| `Validation` | 400 |
| unknown base / document not found | 404 |
| ownership refusal (not created by AIBA) | 403 |
| `kind: unprocessable` (a write value that cannot be used, D38) | 422 |
| `Runtime` (1C business error) | 422 |
| `Connector` (credentials, infobase, version) | 502 |
| `Busy`, or `retryable: true` | 503 + `Retry-After: 1` |
| `Timeout` | 504 |
| `Cancelled` | 499 |
| `Transport`, `hostFatal` | 503 |
| anything else | 500 |

## 8. Not in v1

Streaming large reads (use `limit` + paging), push notifications from hosts, remote
(non-loopback) access, authentication beyond the local token.

The pipe envelope is strictly `v: 1`: a host answers any other `v` with a `Validation` error
whose `data.code` is `unsupported_version` (`IpcRequest.CheckVersion`), never serves it as v1.

## 9. Cloud command contract (lease row → result), `command.v2`

What the onec module hands the Supervisor (a lease row) and what the Supervisor answers. Code:
`src/OneC.Ipc/CommandEnvelope.cs` (typing, validation), `src/OneC.Ipc/CommandEvents.cs`
(ack / progress / result / error), `src/OneC.Supervisor/CommandRunner.cs` (admission, execution).
A Connector that reads it announces the lease capability **`command.v2`**; the module must not
send a `v: 2` row to a Connector that did not.

Four dimensions are separate fields and are never derived from each other:

| Field | Values | Meaning |
|---|---|---|
| `mode` | `queue` \| `live` | delivery/deadline policy. `live` = a person waits: it **must** carry `deadline.expiresAt`. |
| `executor` | `native` \| `relay` \| `cloud` | who runs it. `relay` = the legacy Tauri Connector. This Connector runs only `native`. |
| `method` | `com` \| `odata` \| `http_service` \| `oneuz` | how 1C is reached. This Connector runs only `com`. |
| `kind` | `document.create`, `document.post`, `document.get`, `metadata.refresh`, … | the operation. |

### Lease request (D55)

The Supervisor's one device lease lists the `connections` it can run. A base whose pool is `unavailable`
(hung calls, a Connect past `ConnectWait`, breaker open) is left out of `connections`, so nothing is leased
for it. Every base that is not `healthy` is reported in `health: { "<oneCId>": { "state", "reason" } }`, so
AIBA can say why a base gets no work. When every base is healthy the map is empty (`{}`, since 2026-12-03 — it
was absent before): AIBA then tells "healthy" from a Connector too old to say, and clears an earlier
`unavailable` at once. When every base is unavailable the lease is still sent, with `connections: []` and the
map — the only way AIBA hears `base_unresponsive` instead of reading a silent computer as offline. The module
stores the pinned writer computer's word per connection (`onec.connection.base_health`, `base_health_at`;
another computer's word is ignored), shows it as `baseHealth` on write-health, and refuses a live write while
a fresh report says `unavailable` (WRITE_V2_CONTRACT §6).

### Lease row

```json
{ "v": 2, "operationId": "w-…", "commandId": "c-…", "stepIndex": 0, "stepCount": 2,
  "tenant": "kansler", "oneCId": "17", "partition": "17",
  "executor": "native", "mode": "live", "method": "com",
  "kind": "document.create", "payload": { "docType": "…", "body": { }, "post": true },
  "deadline": { "expiresAt": "2026-11-26T10:03:00+05:00", "timeoutMs": 90000 },
  "attempt": 1, "leaseToken": "…", "writeId": "w-…" }
```

- **v1 row** = no `v`: today's row (`commandId, kind, partition, payload, attempt, leaseToken,
  writeId`). Typed as `executor native, method com, mode queue`, `operationId = writeId ?? commandId`.
  Every existing module build keeps working unchanged.
- **v2 required**: `operationId, tenant, oneCId, executor, mode, method, attempt, payload`. Always:
  `commandId, kind, leaseToken`, and `oneCId` or `partition`. A v2 row names its connection itself:
  the partition, or the connection a wrapper (device lease, per-connection lease) delivered it on,
  never stands in for a missing `oneCId`.
- **Unknown `v`** (not 1..2): refused `unsupported_version`, nothing else read.
- Values are exact: lower-case enum names, integers as JSON numbers, `expiresAt` ISO-8601 **with an
  offset**. Nothing is coerced. Payload ≤ 32 MB (half a pipe frame). `stepIndex < stepCount ≤ 10`.
- `deadline.expiresAt` = "do not START after". A command already inside 1C is never cut by it (that
  would turn a landed write into an unknown one). `deadline.timeoutMs` (1 000..600 000) = the host
  run limit; absent = the Connector default (240 s).
- `operationId` + `commandId` (step) + `attempt` identify an attempt. They are the same on every
  re-delivery of a step (only `attempt` rises) and in both modes.
- `firstAttempt` (optional, 2026-12-02): `true` only when the module can prove this is the step's first delivery
  (a write step, `attempts == 1`, the write never retried). It must be a JSON boolean (else `invalid_field`). Only a
  `document.create` passes it to the host, where it lets a marker miss in the body-date ±1 day window be final;
  absent/false = the host also scans the whole table for the marker (`WRITE_V2_CONTRACT.md` §12.2).

### Admission (before anything reaches 1C)

In order; the first failure is reported `failed` and the step **never started**:

| Code | When |
|---|---|
| `unsupported_version`, `missing_field`, `invalid_field`, `payload_not_object`, `payload_too_large`, `live_needs_deadline` | the row does not type (all reasons in `error.data.issues`) |
| `wrong_executor` | `executor` ≠ `native` |
| `unsupported_method` | `method` ≠ `com` |
| `wrong_connection` | v2: the row's `oneCId` is not exactly the connection this runner serves, or the runner's connection is unknown. v1: the row carries a `oneCId` that differs (a v1 row without one runs as before) |
| `capability_missing` | a `kind` this build does not run |
| `deadline_passed` | now ≥ `deadline.expiresAt` — checked before the ack AND again after the ack lands (a slow ack must not start a live command late; reported `Refused`, `started: false`) |

Every live MUTATION (`document.create`, `document.post`, `catalog.create`, … — `CommandRunner.IsWrite`) also hands the
host `startBy` = `deadline.expiresAt` (UTC, ISO-8601); a read never gets one. `Operations.Dispatch` holds it for that
request only (`WriteWait.StartBy`, AsyncLocal), and every write budget the request takes — `DocumentWriter`,
`CatalogWriter`, `WriteService.RunGated` — is `min(now + GateTimeout, startBy)` (`WriteWait.Budget` / `Cap`), so a
command queued behind another never starts past it.

### Answer

The result route body is **unchanged** (`POST …/commands/{commandId}/result`
`{state, leaseToken, result, error}`, the module's `deny_unknown_fields` body):

- `state`: `succeeded` | `failed` | `retry` (`retry` only for write v2 steps, as before).
- `error`: the host's `IpcError` (`layer, message, retryable, hostFatal, kind, data`) plus
  `code` (a stable refusal code above) and `started`:
  `false` = certainly never reached 1C (every refusal, `Busy`);
  `true` = may be inside 1C (timeout, broken pipe, host died) → the module must reconcile, never
  blindly replay; absent = a final answer from 1C. The module re-queues a `retry` ONLY on an explicit
  boolean `false`; a missing / null / non-boolean `started` is treated as "may have started" (uncertain).
- v1 rows: a `Busy` outcome (the host certainly never began it) is reported `retry` with
  `error.started: false`; the module may queue it again. Every other retryable outcome (timeout,
  transport, cancelled, host died, a retryable 1C error) may have landed: it is **not** reported,
  the lease runs out and the module holds the command `uncertain` until it is reconciled. It is
  never re-run blindly and never labelled safe.

### Events

Every accepted attempt produces, in order, on the Supervisor's `ICommandEvents` (one log line each
for ack and result, `LogCommandEvents`; for v2 rows ack and progress also go to the module, below):

`ack` (accepted; `effectiveTimeoutMs`, `expiresAt`, machine, app version) → `progress`
(`seq` rising by one; phases `dispatched`, `uploading` with `done/total`; unknown phases are
ignored) → `result` (`state`, `startedAt`, `finishedAt`, `elapsedMs`, `result` | `error`).
A refused row gets only a `result`. Every event carries the identity
(`operationId, stepId, stepIndex, stepCount, tenant, connectionId, partition, base, mode, executor,
method, kind, attempt, v, type, at`) and **never** the payload or the lease token.

### Ack and progress on the wire (v2 rows only)

The onec module (`src/sync/command_v2.rs`) sends `v: 2` rows only to a lease that announced
`command.v2` (per-connection and device lease) and stamps the lease `proto = 2`; every other caller
gets the v1 row byte for byte. A v2 row carries `tenant` = the module tenant, `oneCId` = the
connection, `mode` = the write's mode (`queue` for reads and plain commands), `stepIndex/stepCount`
from the write's steps, and — live only — `deadline.expiresAt` = the write's expiry (else the lease
end). No `timeoutMs` yet: the Connector default applies.

`POST /api/sync/v1/connections/{oneCId}/commands/{commandId}/events` — the event JSON above plus
`leaseToken` (`base` is never sent). Authenticated and partition-scoped like the result route;
`deny_unknown_fields`. The module checks, in order: current lease token (`lease_not_held`), state
`dispatched` (`command_not_running`), a v2 lease (`not_v2_lease`), `tenant` (`wrong_tenant`),
`connectionId` (`wrong_connection`), then step, operation, partition, attempt, kind, step index/count,
mode, executor, method (`identity_mismatch`) — all 409, nothing stored.

- **ack**: stored once per attempt (`acked_attempt`, `acked_at`, `started_at`; event `acked` on the
  write). A repeat is `200 {replayed: true}` — a lost answer is safe to ask again. Refused after the
  lease ran out (`lease_expired`) and, for a live write past its expiry, `deadline_passed`: the step
  goes back to the queue and the write expires at once (`cancel_tx … expired`).
- **progress**: only after the attempt's ack (`not_acknowledged`); stored on the command
  (`progress`, `progress_seq`, `progress_at`) and as a write event; a `seq` at or below the stored
  one is `200 {stale: true}`. It never changes a state and is never a result.
- **The ack is the start gate.** The Connector posts it before the host call and starts only on a
  2xx: at most `AckBackoff.Count + 1` tries (default 3: 0.5 s, 1.5 s apart, a 429's `Retry-After`
  honoured), each ≤ `EventTimeout` (10 s), never past `expiresAt`. A 4xx is final; no answer after
  every try = not started. In both cases nothing is reported: the module owns the state.
- **Expiry** (module, on every lease and the expiry tick): a v2 lease that ran out with **no ack for
  its attempt** was provably never started → `queued` again (event `requeued`, reason
  `lease_expired_not_acknowledged`) and delivered again with a higher attempt and a new token; a plain
  command stops `dead` after 5 attempts, a write step is bounded by its write's expiry. An **acked**
  lease that ran out may be inside 1C → `uncertain`, as before; the original worker's late result
  still settles it. v1 leases keep the v1 rules.
- **Progress sending** is fire-and-forget: one sender per runner, a queue of 64 (oldest dropped),
  one try per note, each ≤ `EventTimeout`. A lost note only raises `ProgressLost`; it never delays
  the command or its result.

Known limits: an ack the module stored whose every answer was lost leaves the attempt not started
but acked → `uncertain` on expiry (safe, not automatic). A v2 lease taken by a Connector that crashes
after its ack is `uncertain`, as before. A late result for a requeued (unacked) attempt is refused
(`lease_not_held`) — it cannot exist, because nothing started.
