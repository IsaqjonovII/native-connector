# Write v2 — 1C writes for the new desktop connector (decided 2026-10-14)

Owner rules: the desktop never decides 1C document structure (a fix must never need a client PC update);
current APIs stay unchanged, new work is v2; the onec module keeps the reference data it needs (stored, or
fetched live through the connector when missing, then stored again). Draft reviewed by two critic agents
(architecture/failure modes; scope/migration/parity) before any code.

## Decisions

1. **Builders live in the onec module.** The desktop is a dumb executor: primitives + generic reads only.
2. **One more desktop release, then frozen.** Honest cost: today's Host still makes structure decisions. The
   release removes them and adds generic primitives:
   - marker rule: the `AIBA_…` idempotency token is a dedicated field (`_idempotencyMarker`, required for
     create) — the Комментарий wording belongs to the module (Sotuv's accountants rejected a comment that
     starts with `AIBA_`, sotuv.rs:10515);
   - `_autofill:false` honoured: no ВидОперации / bank account / doc-type guessing (DocumentWriter.cs:419-457);
   - `_fillFromBasis`: generic `Заполнить(Основание)` before write (needed by every счёт-фактура);
   - metadata snapshot: the desktop uploads the same `META1C_WRITE_{MANIFEST,SCHEMA,ENUM,CHART,CATALOG_CORE}`
     rows the old connector uploads (entity.rs:285-289), keyed by configurationVersion, on link, on config
     change and every 6 h, and on request (`metadata.refresh` command);
   - server-driven sync tables: the desktop adds the module's required tables (chart, Организации,
     БанковскиеСчета, Подразделения, ДоговорыКонтрагентов, Склады) to its plan;
   - unknown command kinds reported as `capability_missing`; lease body carries the kinds it runs.
   - NOT added: free-text query reads (bypass the org guard, load customer 1C).
3. **Reference data:** no new table. The existing `entity_data` mirror + `META1C_WRITE_*` rows. Fetched ahead
   (link, config change, periodic), never lazily on a click. If missing when a write arrives: the module
   enqueues `metadata.refresh`, waits a short bounded time, else answers `reference_not_ready` (retryable).
4. **Module API v2 (service-only, called by aiba-next):**
   - `POST /api/internal/v2/writes {connectionId, companyId, kind, sourceApp, sourceRef, idempotencyKey, post,
     createdBy, expiresAt, steps}`; `GET …/writes/:id`; `POST …/writes/:id/cancel` — under `/api/internal/`, not
     `/api/v2/`: aiba-next's generic onec_proxy maps `/api/v2/1c/*` to module `/api/v2/*` as the service for any
     signed-in user (see WRITE_V2_IMPL_PLAN.md).
   - kinds: `document` (prebuilt body + optional follow-up steps: Sotuv, bank payment, avans, счёт-фактура,
     post-existing) and `edo.invoice` (accepts exactly the `document` value avtoprovodka builds today; Rust port
     of the TS builder, onec-sync-provider.tsx 10040-11078). Each kind's `data` is versioned (`edo.invoice@1`).
   - v2 inserts v1 commands internally; the v1 command API and its kind allowlist are unchanged.
   - Results in the old WriteOutcome shape (success, message, warnings, error_code, posted, created ref/number).
5. **Idempotency end to end:** marker `AIBA_<KIND>_<sourceId>` (Didox id, payment id), one live write per
   (connection, kind, sourceId); built bodies frozen at first build, retries replay them; a rebuild is a new
   write only after the old one finished. No `СоздатьНовый` inside document bodies (catalog items are created
   by their own `catalog.create` step with its own marker, then referenced).
6. **Steps:** the module creates the next step inside the result report, same transaction, key
   `v2:<writeId>:<step>`, ON CONFLICT DO NOTHING; a ticker only repairs gaps after a crash. Dependent steps are
   never enqueued early. Failure branches allowed (bank fallbacks: drop СчетКонтрагента / create СчетОрганизации
   via catalog step). States: queued, running, done, done_with_warnings, saved_not_posted, partial, failed,
   uncertain, expired, cancelled. `fallbackToDraft` per kind keeps the accountant's draft when posting fails.
7. **Routing:** explicit per-connection `writePath`: `relay` (live, the Tauri Connector's socket) | `native` (this
   design's command queue; each send live or queued) — both supported, named so on 2026-10-23 (were `old` | `v2`,
   see `WRITE_V2_CONTRACT.md` §0). Switched only after a preflight (connector leased recently, metadata rows
   present, required tables synced). Switching back = to `relay` + cancel queued.
   aiba-next gets a NEW function; `write_document_to_1c` and the relay stay as they are. 1UZ bases excluded.
   Queued writes expire (`expiresAt`); fail fast with `connector_offline` when the connection status is stale.
8. **Authority:** lease/report for v2 commands only by a connector session (JWT `client = "connector"`) with
   write rights on the company — not any viewer. Reported results are validated (GUID ref, expected docType).
9. **Partition** derived from the document's Организация (multi-org bases).

10. **Tracking and monitoring** (today `onec.command` keeps only the last state: every attempt overwrites
    `error`/`result`, no history, no list, no stats — store.rs:260-282):
    - ledger `onec.write_v2`: one row per business write — kind, sourceId, connection, organisation, createdBy,
      state, created/started/finished, duration, attempts, 1C ref/number, error_code, message;
    - append-only `onec.write_v2_event`: every attempt and state change — which device leased it, attempt n,
      1C's own error text, duration; history survives retries. Retention 90 days, ledger kept longer;
    - retry: automatic only for transport/timeout/busy (same frozen body, same marker, backoff, max attempts);
      then `failed`/`uncertain` waits for a person: **Retry** (replays the same body — the marker makes a
      duplicate impossible), **Cancel**, **Rebuild** (a new write after the accountant fixed the data);
    - API: `GET /api/v2/writes?from&to&connectionId&kind&state&page` (list) and
      `GET /api/v2/writes/stats?from&to&connectionId&kind&groupBy=day` (counts per state, success rate,
      p50/p95 duration, top error codes, per base); `GET /api/v2/writes/:id/events` (timeline);
    - base health: connector last lease, queue depth, oldest queued age, metadata version/age;
    - alerts (aiba-next notifications / Telegram): a write stuck queued while the connector is offline, failure
      spike, any `uncertain`;
    - UI in aiba-next: "1C writes" page — date or range picker, totals for the day, zebra table with filters,
      write detail with its event timeline, Retry/Cancel by permission; base health cards.

## Phases
1. Desktop release (item 2) + module `/api/v2/writes` with kind `document` + `writePath` flag + aiba-next new
   path, with the ledger + events + retry/cancel + list/stats API from day one (cheap now, a migration later).
   Pilot: kansler bank payments on a test base (single document, refs by id), test-owned data only.
   1b. Monitoring page in aiba-next (needs visual approval) + alerts.
2. Sotuv (order + sale + счёт-фактура via `_fillFromBasis`) and avans report (+ СФ); post-existing.
3. `edo.invoice`: extract the TS builder standalone in the old repo, run old vs Rust on real Didox inputs with
   metadata fixtures, gate on zero diffs.
4. Later: HR (needs an exchange-mode policy decision), `create_ref`, `check_exists`, `adapter/read`.
