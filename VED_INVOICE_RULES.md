# VED invoices (счёт-фактура) on the native write path — rules and evidence (D-VED-2)

2026-12-09, VED step 1. Evidence is read-only: `C:\aiba\_e2e\ved-sf-survey.ps1` → `C:\aiba\_e2e\corp\ved-sf-survey.log`
(QUERY through the onec module; eco copy = conn 3, signum = conn 6). Path keys as in `VED_NATIVE_PLAN.md`, plus
CONN = `C:\aiba\connector\apps\app\` (the old Tauri Connector, release checkout).

## 1. Rule implemented

- The native path never appends an invoice to a VED document. `sotuv::run_write_step` takes the caller's step plan,
  `NativePlan` (ACC `sotuv.rs:11464-11515`):
  - `Sotuv`: the document, then `sf_registration_step` for a ПТУ / Реализация — as before. Used by Sotuv's two calls.
    Kirim has its own copy of the step list and is untouched.
  - `Ved`: the document alone, source `ved` (module marker `AIBA_VED_…`). ГТДИмпорт, import ПТУ, export Реализация,
    customs-fee ПТУ, ПоступлениеДопРасходов.
  - `VedInvoice`: the realization's СчетФактураВыданный alone, with `_fillFromBasis` from its `ДокументОснование`;
    source `ved`.
- Export realization: exactly one invoice path, `ved_realization::write_sf` (ACC `ved_realization.rs:3560-3632`).
  - Applicability: every posted realization on a native base; on a relay base only in the modern mode, because the
    Connector registers one by itself there (`:3573-3583`).
  - Identity: its own guard row `vedsf:<realization ref>` / `1c_ved_real_sf`, and a live QUERY for a СФ based on the
    realization (number + year; header `ДокументОснование`, else the `ДокументыОснования` table) before the write and
    after a refusal (`existing_sf`, `:3535`).
  - Dependency: the realization is posted and its ref is known (`:3293`, `:3387`).
  - Recovery: the realization landed but its СФ failed → «Счет-фактурани қайта яратиш» (POST …/realization/post) on a
    posted realization runs `write_sf` only (`:3334-3346`). A `pending` / `uncertain` СФ row blocks a second one.
  - Body: header + `ДокументОснование` (`sf_payload`, `:3418`); natively plus `_fillFromBasis`. The relay adapter filled
    a document with a basis and no rows from that basis by itself (CONN `src-tauri/resources/1c-adapter/main.os:4765-4839`,
    called at `:18896-18906`); the native host fills only when told.
- Customs-fee receipt and import receipt: no invoice on the native path. Where one applies it becomes an explicit
  step of slice D / slice B (§2), never an appended one.
- The relay path is unchanged.

## 2. Findings per operation

Counts are live documents (not deletion-marked). «AIBA-written» = the Комментарий carries «AIBA».

| Operation | Invoice | Applicable | Evidence | Legacy relay | Native before | Rule now |
|---|---|---|---|---|---|---|
| Export realization (C), РеализацияТоваровУслуг in currency | СчетФактураВыданный | **Yes**, one per posted realization | eco: 64/64 foreign-currency realizations (USD 15, RUB 45, EUR 4) carry a posted СФ, never two: 58/58 hand-made, 6/6 AIBA-written (№164, 165, 167-170). Baseline сум: 53/55. signum: 0/3 (2019-2025, another configuration family). | The Connector registered a posted СФ after every successful Реализация (CONN `src/providers/onec-sync-provider.tsx:13338-13350` map, `:13351-13462` body, `:13761-13841` call; posted whatever the parent `:13802-13813`; prebuilt documents take the same loop, `:10209-10270`). Plus `write_sf` in the modern mode. | Two paths: the appended `sf_registration_step` (`VED_NATIVE_PLAN.md` §0.3) and `write_sf`. | `write_sf` only (§1). |
| Customs-fee receipt (D), ПТУ with Услуги from a customs counterparty | СчетФактураПолученный | **Conditional** (company practice), VAT 0 | eco: 6/8 posted receipts carry a posted СФ, all VAT 0. Hand-made 4/6 (0000-000299, 423, 424, 518 yes; 425, 426 no). AIBA-written 2/2 (522 → СФ 525, 524 → СФ 527), registered by the relay Connector: the СФ carries the receipt's comment and no module marker. signum: 2/6 (one with VAT 3 717, «Авиа таможня» 2021). | The Connector registered one after every ПТУ (same lines). next wrote none itself and relied on that and on the appended step (ACC `ved_services_core.rs:50-53`, reworded in this change). | The appended step. | None on the native path. Slice D: an explicit step whose applicability is the company's, learned from its own hand-made fee receipts (`settings/suggest` already reads the latest one); one live СФ by `ДокументОснование` + its own guard row; `НомерВходящегоДокумента` = the act number (graph 7 / EK); VAT 0. |
| Import receipt (B), ПТУ in the invoice currency from a non-resident | СчетФактураПолученный | **Conditional** (company practice), a VAT-0 registration | eco: 5/5 posted foreign-currency receipts carry a posted СФ, VAT 0 (3 with a ГТДИмпорт). The AIBA-written draft 523 got a POSTED СФ 526 from the relay Connector. signum: 360/2 179 posted (16.5 %; 247/2 036 of those with a ГТДИмпорт), VAT > 0 on 2. | The Connector registered one after every ПТУ (same lines), kansler_ved's relay receipts included. | The appended step. | None on the native path. Slice B: an explicit step, per company; its default is the base's own practice (eco yes, signum no). |
| ГТДИмпорт (A) | — | **No** | — | Not in the Connector's map (ПТУ / Реализация only). | None. | None. |
| Additional expenses (E), ПоступлениеДопРасходов | СчетФактураПолученный | **Conditional**; neither path ever added one | eco: 5/5 posted carry one. signum: 1 151/4 942 (сум) + 3/30 (USD). | None. | None. | None (unchanged). Slice E may add an explicit step. |

Configuration facts for the import receipt:
- The receipt books no VAT: `УчитыватьНДС` false, «an import's VAT is assessed by customs and lands through the
  ГТДИмпорт» (ACC `ved_imp_receipt_core.rs:2679-2683`).
- The import VAT deduction is the ГТДИмпорт's own flag, «Отразить вычет НДС в книге покупок» or Venkon's
  `НДСПредъявленКВычету` (ACC `ved_imp_gtd_core.rs:2030-2036`, set at `:2185-2197`).
- So a СФ on an import receipt deducts nothing; it only registers the supplier's document.

## 3. Known limits

- A realization that lands late (queued, or `uncertain` then reconciled) gets its СФ only through «post» today. The S4
  late-landing hook should run `write_sf` (VED_NATIVE_PLAN.md steps 3/4).
- The relay registered a posted СФ even next to a draft parent (523 → 526). The native rule writes the realization's
  СФ only after the realization is posted.
- A legacy-profile realization on a native base got its СФ from the appended step before; it now gets it from
  `write_sf` (the modern-mode gate applies to relay bases only).
