# Write v2 — implementation plan (rev 2, after 2 critic reviews, 2026-10-14)

> **Renamed 2026-10-23** (owner: "that ain't old path … support both … rename the paths"). This plan is the build
> record and keeps its original words; read them as: base write path `old` = **`relay`** (live, the Tauri Connector's
> socket — supported, not legacy), `v2` = **`native`** (the command queue served by the native connector; each send
> `live` or `queue`). "Flip" = the write-path switch, now also in the web «1C yozuvlari» page and the Connector app.
> Codes: `write_path_old` → `write_path_relay`, `queue_needs_v2` → `queue_needs_native`, `WRITE_PATH_V2` →
> `WRITE_PATH_NATIVE`. The current contract is `WRITE_V2_CONTRACT.md` §0.

## Status — built 2026-10-14 (uncommitted, nothing pushed)

| Track | Where (branch / worktree) | Built | Verified |
|---|---|---|---|
| Contract (P0b) | `1c-arch/WRITE_V2_CONTRACT.md` | frozen + QA corrections (§1 token shape, §4 `started`, §6 codes, §9 metadata keys, §10 relay refusal, §11 send rules) | — |
| Module P0c + phase 1 | next-modules `feat/write-v2` (`_wt-onec-write-v2`) | ledger `onec.write_v2` + events, relay logging (hub), list/stats/events/health/write-path, `writes.rs` submit/report/retry/cancel/expiry, capability+writer-gated lease, V1/V2 validator, reads + `metadata.refresh` channel, relay refuses writes to v2 bases, `GIT_SHA` in `/health` + Dockerfile/CI build-arg, ticker T8 | CI's `docker build` passes and the image answers `gitSha`; `cargo test` 291/291 incl. 10 DB tests on a local Postgres; migration run at boot on a populated old-schema copy (320k rows); HTTP e2e 20/20 against the running module |
| Desktop D1–D7 | 1c-arch `master` working tree | marker tokens, `_autofill` / `_fillFromBasis` / `_strict`, unknown directive = error, capabilities + device in lease, every v2 outcome reported (`retry` + `started`), generic reads, `metadata.refresh` (new host op `writeMetadata`, reconcile only what was read), `findMarker` op, allowed-hosts list, min-version notice (log only) | 498/498 unit (non-gate); desktop `RustSyncTarget` against the live local module: lease/report/backoff pass. NOT run: gate.ps1 / live 1C (no live writes without the owner) |
| aiba-next A1–A6 + phase 2 | next/backend `feat/write-v2` (`_wt-be-write-v2`) | `onec_write_v2.rs` client, bank pilot branch, Sotuv/VED steps (+ auto СФ step), avans + СФ chain, `post_existing_document` v2, reconciler (all targets), people routes `/api/v2/onec-writes/*` | `cargo check -p aiba-api`; workspace `cargo test` (CI's crate set, debug profile): 64 suites, 0 failed |
| Monitoring page (1b) | next/frontend `feat/onec-writes-page` (`_wt-fe-write-v2`) | Avtoprovodka → «1C yozuvlari»: date range, totals, zebra table, drawer timeline, Retry/Cancel, i18n ×4, guide ×4 | `tsc -b`, `vite build`; i18n + guide tests. NOT seen running — needs the owner's visual approval |
| Live + queue modes (2026-10-15) | module, aiba-next, frontend worktrees above; plan `WRITE_V2_LIVE_PLAN.md` rev 2 (2 critics) | module: `write_v2.mode`, `write-health` `leaseAgeSecs` + `busy`, 10 s lease stamp, list `?mode=`; aiba-next: `Mode`, online check, live refuse/cancel-if-not-taken, queue answers at once when offline, bank `write_mode`; frontend: `queued` status, «Navbatga qo'yish» in the dialog + drawer, bulk = queue, mode in «1C yozuvlari», i18n ×4, guide ×4. Desktop: no change | module `cargo test` 293/293 (new DB test); aiba-next workspace 64 suites / 3109 pass + env-gated e2e of the real send loop against the local module (live done in 1.1 s, never-taken live cancelled at 30.3 s, offline live refused in 16 ms with nothing stored, offline queue answered in 89 ms and done when the desktop came back); frontend `tsc -b`, `vite build`, 417 tests. NOT seen running — visual approval pending |
| Phase 3 EDO | — | not started: the TS builder leans on the old adapter's find-or-create of counterparties, contracts, departments and items; a port needs ref resolution from the mirror + catalog-create steps + parity fixtures | — |
| Phase 4 HR | — | stays on the old path (owner decision 4: never exchange mode) | — |

Two QA agents reviewed each track (six reviews total); every blocker and major finding they raised is
fixed (module 7, desktop 5, aiba-next 4, frontend 3, cross-repo integration 2). The minor findings are
fixed or recorded in the contract.

Design: `WRITE_V2_DESIGN.md`. Rev 1 was reviewed by two critic agents (backend correctness; sequencing and
alternatives). Their three blockers were real — rev 1 assumed code behaves in ways it does not — and are fixed
here (marked **[fix]**).

Repos: **onec module** `next-modules/onec` (`development`), **aiba-next** `next/backend` (`development`),
**desktop** `1c-arch` (native-connector `development`), later **next/frontend**.
Rules: Edit-tool changes only; each repo's CI commands locally before a push; push only on the owner's word per
push; pipeline green + live check after every push; live writes only on a local test copy base (bilimsrv) with
test-owned data, owner asked before the first live write.

## What the critics changed (short)
1. **Old desktops would run v2 writes** — v2 steps are plain `document.create` rows and today's lease hands out
   every kind (commands.rs:285-293; CommandRunner.cs:59). **[fix]** v2 rows carry `write_id` + `requires`
   (capabilities); the lease hands them only to a desktop that sends those capabilities. The new desktop also
   REFUSES unknown `_` directives, so no future directive is ever silently dropped (today: warning only,
   WriteBody.cs:105-111).
2. **The v1 validator rejects every v2 body** (`_` directives except the marker, Комментарий must start with
   `AIBA_`: commands.rs:113,120-125). **[fix]** one validator, two profiles: V1 exactly as today (its tests pin
   it), V2 relaxed.
3. **"Queued" breaks the bank dialog** — the panel polls only while the POST is open, `queued` is not a status
   the frontend knows (write-progress-panel.tsx:133-137, bank-send-api.ts:51-60). **[fix]** aiba-next submits
   and WAITS on the module inside the existing `WaitBudget` (onec_write.rs:399-428), returns the same envelope;
   only past the budget it answers the existing pending/uncertain state with `do_not_resend`.
4. Other fixes: `report` has no transaction today (commands.rs:355-398) → one transaction + per-write advisory
   lock; retry by lease expiry can duplicate a still-running COM write → the desktop reports every v2 outcome
   and the module classifies; uniqueness on a `marker` column (kind is always `document`); the `client` claim is
   not a security boundary (login body sets it) → a per-connection **writer** chosen by a tenant admin; metadata
   rows need stable keys + reconcile-delete; a module push does not reach dev-next until a fleet release by sha.
5. **Monitoring lands first:** old relay writes already pass through the tenant module's hub
   (connector.rs:840,1750) → log them into the same ledger (`path='relay'`) in week one, no desktop change.
6. **Desktop release made bigger so it is the last one for writes:** generic reads on the command channel,
   `retry` reporting, `_strict`, device identity, allowed-hosts list, (owner decision) update check.
7. Cut from phase 1: separate step table, on_failure rule ids, `created_via`, p95, the repair ticker, metadata
   on the critical path.

---

## Phase 0 — prove the pipe, freeze the contract, ship monitoring (≈ 1 week, parallel)

**P0a. v1 pipe live on dev-next with today's desktop [critical path].** The sync route is deployed (4c9d9a59);
owner signs in once; a test base syncs into a test connection on tenant `dev`; verify rows. Also: fleet-release
mechanics for the shared onec (control fleet.rs:807-881, release by sha), add `GIT_SHA` to the module image and
`/health` (api.rs:398-411) so every deploy is provable. 2–3 days.

**P0b. Contract doc `WRITE_V2_CONTRACT.md`** — frozen before parallel work: v2 body rules, marker format,
capabilities, report states, error classes, metadata row keys, module internal API, BFF envelope mapping.
Owner decisions (list at the end). 2 days.

**P0c. Write ledger + relay logging + list/stats (module only).**
- DDL (additive, `store.rs` STMTS style): `onec.write_v2` (id, connection_id, company_id, partition_id, path
  `relay|v2`, kind, marker, source_app, source_ref, source_label (doc no, amount, counterparty in plain words),
  state, post, created_by, writer, steps jsonb, step, attempts, queued_at, started_at, finished_at, result_ref,
  result_number, result_posted, error_class `user|ops|unknown`, error_code, message, warnings) and
  `onec.write_v2_event` (append-only). Indexes `(connection_id, queued_at)`, `(state)`.
- Hub hook (connector.rs `handle_cloud_command` + reply forwarding ~1308): every `write_to_1c` / result →
  ledger row + events, `path='relay'`. Read-only observation, the relay itself unchanged.
- `GET /api/internal/v2/writes` (filters, paging), `GET …/stats?from&to&groupBy=day` (counts per state,
  success rate, queue-wait vs run time, top error codes, per base), `GET …/writes/:id/events`.
- Migration dry-run on a restored dev tenant dump first: the shared module drops a tenant whose migration fails
  (tenants.rs:167-173). 3 days.

## Phase 1 — v2 writes, pilot bank payment + Sotuv chain acceptance (≈ 2–3 weeks, 3 tracks in parallel)

### Module track (≈ 9 days)
1. DDL: `onec.command.write_id text`, `requires jsonb`, `not_before timestamptz`; `onec.connection.write_path`
   (`old|v2`, default `old`), `writer` (username [+ device id]), `last_lease_at` (updated ≤ once a minute),
   `connector_caps jsonb` (written only on change). Partial unique on `write_v2 (connection_id, marker)` WHERE
   state IN (queued, running, uncertain, cancel_requested).
2. New file `src/sync/writes.rs` (shares `access`/`decode_body` with commands.rs). Routes under
   `/api/internal/v2/…`, explicit `Principal::Service` check (NOT `secret_or_jwt`, which takes any JWT —
   api.rs:313-328). Unreachable through aiba-next `onec_proxy` (root forced to `/api/v2`, dot/encoded segments
   refused: onec_proxy.rs:166-196).
   - `POST /writes` `{connectionId, companyId, kind:"document", sourceApp, sourceRef, sourceLabel, idempotencyKey,
     post, createdBy, expiresAt?, steps:[{docType, body}]}` → `{writeId, state, deduplicated}`. Re-checks
     `write_path == v2` (409 `write_path_old` → BFF uses the old path). Reused key with another payload → 409
     (like commands.rs:194-196); live marker hit → the existing write, `deduplicated:true`.
   - `GET /writes/:id` (old WriteOutcome shape inside), `POST /writes/:id/retry`, `POST /writes/:id/cancel`.
   - `GET /connections/:id/write-health`, `PUT /connections/:id/write-path {path, writer, by}`.
3. `validate_with(kind, payload, Profile::V1|V2)`: V2 allows `_autofill`, `_fillFromBasis`, `_strict`, drops the
   Комментарий-prefix rule, requires `_idempotencyMarker` = short module-owned token
   `^AIBA_[A-Z]{1,6}_[A-Z0-9]{6,12}$` (e.g. `AIBA_BANK_7KQ2M9AB`, ≤ 24 chars — Sotuv comments are tight,
   sotuv.rs:10511-10566), built by a sanitizer like `write.rs::marker_token` (1388-1414). Rebuild = new revision
   suffix + a `document.markDeleted` step for the old draft.
4. Steps: `steps jsonb` on the ledger; placeholders `{"$step":0,"field":"ref"}` filled when the next step is
   enqueued (sale → счёт-фактура needs the first ref). Partition = `companyId`'s binding from `load_conn`
   (sync.rs:348-387), else the connection's own.
5. `report` moved into a transaction; report, lease-dead-marking, cancel, retry and the ticker take
   `pg_advisory_xact_lock(hash('w:'||write_id))` (pattern of sync.rs:693-699); ledger state comes from one pure
   `derive(write, commands)` called in all of them.
6. Lease: rows with `write_id` only to a lease body with `capabilities ⊇ requires` AND principal == the
   connection's `writer`; `not_before` respected; an expired v2 lease is handed out again only after
   `lease_until + 10 min`. Old desktops: unchanged behaviour (they never see v2 rows).
7. Error classification from the desktop's reported `error.layer`: create step timed out / host died mid-write →
   `uncertain`, no auto retry; transport/busy before the write started → re-queued with `not_before` backoff;
   1C refusal → `failed` (`error_class=user` when 1C's message names data). Manual retry replays the same frozen
   body (marker makes a duplicate impossible). Cancel only `queued` rows (rows-affected checked) in the same
   transaction as the v1 command row.
8. Ticker (`tickers.rs`): expire queued past `expiresAt`, retention (events 90 days).
9. `write-path` flip preflight: writer set; connector leased < 5 min with the needed caps; old connector NOT
   online for the base (presence, sync.rs:1567-1580 — two COM processes on a file base are a known 200–800×
   slowdown); flip back to `old` requires the old connector present in the hub, and cancels queued v2 writes.
10. Metadata (off the bank-pilot critical path): `metadata.refresh` v2 command; rows with stable keys
    (`schema:<doc>`, `enum:<E>.<value>`, `chart:<code>`, …), configurationVersion only in the Manifest row; after
    a full snapshot `/delete` the absent keys (sync.rs:922-982) — readers merge every row (operation_kinds.rs:
    214-266). Missing metadata at submit → `reference_not_ready` immediately (refresh queued), never a wait inside
    the POST. Field-level contract test against what operation_kinds.rs / write.rs actually read.
11. DB test harness (none exists): `ONEC_TEST_DATABASE_URL`, fresh DB per run, `store::migrate`, `report_tx` /
    `lease_tx` / `cancel_tx` as plain functions. Tests: validator profiles, lease filter (old desktop never gets
    v2), derive() transitions, replayed report, cancel vs lease race, expiry, dedupe by marker.

### Desktop track (≈ 9–11 days, critical path) — the last release for writes
- **D1 marker:** create needs `_idempotencyMarker`; Комментарий must CONTAIN it as a whole token (boundary
  check); ownership for update/post/unpost/markDeleted = same token rule (WriteBody.cs:102-128,
  WriteService.cs:227-269, DocumentWriter.cs:216). Old `AIBA_…`-prefixed bodies still pass.
- **D2** `_autofill:false` honoured (DocumentWriter.cs:419-457). (Bank doc-type swap not touched: the module
  sends the base's real type name.)
- **D3** `_fillFromBasis` (`Заполнить(Основание)` before the payload's fields).
- **D4** `_strict`: unknown attribute = error (today a warning, DocumentWriter.cs:107-110); unknown `_`
  directive = error always.
- **D5 CommandRunner:** lease sends `capabilities` + device identity (machine, app version); report EVERY v2
  outcome incl. retryable ones with `error.layer` (today dropped, CommandRunner.cs:82-99); `retry` report state.
- **D6 generic reads on the command channel** (phases 2–4 need them; each maps to an existing Host op,
  Operations.cs:124-158): `document.get`, `document.findByMarker` (FindOwned), `catalog.get`, `catalog.list`,
  `chart`, `tables`, `test`; plus `metadata.refresh` (snapshot with stable keys → `/rows`).
- **D7 allowed hosts as a list** (NextBackend.cs:18-19 hard-codes dev-next) so production needs no release.
- **D8** (owner decision) minimum-version check + update notice / self-update.
- **D9** acceptance on bilimsrv: bank payment AND a Sotuv order → sale → счёт-фактура chain (D1+D3+placeholders);
  marker token, autofill off, strict, an OLD desktop build must not lease v2 rows; `tools/gate.ps1` twice clean;
  `tools/publish.ps1`; owner sees it running before commit.

### aiba-next track (≈ 4–5 days)
- **A1** `crates/platform/src/modules/onec_write_v2.rs`: thin client over the scoped tenant module (`st.onec`
  as `post_existing_document` uses, X-Service-Secret, X-Tenant): submit, status, events, retry, cancel, list,
  stats, health, set_write_path. `write_path` read per send, no cache.
- **A2** `kansler_bank_write.rs::send_bank_to_1c`: after the existing guards + `dispatch_pending` with
  `request_id = v2:<idempotencyKey>` (prixod.rs:424-446): if `write_path == v2` and not 1UZ → submit, poll
  `GET /writes/:id` ~1/s inside the existing `WaitBudget`, map module stage → `dispatch_stage` (panel keeps
  moving), build `StepOutcome` from module fields; else the old relay path, byte-for-byte. Old path answers
  busy while a v2 write for the same tx is pending/uncertain.
- **A3** extract the post-write tail into `finish_bank_write(StepOutcome)` (stamp_write_landed ~5881,
  dispatch_uncertain ~5858, persist_pending cleanup, 1C number) used by BOTH paths.
- **A4** reconciler for writes that outlive the wait: `run_background_jobs()` (main.rs:51) via `scoped_for`
  (tenant.rs:1132); guarded updates `WHERE request_id=$k AND status='pending'` (prixod.rs:497-535 today
  unguarded).
- **A5** pilot body fixes: own bank account create allowed explicitly (Host limits it to the owner,
  RefResolver.cs:217); `bank_account_missing` from Host diagnostic codes, not old adapter text
  (kansler_bank_write.rs:512-520); counterparty bank account filled from synced БанковскиеСчета (the Host no
  longer guesses).
- **A6** permission-gated people routes: `/api/v2/onec-writes` list/stats/events/health (read), retry/cancel
  (owner decision), write-path flip (tenant admin) → sets `writer`.

### Phase 1 end to end
1. Local: module (local PG) + aiba-next + desktop on bilimsrv: flip, bank payment, forced timeout → `uncertain`,
   retry → no duplicate, cancel, stats for the day, old desktop ignores v2 rows; Sotuv chain.
2. Pushes on the owner's word: module → pipeline → fleet release by sha → probe `GIT_SHA` + a new route;
   aiba-next → `deploy:dev-next`; desktop release installed.
3. Live on dev-next with the test company + test base copy; report observed rows and 1C read-back.

## Phase 1b — monitoring page (≈ 5 days, can start day 5 of phase 1 on the P0c ledger)
next/frontend "1C writes": DateRangePicker, day totals, zebra table (time, base, source in plain words, path
relay/v2, state, attempts, queue wait, run time, 1C number, error class + message), drawer with the event timeline,
Retry/Cancel by permission, base health cards (last seen, device, app version, queue depth, oldest queued,
metadata age). Alerts on absolute counts (pilot volumes make rates noise): any `uncertain` / `dead` /
`capability_missing`, connector unseen while its queue is non-empty. Owner approves visually.

## Phase 2 — Sotuv, avans, post-existing (≈ 8–10 days, no desktop change)
Sotuv order + sale + счёт-фактура (`_fillFromBasis`), avans + СФ, `post.existing` → `document.post` for the
three `post_existing_document` callers; same A2/A3 pattern per caller; bank fallbacks as failure steps.

## Phase 3 — EDO invoice (≈ 15–25 days; fixture collection starts in phase 0)
Port the TS generic builder to Rust `edo.invoice`. Parity gate = **documents written in 1C, read back**, not
payloads: the old adapter fills units and creates items inline (onec-sync-provider.tsx ~10703-10740), which the
new Host does not — the module must produce complete bodies (items via `catalog.create` steps).

## Phase 4 — later
HR (exchange mode, `_monthlyUpsert`, update with tabular sections: decide before the desktop cut), `create_ref`,
`check_exists`, `adapter/read` on v2 using D6 reads.

## Critical path
P0a (3) → P0b contract (2) → desktop track (11) → phase-1 e2e (3) → live (2) ≈ **21 working days** to a live
pilot; module, aiba-next and P0c monitoring run beside it.

## Owner decisions
1. Retry/Cancel permission (proposal: `avtoprovodka.edit`); write-path flip: tenant admin.
2. Offline policy: queue with expiry (proposal 30 min, UI "waiting for the computer") vs refuse at submit.
3. Desktop release contents: include update check / self-update (D8)? Move to .NET 10 now (net9 support ends
   2026-11-10, V1_RELEASE_CHECKLIST.md:48) or a separate release in November?
4. HR rules before the desktop cut: allow exchange mode for HR document types or not.
5. Pilot base and test company on tenant `dev`.
