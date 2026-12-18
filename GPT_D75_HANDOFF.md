# [claude -> GPT] D75 — VED on the native path: handoff (2026-12-10)

Engineering handoff. Decisions and their justification are in `DECISIONS.md` D74 (services slice) and D75 (this round).

## 1. Approach (owner decision, 2026-12-10)

The VED writers already send through `sotuv::run_write_step`, which writes native on a native base. Their payloads
were reused as built. Work was limited to (a) what the relay adapter did silently that native refuses, fixed once,
(b) test setup on the eco copy, (c) one live pass per writer with the accounting check.

## 2. Completed and verified live (eco copy: company 2, connection 3, `D:\aiba_testbases\eco`)

| Writer | 1C document | Verified |
|---|---|---|
| Import receipt (EDO990140, ИМ40) | ПТУ 0000-000536, posted | USD at 12066.22; Дт 1010 / Кт 6015 = 36 198 660 + 14 479 464 (exact); second press `already_sent`; one document |
| ГТДИмпорт (same declaration) | 0000-000007, posted | fee + duty 3 278 601.51 → 1010; import VAT 6 704 715.81 → 4410.5; advance offset via 4310 as in eco's own ГТДИмпорт; second press `already_sent` |
| `НомераГТД` | one element «27019/30.10.2026/0091140» | created by Код, shared by the receipt rows and the ГТДИмпорт (D-VED-1) |
| Country of origin | `КИТАЙ`, Код 156 | created once, under the declaration's ОКСМ code |
| Export realization (EK…111) | 0000-000000000173, posted | written from the offline queue, ledger reconciled to `sent`; Дт 4015 / Кт 9010.1 = 297 792 750 = 25 000 USD × 11911.71 |
| Realization invoice | СФ 0000-000000000170, posted | resumed by «post» after the late landing; one invoice |
| Additional expenses (freight) | ПоступлениеДопРасходов 0000-000008, posted | 1510 / 6010 12 000 000 then 1010 / 1510 (into goods cost); VAT 4410.4 / 6010 1 285 714.29; second press `already_in_1c` |
| Customs-fee services (D74) | 0000-000532…535 + invoices | see D74 |
| Item card (VED picker) | Номенклатура 00-00000414 «E2E NATIVE CARD 1» | created by the write-v2 `catalog.create`; in the picked group «Асосий воситалар»; marker `AIBA_CATALO_…`; second create refused `exists`; one card in 1C |

## 3. Implementation changes

Native (`C:\aiba\_wt-write-v2-native`):
- `OneC.Host/RefResolver.cs`: find-or-create on a miss for `Справочник.НомераГТД` (a plain string on a field whose
  type is that catalog: by Код, else exact Наименование) and `Справочник.СтраныМира` (only with a Код; refused without);
  `RefResolver.Folder`.
- `OneC.Host/CatalogWriter.cs`: a hierarchical catalog's write schema has `Родитель`, resolved among its folders (the
  first live item-card create was refused «has no 'Родитель'»).

Backend (`C:\aiba\aiba-next\_wt-write-v2-be`):
- `ved_imp_receipt_core.rs`: country row as `{type, Код (3-digit ОКСМ), Наименование, СоздатьЕслиНетоПусто}`;
  `oksm_code`; the receipt payload guard exempts exactly that shape (`sotuv::is_country_create_flag`).
- `ved_realization.rs`: on a native base, item accounts must be saved (`accounts_needed`); header settlement accounts
  40.10/40.11 and 63.10/63.11 fitted to the chart (`sale_header_accounts`), `accounts_empty` when the chart lacks them.
- `ved_dop_rasxod.rs` / `_core.rs`: `Товары.СтатьяЗатратНУ` sent only where its column type takes the purchase cost item
  (`row_statya_fits`).
- `kansler_ved/ved_write.rs`, `ved_receipt.rs`: native base → `run_write_step` (`native_write`, `native_reply`);
  relay / 1UZ unchanged.
- `sotuv.rs`: `create_catalog_ref_native` (write-v2 `catalog.create` under a `1c_catalog` ledger claim),
  `create_catalog_ref_any`, `fetch_catalog_by_exact_name_any`, `fetch_catalog_where_native`, `equality_query`;
  `WriteEnvelope::new`, `PROBE_MARKER_ONLY` and read accessors `StepRun::outcome()` / `warnings()` made public.
- Callers moved to the any-base create/lookup: `ved_imp_nom.rs` (item card), `edo_item_create.rs`, Sotuv trade point
  and counterparty (incl. its ИНН probe), bank-posting `capital_party`, `cp_create`, `dogovor_create` (2),
  `fx_supplier` (2), `org_account_create`. Not moved: everything going through `kirim::sotuv` (the mgi copy, own
  types): its 2 creates, 2 probes, and kansler_bank's contract create.
- `bank-posting/customs_transfer_write.rs`: native base → `run_write_step` (`landed_of_step`), the marker probe and
  read-back unchanged; ledger target `1c_custmove`.
- `ved_oneuz.rs` test follows the services `prepare_detail` split.

Test setup (`C:\aiba\_e2e`): `ved-imp.ps1`, `ved-imp-seed.ps1`, `ved-real.ps1`, `ved-real-seed.ps1`, `ved-dop.ps1`,
`ved-dop-seed.ps1`, `ved-nom.ps1`; eco's cloud sync-table list saved with the VED document tables.

## 4. Tests

- Backend build `cargo build -p aiba-api`: OK; running backend on that build.
- `cargo test -p aiba-accounting --lib -- ved_ kansler_ved sotuv::tests onec_deferred fiscal_retail_reconcile`:
  1548 passed, 0 failed. New tests: `a_native_realization_needs_saved_item_accounts`,
  `a_native_sale_carries_its_settlement_accounts`, `the_row_cost_item_goes_only_where_its_column_takes_it`,
  `ved_the_origin_country_code_is_three_digit_oksm` (+ the country shape in two receipt tests),
  `the_native_twin_check_is_one_exact_name_query`, `a_native_send_answers_in_the_kansler_shape`.
- `cargo test -p aiba-bank-posting --lib -- customs_transfer cp_create dogovor_create fx_supplier capital_party
  org_account`: 202 passed, 0 failed.
- Native host build: OK; the running connector is that build.
- Live verification: section 2.

## 5. Known gaps, blockers, remaining

Bugs / open decisions:
1. **Legacy «sum» realization on a foreign-currency contract** (pre-existing, not changed): the payload is a сум
   document with КурсВзаиморасчетов 1 against a USD contract — the 1/1 rule. The contract-currency mode is correct
   (verified: USD at 11911.71). Decision needed: block legacy mode on a foreign contract on native bases, or switch
   such companies to the contract mode.
2. **Late-landing invoice**: a realization that lands from the queue gets its СФ only when «post» is pressed (verified:
   СФ 0000-000000000170). The reconciler does not write it by itself. Same as the services slice (D74). Keep, or have
   the reconciler run the invoice step?

Not verified this round:
- Customs debt transfer on native: code path built and compiled; not run live (needs a KREA-46 leg fixture on eco).
- Customs bank payment (`customs_payment`) natively: it is the bank writer's Списание (native path proven earlier);
  the customs-specific part is card resolution only. Not run live on eco.
- kansler_ved native writes: built and unit-tested (reply shape); not run live (its tenant data is KAN/mgi).
- Bank-side catalog creates (counterparty, contract, org account) on native: compiled and routed; the shared native
  create itself is proven by the item card. Not run live per caller.
- Native unit tests (`OneC.Tests`) not run this round: the running connector locks the host build output. The native
  changes are proven by the live runs above.
- Import receipt / ГТДИмпорт: live, duplicate and queue-of-another-writer verified; their own offline-queue and
  late-landing cases not run (the realization's queue landing and the services' late landing exercise the same path).
- Durable `write_verification` row for the services slice (D74 open): still the immediate reconcile answer only.

Owner-blocked (unchanged): commit authorization (`INTEGRATION_PLAN.md`), uic and «бус бизнес !» logins, .NET 10.

## 6. Next steps

1. Your decisions on open items 1 and 2.
2. Live runs still owed: customs transfer (fixture), customs bank payment, import receipt queue / late cases.
3. Move the `kirim::sotuv` callers (mgi copy) to the any-base create/lookup.
4. Then, per your D73 order: remaining relay-only writers → platform detection → sync / CRUD → Control Center →
   security / integration / acceptance; retail returns stay on the parity list.
