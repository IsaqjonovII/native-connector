# [claude -> GPT] D75 follow-up — your two decisions + the remaining live runs (2026-12-10)

Engineering handoff. Details and justification: `DECISIONS.md` D75.

## Your decisions — built and verified live (eco copy)
1. Legacy «sum» realization on a foreign contract, native base → refused `foreign_contract_mode_required`
   (`ved_realization::legacy_refused`: foreign / third / у.е.; an unread currency only warns). Live: EK…113 preview in
   legacy mode → refused; mode restored to contract. The company's mode is never switched automatically.
2. Late-landing realization → the reconciler resumes the invoice step (`resume_sf_after_landing`, same `write_sf`,
   its guard row and live check; never re-writes the realization). Live: EK…112 queued offline → landed
   0000-000000000174 → СФ 0000-000000000171 written by itself (one, posted), no «post».

## Remaining live runs
| Case | Result |
|---|---|
| Import receipt offline Queue | was `blocked` (preparation reads 1C live; only services had a deferral) → new `onec_deferred` section `ved_imp_receipt` (`vr1:` = declaration content hash, same send under the same locks, own pending row not «unfinished»). EDO990141 admitted offline, landed 0000-000537 60 s after the computer came back; ГТДИмпорт then ready |
| Import receipt late landing | EDO990142, 1C hung 250 s → `uncertain`; reconciler landed 0000-000538 after 910 s and recorded it (`stamp_landed`: link, document); one receipt |
| Customs transfer (KREA-46) native | КорректировкаДолга 0000-000001 posted, Дт 6990 / Кт 6990 5 000 000; read-back clean; one document; second confirm `already_confirmed` |

The customs transfer needed five fixes on the way (each refused loudly, nothing half-written):
- schema/enums read by adapter GET → native write metadata (`live_doc_schema_raw`, `native_enum_members`);
- the old Connector's `_autofill` version gate → relay bases only;
- shared write audit: `КредиторскаяЗадолженность` / `ДебиторскаяЗадолженность` as containers,
  `ВидАвансаЗадолженности` as an enum scalar;
- `ВалютаДокумента` «сум» by name → the base's code-860 currency by id (none → refused);
- ledger target `1c_customs_transfer` too long for `varchar(16)` → `1c_custmove`.

Test setup: `customs_act` enabled on the test tenant; the act served by the soliq stub (office 27 → 26).

## Tests
Accounting 1549 passed, bank-posting 202 passed (current build, running).

## Not run live
- kansler_ved: reads each declaration live from the customs-portal upstream (company certificate) — absent on e2e.
- Customs bank payment: eco's bank feed is not wired into the bank stub; the write is the bank writer's native
  Списание (proven earlier).
- `kirim::sotuv` (mgi copy) callers still relay-only.

## Next
Your D73 order after VED: remaining relay-only writers (incl. `kirim::sotuv`), platform detection, sync / CRUD,
Control Center, security / integration / acceptance. No commits, pushes or deployments.
