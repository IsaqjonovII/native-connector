# Local write-v2 E2E stack — how to re-run the live proofs

Use this to reproduce a write bug or to re-prove a write feature against a real 1C base. The full path runs here:
backend → onec module → device lease → native Connector → 1C. Nothing in this stack touches prod.
Results so far: `aiba-next/AIBA_1C_EXECUTION_STATUS.md` (sections "M1 E2E", "Milestone 7"). Rules being proven:
`WRITE_V2_CONTRACT.md`, `IPC_CONTRACT.md` §9.

Everything lives in `C:\aiba\_e2e` (scripts, logs, local test keys). That folder holds local secrets and is not a repo, so never commit or upload it.

## Pieces

| Piece | Where | Start |
|---|---|---|
| Postgres | docker `aiba-m1-e2e-pg`, :25435. DBs: `m1e2e` (tenant + `onec.*`), `aiba`, `aiba_control`, `onec_wv2_test` (module DB tests) | `docker start aiba-m1-e2e-pg`. After a crash, recovery fsync can take ~4 min ("database system is starting up"); wait for it |
| onec module | worktree `aiba-next/modules/_wt-write-v2-onec`, :18112 | `& C:\aiba\_e2e\start-module.ps1` |
| backend | worktree `aiba-next/_wt-write-v2-be`, :18101 | `$env:E2E_BANK_URL='http://127.0.0.1:18190'; & C:\aiba\_e2e\start-backend.ps1` |
| bank / Didox stub | `bank-stub.js`, :18190; serves `bank-rows.json` and `didox-docs.json`, re-read on every request | `node bank-stub.js` |
| native Connector | `OneC.Supervisor.exe run --bases bases-e2e.local.json --port 55993 --sync-config sync-e2e.json`, from `_e2e` | build first (`dotnet build` in this repo). Stop it before `dotnet test`: its running exe locks `OneC.Host.exe` (MSB3027) |

After a module or backend restart, native backs off for about 60 s before it leases again.

**Connections:**

| Connection | Company | Base |
|---|---|---|
| 3 | 2 | eco-business copy |
| 4 | 3 | KAN |
| 5 | 4 | Kanstik |
| 6 | 5 | signum |

**Where the bases live:**
- KAN, Kanstik and signum are on `WIN-11-2070`. They are prod clones, and the owner allows test writes. They need the local `MSSQLSERVER` service running.
- File bases are written only as copies: `D:\aiba_testbases\{bus,eco,uic13}` and `C:\aiba\_testbases\m1-e2e`. Never write to `D:\1C\*`.

## Auth

`web.tok` is the user JWT the backend calls use. It must carry `is_admin:true`, or sends answer 403 `avtoprovodka.edit`.

`mint.js` does not add `is_admin`, so mint with an inline node script:
- algorithm EdDSA, key `jwt_priv.b64`;
- `sub`, `username` and `preferred_username` = `e2e_writer`;
- `tenant` `m1e2e`, `role` `tenant_admin`, `is_admin` true;
- `aud` `aiba`, `iss` `aiba-next`, 12 h.

An expired token answers 401.

## Common moves

```powershell
. C:\aiba\_e2e\raw.ps1          # Invoke-Mod, New-Write, Get-Write, Get-Events, Lease, Send-Event, Send-Result, Sql
# Read 1C through the module (native QUERY; refs:'guid' returns references as GUIDs):
Invoke-Mod POST '/api/internal/admin/connectors/infobase/4/adapter/read' @{method='QUERY'; query=$q; refs='guid'}
# Submit a raw write (any body, any directive) straight to the module:
Invoke-Mod POST '/api/internal/v2/writes' @{ connectionId=4; companyId=3; kind='document'; sourceApp='e2e'; sourceRef='e2e:x:1';
  sourceLabel='x'; idempotencyKey='e2e-x-1'; post=$true; createdBy='e2e_writer'; mode='queue'; steps=@(@{op='create'; docType='…'; body=@{…}}) }
```

Backend sends, as the product makes them (Bearer = `web.tok`):
- Kirim sale: `POST /api/v2/kirim/sotuv/companies/3/documents/<didox id>/send-to-1c`, body `{infobase_id:'4', post:true}`.
- Bank: `POST /api/v2/kansler_bank/companies/<co>/bank/<id>/send-to-1c`, body `{infobase_id, post:true, row:<the row from bank-rows.json>}`.
- EDO receipt (Kirim): `node kirim\addreceipts.js <tag>` adds confirmed incoming invoices `kan-rcpt-{goods,services,mixed}-<tag>`
  (KANSLER ← Дели торг, a new supplier invoice number per tag); send with
  `POST /api/v2/avtoprovodka/companies/3/documents/<id>/send-to-1c` (or the Kirim section's `/api/v2/kirim/companies/3/…`),
  body `{infobase_id:'4', post:true}`. The stub keeps what the backend stamps back (`provodka_status`, `_verdict`) on the
  document in `didox-docs.json`.
- Module + native only (no backend): `kirim\kan-purchase.ps1 -Case build|validate|write|write-live -Kind goods|services|mixed|incl|newcontract`.

To add a new test document, add a row to `didox-docs.json` / `bank-rows.json` with a fresh id and number. The stub re-reads the file, so no restart is needed.

Ledger SQL (`Sql "<sql>"` from `raw.ps1`, or psql `-h 127.0.0.1 -p 25435 -U aiba -d m1e2e`):
- tables `onec.write_v2` (state, error_code, message) and `onec.command`;
- `onec.command` has no `step` column, so order by `created_at`.

## Tests (one cargo build at a time)

- native: `dotnet test tests/OneC.Tests -v q --nologo` in this repo (735 on 2026-12-02, round 2). Stop the native
  Connector first: the test run rebuilds the same Debug Supervisor/Host binaries it runs from.
- module: `ONEC_TEST_DATABASE_URL=postgres://aiba:aiba@127.0.0.1:25435/onec_wv2_test cargo test --bin aiba-onec`.
- backend: `cargo test -p aiba-accounting --lib <filter>`. Another session may hold the build-dir lock; wait for it, never kill it.
- Disk: the backend's `target\debug` grows past 12 GB and filled C: on 2026-12-02 (`os error 112`). Deleting it costs a
  15-minute full rebuild of `aiba-api`; the backend must be stopped first (it runs from that folder).

## Proven scenarios (2026-12-02), repeatable

| Scenario | Command / fixture | Expected |
|---|---|---|
| KAN sale with verify | kirim send `kan-sale-3` | order + realization posted, `basis_rows_verified`, СФ from the realization |
| KAN verify mismatch | raw realization on that order with Количество 2 | `failed` / `basis_rows_differ`, both sides in the message, nothing written |
| Kanstik receipt, duplicate account cards | kansler_bank send `kst-in-r2` | posted, INFO `duplicate_bank_account` (bounded history), the same cards as before |
| Preflight, clean | `_e2e\guard\guard-live.ps1 -Case validate-clear` | `validated`, INFO `duplicate_guard_clear`, `fill_check_passed`, `postingChecked:false` (a cold session can take > 60 s → `validation_pending`; run it again) |
| Preflight, business duplicate | `-Case validate-dup` | `invalid`, ERROR `business_duplicate` naming AA000000155 |
| Preflight, own marker | `-Case validate-existing` | `validated`, `existing` = AA000000155 |
| Guard on a real write | `-Case dup-write` | write `failed` / `business_duplicate` (user); `-Case validate-deleted -Marker <its marker>` then shows `existing: null` |
| Deleted marker document | `-Case deleted-make` → edge `POST /v1/bases/Kanstik/documents/ПлатежноеПоручениеВходящее/<ref>/mark-deleted` (header `X-AIBA-Token` = the `token` in the native out-log's ready line) → `-Case validate-deleted -Marker <its marker>` | `invalid`, ERROR `marker_document_deleted` |
| Catalog write schemas (KAN) | `Invoke-Mod POST /api/internal/v2/connections/4/reads @{kind='metadata.refresh'; idempotencyKey=<new>; payload=@{catalogs=@('ДоговорыКонтрагентов','БанковскиеСчета','Нет')}}` | `succeeded`; rows `schema:catalog:<name>` with `catalogName`, `configurationVersion` = the manifest's, no `documentName` / `schema.name`; `missing` has `catalog:Нет` |

### KREA-70 card advance (eco copy, conn 3, company 2) — D63/D64

1. Seed the bank side: `pwsh -File C:\aiba\_e2e\eco-advance-seed.ps1 -Tag <t> -Sum <cheque total> -CardDay <yyyy-MM-dd> -Day <yyyy-MM-dd>`.
   It writes a posted «Списание с расчетного счета» (Перечисление подотчетному лицу, Дт 4220 / Кт 5530, purpose
   «… по картам <CardDay>»). **Required on 3.0-family bases:** the header `СчетУчетаРасчетовСКонтрагентом` (4220). Without
   it the posting dies «Cannot convert value to Boolean» (`УчетВзаиморасчетовСПодотчетниками`, line 1599). Use a new
   sum + day per run: the plan finds the advance by its card day and sum.
2. Live: `pwsh -File C:\aiba\_e2e\corp-card.ps1 -Tag <t> -Day <card day> ...` (save, match, send). Expect
   `status: sent`, `movements.ok: true`, `analytics: verified` (or `partial` with `expense_subconto_unverified`),
   `organization: ok`, `invoice.applicable: false`. A re-send answers `already_written`.
3. Queue: `pwsh -File C:\aiba\_e2e\corp-queue.ps1 -Tag <t> -Card -Day <card day> -GoodsGross .. -GoodsVat .. -ServiceGross .. -ServiceVat ..`
   stops the native Connector, sends, restarts it, and waits on `km.onec_deferred_send.state`. While the operation
   runs, the dispatch row must stay `pending` (preparing), never `failed`.

4. Monthly (D65/D67): seed one Списание per cheque (new sum + card day each), then
   `pwsh -File C:\aiba\_e2e\corp-monthly.ps1 -TagList a,b -DayList d1,d2 -GoodsList g1,g2 -ServiceList s1,s2 [-Mode queue]`
   (comma strings — `pwsh -File` passes an array as one string; `-PrepOnly` saves + matches without admitting,
   `-AdmitOnlyExisting` admits saved cheques). Acceptance cases: `corp-monthly-cases.ps1 -Case queue|conflict|uncertain|restart`
   with the same lists (`-Log <native log name>` = the running supervisor's `*.out.log`, for the dev fault token).
   `uncertain`/`restart` arm a 1C write hang (needs `AIBA_HOST_FAULTS=1`); a write past its 240 s deadline settles only
   after a marker probe: `POST /api/internal/v2/writes/<id>/resolve-not-landed` (what «1C yozuvlari» does) → `found`.
5. Row-tuple guard proof without writing: `guard-rows-live.ps1 [-WriteId <landed monthly write>]` (document.validate).
   The preflight needs a fresh base32 marker token (`AIBA_EE_` + 10 of `A-Z2-7`) carried in Комментарий, no `post`.

`guard-live.ps1` note: PowerShell names are case-insensitive — a script variable `$marker` overwrites a `-Marker`
parameter. That once made a check look up the wrong marker; the script now uses `$origMarker`.

## Cleanup when done

1. Stop native, backend, module and stub.
2. `docker stop aiba-m1-e2e-pg`.
3. Delete the base copies, `onec_wv2_test`, and the secrets in `_e2e`.
4. Test documents stay in the KAN, Kanstik and signum clones. The lists are in the status file.
