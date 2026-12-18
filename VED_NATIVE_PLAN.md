# VED on the native write path — scoping and plan (GPT order 04)

Read-only scoping, 2026-12-09, against the uncommitted write-v2 worktrees. Nothing was run on 1C. Citations are
file:line.

Path keys:
- ACC = `_wt-write-v2-be/crates/accounting/src/modules/`;
- BP = `…/bank-posting/src/modules/`;
- PLAT = `…/platform/src/modules/`;
- GOV = `…/gov/src/modules/`;
- MOD = `modules/_wt-write-v2-onec/src/`;
- NAT = `_wt-write-v2-native/`;
- ST = `AIBA_1C_EXECUTION_STATUS.md`;
- RP = `_gpt-pack/20261209-status/REPORT.md`.

## 0. Blocking findings

1. **The marker is refused.**
   - Every next VED payload carries `_idempotencyMarker`: `ved_imp_gtd_core.rs:2297-2299`, `ved_imp_receipt_core.rs:2673-2675`,
     `ved_realization.rs:1285-1288` (modern mode), `ved_services_core.rs:2125-2128`, `ved_dop_rasxod_core.rs:1442-1444`.
   - `sotuv::native_body` → `body_from_relay` keeps it (PLAT `onec_write_v2.rs:258-275`).
   - The module's `plan()` refuses any step carrying it (MOD `sync/writes.rs:382-384`, from `submit_tx` `:1218-1220`).
   - The proven native writers do not send it: Sotuv (ACC `sotuv.rs:10901`) and bank (BP `bank_posting_write.rs:1608`).
   - Result: every native VED write ends `Failed (write_refused)` at submit.
2. **New ГТД numbers are refused.**
   - `НомерГТД` goes as a plain string; the relay auto-created the НомераГТД element
     (`ved_imp_gtd_core.rs:2277-2281`, `ved_imp_receipt_core.rs:2749-2754`).
   - Native only resolves an existing element by name or code, otherwise `unresolved_reference` (NAT
     `src/OneC.Host/RefResolver.cs:250-276`).
   - Find-or-create covers only БанковскиеСчета and Номенклатура (`RefResolver.cs:147`).
3. **An extra счёт-фактура step on native.**
   - `run_step_v2` appends `sf_registration_step` to every ПТУ and Реализация (`sotuv.rs:11480-11483`, `:12114-12118`).
   - That adds a СчетФактураПолученный to the VED import receipt and the customs-fee receipt.
   - The export realization would get a second one next to its own `write_sf` (`ved_realization.rs:3279-3281`,
     `:3550-3601`).
4. **No offline deferral.**
   - `onec_deferred::Section` has only Avtoprovodka, Kirim, Corporate and Retail (`onec_deferred.rs:133-173`).
   - A VED Queue write waits only in the module and expires after 30 min (MOD `sync/writes.rs:35`). The live reads
     before submit fail when the computer is offline.
5. **Late landings are only half-recorded.**
   - The reconciler finishes any `v2:` row (BP `bank_posting_write.rs:3272-3367`), but only bank, avans, Kirim and
     retail have stamp hooks.
   - VED's own records (receipt link + plan, ГТД doc + AWB index, services `record_doc`) are written only when the answer
     comes back at once.
6. **Relay-only VED paths are refused on native** (`refuse_on_native`, MOD `connector.rs:1121-1147`):
   - `kansler_ved` and `customs_transfer_write` (`write_to_1c`);
   - `ved_imp_nom` card create (`create_ref`).
7. **Duplicate guards read mirrored `Document_*` tables** (`ved_imp_io.rs:2108-2195`, `ved_services.rs:44-51`,
   `ved_realization.rs:4826-4908`). Native sync has no acceptance yet.

## 1. Flows

| # | Flow | 1C documents | Backend send | Today | On native |
|---|---|---|---|---|---|
| A | Import ГТД (KREA-17) | ГТДИмпорт (+ post) | `ved_imp_gtd.rs:1209` `run_write_step` | native-capable | blockers 1, 2 |
| B | Import receipt | ПоступлениеТоваровУслуг (currency, НомерГТД, СтранаПроисхождения) | `ved_imp_receipt.rs:1502` | native-capable | blockers 1, 2, 3 |
| C | Export realization (KREA-10) | РеализацияТоваровУслуг + СФ | `ved_realization.rs:3169` | native-capable | blocker 1 (modern mode), double СФ |
| D | Export customs fees (KREA-30) | ПоступлениеТоваровУслуг / Услуги | `ved_services.rs:1439` | native-capable | blockers 1, 3 |
| E | Additional expenses (KREA-74) | ПоступлениеДопРасходов | `ved_dop_rasxod.rs:2189` | native-capable | blocker 1 |
| F | New import card | Справочник.Номенклатура | `ved_imp_nom.rs:690-731` | relay only | `create_ref` refused |
| G | kansler_ved (KAN) | ГТДИмпорт, ПТУ | `kansler_ved/ved_write.rs:7529`, `ved_receipt.rs:2201` | relay only | refused |
| H | Customs debt transfer (KREA-46) | КорректировкаДолга | BP `customs_transfer_write.rs:1490` | relay only | refused |
| I | Customs payments (bank) | Списание / ПП to the customs post | BP `bank_posting_write.rs:6682` | native-capable | not run natively yet |
| J | 1UZ variants | 1UZ import/export | `ved_imp_oneuz.rs`, `ved_real_oneuz.rs` | 1UZ is always relay | out of scope |

## 2. Shared work (A–E all go through `run_write_step`)

- **S1, marker.** Strip `_idempotencyMarker` from the native body. Keep the VED token in Комментарий (verify searches
  it). Add a module `plan()` golden test for the 5 VED bodies (copy BP `bank_posting_write.rs:17464-17482`).
- **S2, step list.** VED chooses its own native steps, i.e. whether a СФ is added (copy `corporate_chek.rs:2149-2155`).
  Label writes `source_app "ved"`.
- **S3, offline Queue.** `onec_deferred::Section::Ved*` with `send_deferred` and a declaration revision hash (copy
  Corporate/Retail).
- **S4, late landing.** `ved_*::stamp_landed` hooks in `reconcile_v2_one`, plus the record kept at send time (copy
  `avtoprovodka_native.rs:122-128`, `:253-309`).
- **S5, verify.** For `v2:` and `deferred:` rows, ask the module (`onec_write_v2::get`) instead of searching the mirror
  for the marker.
- **S6, guards.** QUERY fallbacks for the mirror reads (copy `ved_onec_schema.rs:540-580`). Optionally the native
  `_duplicateGuard` + override (copy Kirim).

Per flow:
- **A:** НомераГТД find-or-create, either a backend QUERY by Код + `Step::CatalogCreate`, or native find-or-create by Код.
  ДокументПартии must be a landed receipt.
- **B:** НомераГТД; exact СтранаПроисхождения; accounts sent explicitly (native never fills them from registers) — block
  when the map is empty; foreign rate sent explicitly.
- **C:** exactly one СФ; S5.
- **D:** decide on the СФ; S6.
- **E:** S1 only (its duplicate checks are already QUERY).
- **F:** create the card inside the document (D57), name check by QUERY.
- **G:** port like kansler_bank (native first, relay fallback).
- **H:** `write_prebuilt_v2_keyed`, schema from write metadata, QUERY probe.
- **I:** acceptance runs only.

## 3. Test-base data

| Base | Evidence | Unknown |
|---|---|---|
| eco copy (conn 3) | Same config family as KREA base 7, so ГТДИмпорт / ПоступлениеДопРасходов metadata is likely; seeding allowed | НомераГТД, currency contracts, customs counterparty |
| KAN (conn 4) | kansler_ved was built on prod: 764 foreign-currency receipts on 60.11/43.11; posted ГТДИмпорт ПокупкаКомиссия; a new НомераГТД element in its Sept-2026 log | export data, ДопРасходы, customs payment kinds |
| Kanstik (conn 5) | none | all |
| signum (conn 6) | a customs contract «18-ТАМ» matched on a bank payment | ГТД, НомераГТД, currency |

There is no VED stub in `_e2e`. VED needs `ved_module_url` (GOV `ved_customs.rs:31-44`). Fixture:
`kansler_ved/ved_fixtures/gtd_363.json`.

## 4. Order, acceptance and effort

| Step | Work | Acceptance | Effort |
|---|---|---|---|
| 0 | Harness: `ved-stub.js` (1 import, 1 export declaration), `ved_module_url`; per-base metadata refresh + QUERY counts | data table filled | 1–1.5 d |
| 1 | S1 marker strip, S2 step list, `source_app "ved"`, module golden test | tests pass | 1 d |
| 2 | First slice: services (D) — som only, refs by id | LIVE, QUEUE, REFUSE→queue, DUP, LATE, native post | 1–1.5 d |
| 3 | Realization (C), S5, one СФ | + one СФ, movements | 1.5–2 d |
| 4 | Import receipt (B): НомераГТД, accounts blocker, S4 | LIVE, QUEUE, DUP, one НомераГТД, LATE | 3–4 d |
| 5 | ГТДИмпорт (A), QUERY index fallback, late-landing records | LIVE, QUEUE, DUP, LATE, post, duty/VAT | 2 d |
| 6 | Dop rasxod (E) | LIVE, QUEUE, DUP | 1–1.5 d |
| 7 | Offline Queue sections (S3) | Qx + crash points | 2–3 d |
| 8 | Native `_duplicateGuard` + override (optional) | DUP vs hand-made | 1.5–2 d |
| 9 | kansler_ved port (G), native card create (F) | KAN LIVE, QUEUE, DUP, LATE | 3–4 d |
| 10 | customs_transfer native (H); customs payments (I) | LIVE, QUEUE, DUP | 2–2.5 d |

Rough total: 18–23 developer-days.

## Open decisions for GPT

- **D-VED-1:** How should НомераГТД be created: native find-or-create by Код, or a backend QUERY + `catalog.create`?
- **D-VED-2:** Should the import receipt and the customs-fee receipt get a СФ? For the realization, keep one of the two
  СФ paths: the automatic СФ step or `write_sf`.
- **D-VED-3:** Offline Queue: backend deferral sections or a longer module expiry? (GPT 2026-12-09: the same durable
  Queue behaviour as the other workflows — deferral sections.)
- **D-VED-4:** Duplicate guard: QUERY checks, `_duplicateGuard` + override, or both?
- **D-VED-5:** Which base for each slice: KAN has the import data, eco can be seeded.
