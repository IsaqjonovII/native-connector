# DECISIONS.md — architecture decisions and their evidence

Each decision records what was decided, why, and where the proof lives. A decision here is
changed only when new evidence contradicts it — and then the user is asked first
(`AGENT.md`).

Sources: `C` = `DOTNET_ONEC_CONCURRENCY_RESEARCH.md`, `I` = `DOTNET_ONEC_INTEROP_RESEARCH.md`,
`P` = `DOTNET_REWRITE_PERFORMANCE.md`, `research/com-threading-probe/README.md` = `T`.

---

## D01 — WinUI 3 + .NET for the desktop rewrite

**Decision.** The next-generation connector is a native WinUI 3 / .NET desktop app talking to
1C from .NET directly. oscript is not carried forward.

**Why.** User decision (2026-09-21, "moving from research into the real WinUI + .NET
rewrite"). Supported by: oscript's COM wrapper releases RCWs on the finalizer thread
(`COMWrapperContext.Finalize`), the crash mechanism in D06 (T §4); the oscript adapter is
strictly serial with one connection per process; .NET gets real in-process concurrency
(C, T §1–2).

**Status.** Direction set. The WinUI shell exists only as a throwaway prototype
(`prototypes/winui-aiba-shell`); integration has not started.

## D02 — One OneC.Host process per (platform version, bitness)

**Decision.** Each host process binds exactly one `comcntr.dll`. Bases needing different
platform versions go to different processes.

**Evidence.** Loading a second comcntr into a process fails with win32 127
(`ERROR_PROC_NOT_FOUND`): the first load maps 69 unversioned sibling DLLs (`core83.dll`,
`backbas.dll`, …) and the second version's imports resolve against them (I §2). A loaded
comcntr cannot be unloaded, and `TYPE_E_CANTLOADLIBRARY` follows any attempt to tear it down
and recreate it (T §5). Bitness is a process property.

**Consequence.** `ComActivator.Bind` refuses a second path instead of half-loading it.
Option A of the interop brief (one host for all versions) is impossible.

## D03 — Minimise host processes: file bases join an existing host

**Decision.** `HostPlan` places server bases first (exact version), then puts each file base
on the oldest acceptable install that already has a host. A new process is created only when
no existing host can serve the base.

**Evidence.** Server bases need the exact server version; file bases open on any newer
platform (I §2: 8.3.18 client vs 8.3.15 server → "Different client and server versions";
8.3.18 opens the 8.3.15 file base). Each host costs ~35 MB before any session (P). With the
first implementation (newest install for file bases) the two test bases needed 2 processes;
after the fix, 1.

## D04 — Explicit comcntr.dll activation; no global regsvr32 switching

**Decision.** `ComActivator` loads comcntr from an explicit path with
`LoadLibraryEx(LOAD_WITH_ALTERED_SEARCH_PATH)` → `DllGetClassObject` →
`IClassFactory::CreateInstance`. The registry is never read or written for activation.

**Evidence.** With HKCR pointing at 8.3.15, a process ran 8.3.18 and 1C itself reported
`ВерсияПриложения = 8.3.18.1289` (I §2). The ProgID route silently ignored the requested
version in every case. No admin rights, no PATH change, no colocated files needed — tested
with `SetDllDirectory` disabled and a clean PATH. SxS manifests also work but require writing
into `Program Files\1cv8\<ver>\bin`, so they were rejected.

**Supersedes.** README finding 5 ("exactly one registry slot per machine") is true of the
registry but no longer a constraint for us.

**Correction (2026-09-23, see D29).** "The registry is never read" was true of activation
only. The connector's *IDispatch* loads its registered type library, so while `Connect` went
through `Dispatch`, the host still depended on the TypeLib registration — and failed with
`TYPE_E_LIBNOTREGISTERED` when it disappeared. D29 removes that dependency.

## D05 — Controlled IDispatch, no C# `dynamic`

**Decision.** All 1C calls go through `OneC.Interop.Dispatch` (hand-rolled `IDispatch` with
`PreserveSig`, reading `EXCEPINFO` directly). `dynamic` is banned from production code.

**Evidence.** The C# runtime binder throws `NullReferenceException` whenever
`EXCEPINFO.scode == 0 && wCode != 0` — which is every 1C runtime error (query, `Записать`,
`NewObject`). The same errors carry full text in `bstrDescription` (I §5). Even when it
survives, `dynamic` truncates connector errors ("User identification failed" vs "… Incorrect
user name or password"). The "textless 1C error" of the first report was this binder bug.
Typed interop is impossible: only `V83.ComConnector` has a type library; every object past
`Connect` reports `GetTypeInfoCount = 0` and `IProvideClassInfo` → `E_NOTIMPL` (I §3). The
wrapper was also 10–30% faster (I §4).

**Parity.** `LiveTests.DispatchPathReturnsTheSameRowsAsDynamic` proves identical rows.

## D06 — Deterministic COM ownership: ComRef / ComScope

**Decision.** Every COM object is owned by a `ComRef` and released with
`FinalReleaseComObject` on its creating thread, in reverse creation order (`ComScope`).
Wrong-thread release throws. Nothing depends on the GC finalizer.

**Evidence.** Leaving RCWs to the finalizer killed the process with `0xC0000005` / heap
corruption `0xC0000374` after ~40 queries; releasing deterministically ran clean and roughly
doubled throughput (T §4, C). The same fix withdrew the old "never use `sel.Get(0)`" landmine
— index access ran K=8 × 50 with zero errors once RCWs were released properly (I §7).

**Note (2026-09-24, milestone 5.2).** 1C hands out some objects as *shared identities* — `Тип`
values and metadata objects come back as the same COM pointer every time, and .NET maps one
pointer to one RCW. `FinalReleaseComObject` through one owner then separates the RCW for every
other holder (`InvalidComObjectException`, found by the catalog sweep: a cached
`Тип(УникальныйИдентификатор)` died when an attribute's type loop released the same `Тип`).
The rule stays; its corollary is now explicit: **never hold a `Тип` or metadata object across
an inner scope that may receive the same identity** (`CatalogSchemas.Shape` checks types
inside the per-type scope and skips tracking a metadata object that is the caller's own).
Switching `ComRef` to `ReleaseComObject` (one decrement per owner) would make aliasing safe by
construction; not done — it changes this decision and every release path, so it waits for a
reason beyond this one case.

## D07 — Thread-affine sessions: SessionWorker

**Decision.** Each 1C session lives on one dedicated MTA thread. `Connect`, every call, and
the final release run on that thread; callers marshal work onto it and get CLR values back.
No 1C COM object leaves the session thread.

**Why.** It makes D06's "release on the creating thread" structurally guaranteed instead of a
convention. `ThreadingModel=Both` means no COM marshalling cost (T §1); the one extra thread
per session was measured: threads return to baseline after drain and stay flat across churn
cycles (P).

**Follow-up fix.** A cancelled `Execute` marks the session broken, because its work item may
still run and would otherwise fire under the next renter.

## D08 — Lazy, bounded pools

**Decision.** `BasePool` creates nothing until first `Rent`. Size is capped at
min(`PerBaseMaxSessions`, base `MaxConcurrency`). Idle sessions past `IdleTimeout` (default
5 min) are retired; `PerBaseMinWarm` defaults to 0. K is a ceiling on useful concurrency,
never a pre-create count.

**Evidence.** Warm reuse is dramatically faster than connect-per-op (C, session pool). 42
registered bases cost 35 MB and zero sessions; using one base created exactly one pool and
one session (P, `lazy`). Idle sweep returned a K=4 server pool from 313 MB to 101 MB and a
K=4 file pool from 931 MB to 92 MB (P).

**Follow-up fix.** Disposing a session joins its thread, so it happens outside the pool lock.

## D09 — Connector PoolCapacity stays 0

**Decision.** Do not enable `V83.ComConnector.PoolCapacity` / `PoolTimeout`.
`PoolOptions.ConnectorPoolCapacity` exists but defaults to 0.

**Evidence.** Defaults are 0 and writable. With `PoolCapacity=4`, reconnect drops from
~1 s (server) / ~1.7 s (file) to 0 ms — but releasing four server sessions left the process
at 284 MB instead of dropping to 73 MB (P). It duplicates our warm pool and removes the
ability to give memory back.

## D10 — Global count budget + working-set budget

**Decision.** `SessionManager` enforces two ceilings per host: `GlobalMaxSessions` (default 8)
and `MaxWorkingSetMb` (default 1200). When either would be crossed it evicts the least
recently used idle session anywhere in the host; if none can be evicted, the renter waits
(up to `RentTimeout`) instead of failing. The first session for a base is always allowed.

**Evidence.** A server session costs ~50 MB and a file session ~210 MB (P), so a count-only
budget of 8 spans 0.4–1.7 GB. With `--maxws 400`, four threads on a file base shared one
session and completed 160 reads with zero failures at 308 MB (P).

## D11 — File-base default concurrency 2

**Decision.** `OneCBase.MaxConcurrency` is 2 for file bases, 4 for server bases.
`MaxConcurrencyOverride` raises it per base.

**Evidence.** File reads scaled to K=4 on throughput but are RAM-bound (C §B3); measured cost
is ~210 MB per file session, so K=4 is 0.9 GB for one base (P). File writes already should
stay at K=2 (C §B2).

## D12 — Per-operation concurrency limits for writes

**Decision.** `WriteGates`, per (base, operation): server create 4, file create 2, update 2,
mark-for-deletion 2, post 1, direct delete 1. Gates are taken before renting a session, so a
queued write never holds a session.

**Evidence.** C, revised recommendations: DELETE ran at 0.7–2.5 op/s with 9.1 s max,
~10× worse than create; mixed-type posting at K=4 failed 6/20 with p95 22 s.

**Status.** Implemented in 2.1 (`src/OneC.Host/WriteGates.cs`), unit-tested.

## D18 — The host only modifies documents it created

**Decision.** `WriteService` stamps every document it creates with a Комментарий starting
with its prefix (`AIBA_…`, canonical `AIBA_<KIND>_<id>`), and update / post /
mark-for-deletion / delete refuse any document whose comment does not start with that
prefix. The check runs on the session thread against the live object, before any write.

**Why.** The connector must never rewrite an accountant's own documents. This was a test
safety rule in research; it is a production rule now.

**Evidence.** `WriteLiveTests.RefusesToTouchADocumentAibaDidNotCreate` — a real KAN document
is refused for update, post, delete and mark with a Host-layer error.

## D19 — Writes clone an existing posted document

**Decision.** `CreateByClone` finds the newest posted document of the type, `Скопировать()`s
it, sets Дата / Комментарий / scalar fields, and writes. Only CLR scalars can be set; setting
references (Контрагент, Склад…) waits for a lookup layer in subsystem migration.

**Why.** It produces a valid document in any configuration without re-implementing every
mandatory attribute. Proven in research and again in 2.1 on both bases.

**Limit.** Not a production document-construction strategy on its own — real writes need
field mapping from the cloud payload. That belongs to migration block 5.7.

## D13 — No DISPID caching

**Decision.** `Dispatch` resolves the DISPID per call with `GetIDsOfNames`. There is no
cache.

**Evidence.** `probe-dispid`: the same name maps to different DISPIDs on different 1C types
(`Вставить` → 3 on Массив, 2 on Структура, 4 on ТаблицаЗначений). 1C objects carry no type
information to key a cache on. A process-wide cache would silently call the wrong member.
Russian and English names do resolve to the same DISPID on the same object (I §3), so name
language is not an issue.

## D14 — Structured errors: OneCException with a layer taken from bstrSource

**Decision.** One exception type for the 1C boundary. `Layer` comes from
`EXCEPINFO.bstrSource`: `V83.COMConnector.*` → Connector, `1C:Enterprise *` → Runtime, no
EXCEPINFO → Dispatch, our side → Host. `IsRetryable` from HRESULT first; message text only
for lock/timeout wording, contained in `Retry`. `IsSessionFatal` / `IsHostFatal` from
HRESULT.

**Evidence.** Every field was shown populatable (I §6). Runtime errors carry `wCode=1001`,
`scode=0`; connector errors `wCode=0`, `scode=E_FAIL`. Live tests assert both shapes.

**Known limit.** 1C gives only the top line for posting failures (`Failed to post: "…"!`);
`IsHostFatal` for `TYPE_E_CANTLOADLIBRARY` is carried over from research, not reproduced.

## D15 — Reads are parameterised and identifier-whitelisted

**Decision.** `ReadService` puts table and field names into query text only after
`ValidateIdentifier` (letters, digits, `.`, `_`); dates go in as query parameters
(`&From`, `&To`), never as literals. Transient COM values are released per row.

**Why.** Query text is 1C's injection surface; per-row scopes keep a large read from holding
thousands of live RCWs.

## D16 — Resource targets

**Decision.** 16 GB RAM is the supported minimum, 32 GB recommended for heavier clients. The
host budget defaults (D10) are sized for 16 GB with room for 1C, the UI and Windows.

**Why.** User requirement (2026-09-21). "16 GB does not mean AIBA may waste memory."

## D20 — One process-lifetime connector, never released

**Decision.** `ComActivator.SharedConnector()` creates the process's `V83.ComConnector` once
and never releases it. `SessionManager` uses it and does not dispose it. Managers can be
created and disposed freely; sessions are still released normally.

**Evidence.** Milestone 2.2: after one manager disposed its connector, a second manager's
first query died with `0xC0000005` in `IDispatch::Invoke`; the same phase in a fresh process
ran clean; with the shared connector the full four-phase run completed in one process. Same
family as research's `TYPE_E_CANTLOADLIBRARY` teardown landmine (T §5). The connector alone
costs ~5 MB.

**Consequence.** Replaces D06's "connector released on its creating thread" for the
connector only. A host that needs a clean comcntr must restart the process.

## D21 — Budget admission is serialised and reserves memory until connected

**Decision.** `TryTakeBudget` runs under one admission lock and adds the new session's
`EstimatedSessionMb` to a pending reservation, released when `Connect` finishes (success or
failure). The memory check is `working set + pending + estimate`.

**Evidence.** Before: concurrent renters each read the working set before any new session
had grown it, and a 600 MB ceiling let the host reach 753 MB with zero evictions. After:
peak 396 MB under the same scenario (P §2.2 C).

## D22 — Eviction never takes the requesting base's own idle session

**Decision.** Under budget pressure, `SessionManager` evicts the least recently used idle
session from any *other* base. The requesting base waits for its own idle session instead.

**Evidence.** Before: the file base evicted its own idle session to open a second one —
net zero sessions plus a ~2 s reconnect. After: the file base's two readers shared one
session (`Created = 1`, `Evicted = 0`). `MultiBaseTests.PressureEvictsTheQuietBaseNeverTheRequester`.

## D23 — Reads and writes share one pool per base (no reserved read lane, for now)

**Decision.** Keep one pool per base for reads and writes. Revisit when IPC defines
per-request latency targets.

**Evidence.** Four server writers at the pool cap: reader p50 1 ms, p95 2 ms, max 835 ms,
vs max 11 ms alone (P §2.2 D). Research D found shared vs split lanes a wash except read p95.
The tail is real but sub-second; a reserved read slot would cut it at the cost of one more
session per active base. That trade is for the IPC milestone, where request SLAs are set.

## D25 — Supervisor: separate process, never loads comcntr, owns host lifecycle

**Decision.** `OneC.Supervisor` turns `HostPlan` into one `OneC.Host serve` child per host
key. It references `OneC.Interop` only for `PlatformCatalog` (disk reads) and never calls
`ComActivator`. Each host gets its bases as the first stdin line — credentials never touch
disk — and exits when its stdin closes, so hosts cannot outlive the supervisor. The monitor:
restarts a dead host with exponential backoff (1 s … 60 s cap) and recycles a host that has
**zero sessions** and a working set above `RecycleIdleAboveMb` (default 400 MB). A host
holding warm sessions is never recycled.

**Evidence** (P §2.4). Supervisor 35 MB with 0 comcntr mapped; two versions from one plan,
each confirmed by 1C; killed host back in 2.6 s; recycle 145 → 34 MB; 0 orphans after
dispose. `SupervisorLiveTests` (5 tests).

**Why zero sessions, not "none in use".** An earlier version recycled any host with nothing
in flight, which would kill an active base's warm sessions every monitor pass — the churn
D24 exists to avoid. The retained residue D24 targets only matters once a host's bases have
all gone quiet.

**Not decided here.** The stdin/stdout line-JSON channel is a diagnostic stand-in; the real
host ↔ supervisor ↔ UI transport is milestone 3.

## D26 — File-base "sharing violation" on Connect is retryable

**Decision.** `Retry.IsRetryable` treats a Connector-layer "sharing violation" (and its
Russian form) as retryable; `BasePool` retries a retryable Connect up to 3 attempts with
250 ms × attempt backoff. Every other connector error still fails on the first attempt.

**Evidence.** Concurrent Connects to `bilim` hit `Database sharing violation
'D:\1C\bilim/1Cv8tmp.1CD'` 2 of 240 times; retrying the same Connect succeeds (P §2.4).

## D27 — Crashes: isolation first; what the evidence now says

**Decision.** Treat a host crash as an expected event: process isolation (D02) plus
supervisor restart (D25). No speculative locking.

**Evidence, updated 2026-09-23 from the Windows Application log** (events 1000/1026):
- The "Test Run Aborted" runs were **not** native crashes. The one on record is
  `e0434352` — an unhandled .NET exception (`OneCException 0x8002801D`) on a raw test thread
  in `PoolStopsAtThePerBaseCeiling`, which terminates the process. Test threads now capture
  exceptions; production timer callbacks (sweeper, supervisor monitor) now catch and log.
- The native crashes are `OneC.Host.exe` `c0000005` in **coreclr.dll at the same offset
  `0x2e4ff2`**, twice, both with `IDispatchRaw.Invoke` on the *connector's* IDispatch from
  `SessionWorker.Pump` — the IDispatch that depends on the registered type library, while
  something on this machine was changing that registration. D29 took that call path out.
- A third native crash (11:04, address `0x2703F9B7`, not coreclr) is unexplained.
  *(2026-09-24: explained — a null read in 1C's `rtrsrvc.dll` during process exit, also hit
  by the old oscript adapter; D37.)*
- 0 crashes in 690 targeted Connect/release overlap cycles (before D29).

**Status.** Plausible but unproven that D29 removed the main crash path. The original crash
condition was re-run after D29 with no crash (P §3, "Churn re-run after D29"). Still open: one
`0xC0000374` heap corruption inside 1C's ntdll path, seen once in the suite and also in the old
oscript adapter (MIGRATION_STATUS, known limits).

**Update 2026-09-24 — a crash path found and closed.** The suite aborted inside
`HostSurvivesABrokenBaseAndKeepsServingOthers` (a failing Connect to a missing file base) with
no Windows crash record. Reproduced with `OneC.Host badconnect --churn`: failing Connects on
one thread while other threads open and release good sessions → native crash (exit 139, stack
ending in `ConnectorApi.Connect`) in 1 of 3 runs; a failing Connect alone never crashed (900
tries). D29's first vtable declaration used `out object` with PreserveSig, so .NET marshalled
the result slot even when Connect failed. Declared as a zero-initialised `ref IntPtr`,
converted only on success: **0 crashes in 5 × 200 failing Connects with churn**. Same run
found a second transient file-base wording, "Error creating database file '…/1Cv8tmp.1CD'",
now retryable (D26).

## D28 — IPC: named pipes inside, HTTP at the edge

**Decision.** User decision (2026-09-23), from measured options. Supervisor ↔ each OneC.Host
over a Windows named pipe; one HTTP endpoint, on the supervisor only, for the WinUI app,
cloud relay and debugging tools. Hosts never open a network port.

**Evidence** (`research/ipc-transport/README.md`). Per process: pipe +5 MB idle / ~65 MB
loaded, 32 µs small round trip; Kestrel HTTP +16 MB idle / ~135 MB loaded, 213 µs; gRPC
+17 MB / ~165 MB, 314 µs. All far below a warm 1C read (~1 ms). Hosts multiply by 1C version,
the supervisor does not — so the heavier stack is paid once.

## D29 — Call the connector through its vtable; the host needs no registry at all

**Decision.** `ConnectorApi` calls `IV8COMConnector::Connect` (IID `ba4e52bd-…`, vtable slot
7) and `IV8COMConnector2` pool properties through the vtable, and reads failure text from
`IErrorInfo`. `Dispatch` is still used for everything past `Connect` (those objects have no
type library and implement IDispatch themselves).

**Evidence.** On 2026-09-23 the machine's whole comcntr registration disappeared mid-run
(CLSID, ProgID, TypeLib — not done by this rewrite; nothing here calls regsvr32). With it
gone: explicit-path activation still created the connector, but `GetIDsOfNames("Connect")`
failed `0x8002801D` TYPE_E_LIBNOTREGISTERED. Via the vtable, with the registration still
absent: 8.3.15 → kansler and 8.3.18 → bilim both connect and read; bad-credential errors keep
full text ("User identification failed Incorrect user name or password", Connector layer,
scode E_FAIL); the full suite passed 101/101 three times in a row. Layouts were read from the
typelib embedded in comcntr.dll with `LoadTypeLibEx(REGKIND_NONE)` (research/typelib-probe).

**Consequence.** A machine where some other tool unregisters or flips comcntr no longer
affects the host. This also answers the parked "reg-free with registration absent" question.

## D30 — Reads render references inside the query (ПРЕДСТАВЛЕНИЕ), GUIDs on request

**Decision.** `ReadService` selects every field twice — `f КАК v{i}, ПРЕДСТАВЛЕНИЕ(f) КАК t{i}`
— and uses the text column only when the value turns out to be a reference. `refs=guid`
skips the text columns and returns `XMLСтрока()` GUIDs; `refs=both` returns
`{ref, text}`. `OneCValue` never stringifies a reference client-side.

**Evidence** (milestone 4.0, `OneC.Host refbench`). The old path called the global `Строка()`
on the connection for every reference — that member **does not exist** there
(`DISP_E_UNKNOWNNAME`), so every call failed and fell back to `Номер`/`Наименование`: a
register's `Регистратор` came back as `00000000106` instead of `Отчет о розничных продажах
00000000106 dated 08.02.17 18:00:06`. Per row, 5 000 KAN rows: old 938–1 921 µs, query
ПРЕДСТАВЛЕНИЕ 90–322 µs, XMLСтрока GUID 22–27 µs, bare RCW floor 7–14 µs. A 100 000-row
register read went from 87.7 s to 31.0 s with correct text. `ПРЕДСТАВЛЕНИЕ()` is valid on
unlimited-length strings (unlike `МАКСИМУМ`). Guarded by
`LiveTests.ReferenceColumnsComeBackAsPresentationGuidOrBoth`.

**Note.** Presentation text is in the session's language — English on these bases
("dated"), because that is how the connection's interface language resolves. Russian
presentations need the session language set; not done yet.

## D31 — Desktop app: talks only to the edge; owns the base list; restarts the stack on change

**Decision** (engineering defaults, reversible). `src/OneC.Desktop` (WinUI 3, unpackaged,
self-contained x64) never loads 1C. It keeps the infobase list in
`%LOCALAPPDATA%\AIBA\Connector\bases.json` with passwords protected by DPAPI for the current
Windows user, starts `OneC.Supervisor run --bases-stdin --port 0` and hands it the bases (with
plain passwords) over stdin only, then reads port + token from the ready line. Any edit to
the list restarts the supervisor — simplest correct behaviour until 5.1 designs live
reconfiguration. All tables use one code-built control so header and rows cannot misalign.
UI language is English for now (product decision pending: RU/UZ).

## D32 — Connection lifecycle follows the old adapter's proven rules (milestone 5.1)

**Decision.** Ported from `connector/.../main.os`, behaviour and constants unchanged:
1. **File-base pre-check** (`:1935`): `1Cv8.1CD` must exist before COM is called; missing →
   Host error, category `path`, answered in milliseconds.
2. **Machine-wide file-connect queue** (`:2098`): the *same* lock file
   `%TEMP%\aiba-1c-connect.lock`, exclusive open, 90 s max wait then connect anyway — so old
   and new engines on one machine queue behind each other. Server bases never wait.
3. **Error categories** (`:1951`): `auth/license/path/version/permission/network/unknown`,
   RU + EN phrases, same order — on connection-layer errors only (the "not found → network"
   rule would mislabel query errors).
4. **Circuit breaker** (`:2065`): 3 failed Connects in a row → fail fast for 60 s → one trial.
   Fast failures keep the real category and are retryable (HTTP 503).
5. **Connection test with a metadata probe** (`:1998`): new `test` op / `GET /v1/bases/{b}/test`
   returns configuration name, synonym, version, platform version.
6. **Liveness** (`:882`, `:2782`): the old adapter probed on every request; the pool probes an
   idle session only if it sat idle longer than `ValidateIdleAfter` (10 s) and replaces a dead one.
7. **Old config import**: `%APPDATA%\aiba.uz\1c-adapter\config.json` → the app's DPAPI store,
   read-only, HTTP/cloud/OData skipped (COM only), same server/file mapping rule.

**Why the file queue matters here too.** This rewrite opened file sessions concurrently and
got the "…/1Cv8tmp.1CD" sharing/creation errors (D26) — the contention the old adapter had
already measured (~64 s vs ~1.7 s per connect) and fixed with this queue.

**Not ported.** HTTP/OData base types; the per-request probe (replaced by idle-age probing);
the old LRU session cap (replaced by the budget, D10).

## D33 — Sync reads keep the old adapter's row shape and value rules; the query does the work (milestones 5.2, 5.3)

**Decision.** Catalog reads (`catalog` op, `GET /v1/bases/{b}/catalogs/{name}[/{id}]`) return
rows in the old adapter's shape — `id, code, name, deletionMark, parent, isFolder, Владелец,
<attributes>, orgRef, tabularSections`, same key order — because the cloud backend and the
connector's projection hashes consume exactly that. Values follow the old
`ПреобразоватьЗначение` (main.os:2871): a reference becomes null when empty, else its
Наименование, trimmed Код, Номер, GUID, XML form; dates `yyyy-MM-ddTHH:mm:ss`, the empty date
`""`. This is a *different* consumer from D30: browse keeps ПРЕДСТАВЛЕНИЕ; sync keeps the old text
so the backend's stored rows do not all change on cut-over.

**How.** The old code paid one COM call per step per value (and a server round trip for each
dereference). Here the query selects `f`, `f.Наименование`, `f.Код`, `f.Номер` — only the ones
some type in the attribute's type set has, read from metadata once per base and catalog
(`CatalogSchemas`, 10 min TTL). A NULL dereference means empty, broken or another type; only
then is the raw value read and turned into a GUID with one `XMLСтрока` call. Three refinements,
each measured (P §5.2):
- single-type references carry the empty test in the first deref column
  (`ВЫБОР КОГДА f = ЗНАЧЕНИЕ(<type>.ПустаяСсылка) ТОГДА ЛОЖЬ ИНАЧЕ f.Наименование КОНЕЦ`);
- single-enum attributes select `f.Порядок` and take the value name from metadata;
- the row loop resolves column DISPIDs once per `Выборка` (`DispatchMemo` — per object, so it
  does not break D-rule "no DISPID cache across objects").
Per value: ~2 µs instead of ~24 µs. Attributes whose type set includes
`УникальныйИдентификатор` (a zero GUID is a value there) or more than 4 reference types (the
deref joins every table: 25 s for 20 rows) are rendered per value — and since 5.3 not by
reading the reference's fields over COM (that leaks: 1C caches every object it loads, P §5.3)
but by `RefBatch`: the page's references grouped by XML type, one `ГДЕ Ссылка В (&refs)` query
per type.

**Parity proof.** `LegacyCatalogOracle` is a literal port of the old JSON page (names selected
as-is, values read by column index and rendered step by step, tabular sections through
`ВЫБРАТЬ *`). Metadata walk shared with documents: `MetadataShapes`, cache `SchemaCache`.
`CatalogLiveTests.RowsMatchTheOldAdapterAlgorithm` and `OneC.Host catparity` (every
catalog of both configurations) compare the two byte for byte, key order included: **682 of
682 catalogs identical** (bilim 465, KAN 217; 2 555 rows, 880 tabular lines). The sweep found
two real bugs on the way (value storage rendering "" vs null; the D06 shared-identity crash).
The old adapter itself cannot run on this machine (its ProgID registration is gone — stop
condition), so the oracle stands in.

**Deliberate differences** from the old code, each a bug there:
1. Errors are errors. The old code caught everything and returned an empty `data` with a
   `total_count` — the "0 rows at total 550" class. A bad filter is a 422, an unknown catalog
   a 404, a bad cursor a 400; a tabular-section failure fails the page instead of silently
   dropping the sections.
2. Filter keys are validated identifiers bound to positional parameters (`&f0`); the old code
   pasted keys into the query text. Control words are matched exactly, not by substring.
3. Count-only (`limit=0`) with filters counts the filtered set; the old code ignored the filters.
4. Offset pages order by `Наименование, Ссылка` (stable) instead of `Наименование` alone.
5. By-id returns tabular sections, i.e. the same row the list returns. The old by-id row was
   narrower, and it replaces the stored row in the cloud.
6. `fields=-` (an empty projection) means base fields only, as the old route's own comment
   says it should (main.os:21775); the old list code actually read every attribute for it.

**Documents (milestone 5.3)** follow the same rules — `DocumentReadService`, row
`id, number, date, posted, deletionMark, <attributes>, orgRef, tabularSections` — and keep the
old route's two shapes on purpose: a list row carries only tabular sections that have rows; a
by-id / batch row carries every section, empty ones as `[]` (main.os:8413), because the
connector fingerprints each route's rows as they are. Kept as well: the date cursor
(`next_cursor_date` / `next_cursor_skip`), the count of the `[from, to)` window only, the
contract filters applied in memory, the timesheet day rule, the bank-document name alias.
Parity: `docparity`, **525 of 525 document types identical** (bilim 325, KAN 200; KAN alone
3 969 rows and 93 176 tabular lines through the batch route).

A list is read in two queries: a plain one picks the page's refs in order, a second renders
only those. In one query the rendered columns' LEFT JOINs made PostgreSQL sort the whole table
instead of walking the `Дата` index — 4.6 s → 0.7 s for a 20-row page of KAN sales.

Further deliberate differences for documents:
7. The old code's `ВЫБРАТЬ *` on tabular sections fails with «Ambiguous field …Ссылка» for
   АктСверкиВзаиморасчетов.ПоДаннымОрганизации and ВводНачальныхОстатков.РасчетыСКонтрагентами;
   it swallowed that and shipped those documents without the sections. Explicit columns work.
8. A date filter, `cursorDate`, `from` or `to` that does not parse is a 400. The old code
   filtered a bad `date` on TODAY and silently dropped a bad cursor or window bound.
9. By-id and batch accept any GUID case; the old code compared text and missed uppercase ids.

**Correction 2026-09-25 — found against the live old adapter.** Once the machine's comcntr
registration was back, the running old adapter (router :55899, same `main.os` stamp as the
`connector` release) was compared read-only with the new edge on KAN: 4 of 13 pages identical.
Two value rules were wrong in `LegacyValue.Scalar`, and the oracle sweeps above could not see
it because the oracle renders scalars through the same function:
- 1C's empty date arrives over COM as 0100-01-01 (the OLE date floor), not `DateTime.MinValue`;
  it was sent as `"0100-01-01T00:00:00"`, the old adapter sends `""`.
- 1C NULL (an attribute that does not apply to the row, e.g. on a catalog group) is `""` in the
  old adapter — its value chain ends in `XMLСтрока(Null)` (main.os:2953) — not `null`.
  Неопределено (VT_EMPTY) is still `null`, empty references are still `null`.
After the fix: 19 of 19 pages identical (catalogs, document lists, a document by id with its
tabular sections, information / accumulation / accounting register pages). Lesson: an oracle
that shares a helper with the code under test is not independent for that helper — keep one
live comparison against the real old adapter in the verification set whenever it can run.

## D34 — Register reads: the old rows and the old accounting window, stable paging everywhere (milestone 5.4)

**Decision.** `RegisterReadService` (`register` op, `GET /v1/bases/{b}/registers[/{kind}]/{name}`)
returns the old rows: every column of `ВЫБРАТЬ *` in its order, values by `LegacyValue`
(D33); accounting rows add `СчетДтКод`/`СчетКтКод` (query-side `.Код`), `recorderRef`,
`lineNo`, `orgRef` right after their columns, as before. The accounting read keeps the old
measured design unchanged: `.ДвиженияССубконто` with the period as a virtual-table parameter,
and a window sized by row count from the base table (main.os:18357; 592 s → 3.4 s on KAN).
Columns and their types come from the result of `ВЫБРАТЬ ПЕРВЫЕ 0 *` (cached per base).
Wide composite columns (Регистратор, Субконто) go through `RefBatch`.

**Found on the way.** The column probe on `.ДвиженияССубконто` *without* period parameters ran
for over 10 minutes on KAN: the virtual table builds the subconto join over all 3 M rows
before anything else. Probes use an empty window (`ДАТАВРЕМЯ(3999,12,31)` both ends).

**Deliberate differences** (each fixes an old defect):
1. Information and accumulation registers order by `Период, Регистратор, НомерСтроки` when
   they have a recorder. The old order was `Период` alone, so rows of one second had no
   defined order and page boundaries could lose or repeat rows (memory: "the durable fix is a
   tie-break … still not done").
2. Every register kind returns `nextCursorDate` / `nextCursorSkip` / `hasMore`; the old code
   returned them for accounting only, and the connector derived them itself for the rest.
3. `skipTotal` is honoured for every kind; the old information/accumulation reads counted the
   whole register on every page.
4. Errors are errors. The old reads put `{ "error": … }` into `data` as a row, with HTTP 200.
5. Accounting registers without the virtual table read the base table with the plain offset;
   the old fallback rungs mixed the window's intra-period skip with a WHERE that had no window.
6. `to` is exclusive for accounting reads too: the virtual table's upper bound is `to − 1 s`
   (inclusive bounds, whole seconds). The old code passed `to`, so rows of that exact second
   belonged to two neighbouring cold-read slices.

**Parity.** `regparity` / `RegisterLiveTests.RowsMatchTheOldAdapterAlgorithm`: accounting pages
identical row by row (same order); information/accumulation pages identical as sets, minus the
last `Период` of a full page (where the old order was undefined).

## D35 — Cold reads: balanced period slices on parallel sessions; no XDTO bulk path (milestone 5.5)

**Decision.** A cold read (first sync of a big register or document type) is split by
`SlicePlanner` into K period slices of about equal row count (base table grouped by day) and
the slices are walked concurrently, one pool session each, with the normal cursor reads and
an exclusive upper bound (`to`). Server bases only; file bases stay sequential (15× worse in
parallel, earlier research). The old adapter's bulk path (`Выгрузить` + `СериализаторXDTO`,
one COM crossing per page, `bulk=1`) is **not** ported.

**Evidence** (P §5.5, KAN `Хозрасчетный`, June 2025, 26 504 movements):
- K = 1 / 2 / 4 sessions: 593 / 1 072 / 1 737 rows/s (1.8× / 2.9×), the same 26 504 rows
  every time, slices balanced (6 868 / 6 812 / 6 558 / 6 266); +~80 MB private per session.
- Warm 1 000-row accounting page: `Выполнить` ~350 ms; this host's per-cell walk (with
  `RefBatch`) +~390 ms; `Выгрузить` + XDTO + parsing the XML in C# +~330 ms — before
  rendering references, which the XML carries only as type + GUID. ≤ 7% and 4 MB of XML per
  page. The old path won because oscript's per-cell work cost ~3.5 ms/row; here it is 0.39.

**Compatibility.** A client asking the old way (`bulk=1`) gets JSON rows; the old contract
already fell back to JSON whenever the bulk path failed (main.os:22205).

## D36 — Change feed: the supervisor reads the event-log files; the caller owns the cursor (milestone 5.6)

**Decision.** `OneC.EventLog` (no COM) reads a base's `1Cv8Log` — `1Cv8.lgf` dictionary +
`*.lgp` records, the connector's verified format (Rust `eventlog.rs`) — and the supervisor
serves it at `GET /v1/bases/{b}/changes?cursor=`, without a host or a 1C session. Pull, not
push: each call takes the last cursor (`lgfGuid|file|offset`) and returns the data changes
after it (`New/Update/Post/Unpost/Delete`, metadata, object GUID), the next cursor, `more`,
and `reset` when the log was recreated/truncated/rotated past the cursor (the caller must
resync). A first call starts at the tail. Reads are capped (8 MB). Server bases resolve through
the running `ragent` service and `1CV8Clst.lst` on this machine only (ported with the
connector's fail-closed host check). The connector's watcher/debounce/ack machinery is not
ported: its push-with-ack design lost events whenever an emit had no listener; a pull cursor
held by the caller cannot.

**Found: transaction status.** A data record's own letter is `U` for committed and
rolled-back writes alike. The outcome is on the transaction's marker record: its
`_$Transaction$_.Begin` carries `R` when rolled back, a `_$Transaction$_.Commit` record carries
`C`. The feed drops data records whose transaction ID was marked `R` earlier in the same read
(the marker precedes the data); a rollback split across two reads yields a harmless extra
change, never a missed one. The connector skipped data records lettered `R`, which never
occurred for a real rolled-back write here (bilim, 2026-09-24).

**Oracle.** 1C's own `ВыгрузитьЖурналРегистрации` over the same window (`OneC.Host logparity`,
`ChangeFeedLiveTests`): bilim 97/97 and KAN 32–36/32–36 data events identical, including a
test-owned document written, posted and deleted in the window (its GUID comes out New → Post →
Delete), and a write cancelled inside a transaction (1C: RolledBack; feed: nothing).

## D37 — A process that loaded 1C never exits normally; native crashes must be real crashes

**Found (2026-09-24).** Ten test hosts were left running after their runs, each burning one
core (machine at 83 % CPU) and one holding the file base bilim so that every new connection
to it hung for ~45 minutes. Each had one thread left, looping in 1C 8.3.15's bundled
ImageMagick 6.9.3 (`CORE_RL_magick_.dll`). Disassembly: `NTWindowsGenesis` does
`prev = SetUnhandledExceptionFilter(NTUncaughtException)`, and `NTUncaughtException` ends with
a tail jump to `prev`. 1C runs that genesis again when a base is opened after its last session
closed (idle timeout, then a new request; tests' short idle timeouts), so `prev` becomes the
filter itself — measured with a memory watcher on the saved pointer. From then on, any native
exception nobody handles spins forever instead of crashing. The exception that started the
loop in the test hosts: `0xC0000005` reading address 0 at `rtrsrvc.dll+0x5F9B7`, during process
exit (1C's own DLL detach). That address is D27's "unexplained" `0x2703F9B7`, and the Windows
log shows the old oscript adapter crashing at the same place: it is 1C's, not ours.

**Decision.**
1. `NativeProcess.CaptureCrashFilter()` before comcntr loads, `RestoreCrashFilter()` after
   every Connect: the process keeps the crash filter it had before 1C (coreclr's). A native
   crash on a 1C thread now ends the host (exit `0xC0000005`, supervisor restarts it) instead
   of a silent spinning thread. Probe `OneC.Host nativecrash`: before, the host lived on at
   101 % of a core; after, it exits in 4 s.
2. A host that loaded 1C leaves through `NativeProcess.Exit` (TerminateProcess) once its own
   cleanup is done — sessions are released by `SessionManager.Dispose` before that, so 1C sees
   the same orderly disconnect; only DLL detach code is skipped, which is where the crash
   lives. The old adapter was always ended by TerminateProcess anyway. Tests: the test host
   does the same at `ProcessExit` (module initializer).
3. The supervisor never trusts `Process.HasExited`: a process stuck in its exit already has an
   exit code, so `HasExited` is true, `Exited` never fires, the pipe stays open, and the old
   code skipped `Kill` for it. "Gone" is the process handle signalled; `StuckInExit` hosts are
   killed by the monitor and by `Stop` (Kill does finish them; only `Stop-Process`/`taskkill`
   refuse them, because of their own pre-checks).

**Not solved.** Why `rtrsrvc.dll` reads null at exit, and the heap corruption `0xC0000374` seen
once in a full suite (MIGRATION_STATUS). Both are inside 1C; D27's isolation still applies.

## D38 — Document writes: the old routes and markers, without the old write quirks (milestone 5.7)

**Decision (user, 2026-09-24).** Keep the old adapter's write routes, payloads and
`AIBA_<KIND>_<id>: <fullName>` markers so callers do not change, but do not port its
data-damaging behavior: no exchange-mode (`ОбменДанными.Загрузка`) posting, no catalog items
auto-created from a name-prefix search, never override a value the caller sent with autofill
(БезНДС, ВидОперации, …), idempotency respects the deletion mark, and a retry that already
succeeded answers success, not 422. Every behavioral difference from the old adapter is listed
here as it is implemented. A caller that depended on a dropped quirk gets an explicit error.

**Verification rule (user, 2026-09-24).** Write tests run only against the local copies on this
PC (bilim file base, the KAN restore), `AIBA_REWRITE_` marker, cleaned up. Never a client's base.

**Implemented (`WriteBody.cs`, `RefResolver.cs`, `DocumentWriter.cs`), difference by difference**
(quirk numbers from the adapter map, main.os @3ea6a81):

| old | now |
|---|---|
| unparseable body → empty map → 422 "Date missing" / PUT no-op 200 (Q14) | 400 before any COM call |
| any string with `-` at position 5 written as a date (Q12) | a string field gets text; dates, numbers, booleans parsed strictly by the field's type |
| name search = platform prefix match, first hit, any owner / deletion mark (Q2, Q16, Q20) | exact match, active, non-folder, owner-scoped; the strongest key given (ИНН, account number, code, document number) decides and a miss on it is a miss; two matches = `ambiguous_reference` |
| unresolved catalog ref → auto-created item (Q2, Q10, Q21–Q23), or raw string set (Q11) | `unresolved_reference`, document refused; create only on `СоздатьНовый`/`forceCreate` (or `allowCreate` for a bank account), with only the fields given, never nested |
| unresolved non-contract ref → WARN, field left empty, document written | every value that fails is an ERROR; the document is refused, nothing written |
| ChartOfAccountsRef had no id lookup; DocumentRef id unchecked, overridden by number (Q17, Q18) | id first and checked for existence for every kind |
| БезНДС / СуммаНДС / ВидОперации / rows / Комментарий overwritten (Q4) | a sent value is never changed; fill-empty only: ВидОперации of ПТУ/Реализация from its rows (Товары / Услуги / ТоварыУслуги), a bank document's accounts when the owner's ОсновнойБанковскийСчет or only active account gives a single answer |
| not ported | VAT from company history, accounts / subconto from registers and name similarity, default Склад / Подразделение, Заполнить(Основание), SF back-link re-post, waybill aliases, `_monthlyUpsert` (400) |
| `exchange=true`, and the forced exchange-mode post (Q1) | refused (400) |
| failed post → draft left, retried against a document found by number, 422 even on success (Q6–Q8) | one Записать; a failure writes nothing and returns 1C's own messages (`ПолучитьСообщенияПользователю`) |
| response id/posted from FindByNumber (Q9) | from the written object |
| idempotency ignored the deletion mark (Q5) | active documents only; the marker must be in Комментарий before the write (checked); same-marker creates serialised in the host |
| too-long strings cut by 1C, numbers rounded silently (Q13) | refused (`value_too_long`, `value_changed_by_1c`) |
| PUT: any document, tabular sections ignored, partial failures 200 (Q25) | AIBA documents only (D18); tabular sections 400; failures refuse; a posted document is changed and re-posted in one write |
| DELETE: 200 `success` even when not found (Q24) | 404 / 403; `?hard=true` deletes, default marks |
| no create ownership rule | Комментарий must start with the AIBA marker (D18) |

## D39 — Cloud sync is built against a local stub first (milestone 5.9)

**Superseded by D42/D48.** The engine described here was deleted on 2026-10-02 (D48).

**Decision (user, 2026-09-25).** The sync pipeline (poller, change detection, upload) is built
and verified against a local stub of backend/1c's `/entity/upload` contract. Nothing leaves
this PC; the real target (backend/1c or the aiba-next module) and its credentials are chosen
later. The stub implements the contract as the backend code has it (mapped from source, not
from memory) so the switch is a configuration change.

**Design, and how it differs from the connector's pipeline.** The sync runs in the supervisor
(the 5.9 `OneC.Sync`, removed 2026-10-02, D48; no COM), next to the change feed. The connector had no feed, so it gated on row
counts, kept per-table hash maps, and needed two consecutive full sweeps to believe a delete;
here the feed names every change (D36), so: a cold read once per table (resumable, progress
saved only after the backend accepted a page), then per pass the feed's events — changed
objects re-read by id and upserted, a posted/unposted/deleted document's register rows re-read
by recorder and reconciled (`reconcile-recorder` drops that recorder's rows no longer live),
deleted objects pruned (`prune-missing`), and a feed reset re-reads everything. The tail
cursor is taken before the cold read, so changes made during it are replayed, not lost. Rows
keep the connector's `__rowKey`/`__rowHash` and are written as JavaScript would write them, so
rows the connector already stored are not rewritten by a different number spelling. Not yet:
organisation partitions, chart of accounts, bases whose event log records no data.

## D40 — The rewrite stops at 1C: no bank integrations (plan 5.10)

**Decision (user, 2026-09-25).** Bank sync and other integrations are not part of this
rewrite; the cloud bank service and bank-connector keep them. Also: the local stub is enough
as the sync target for now (D39 stays open for the real target).

## D17 — The per-session-cycle creep is 1C's, not ours

**Decision.** Superseded in detail by D24; the conclusion stands: it is inside comcntr, it is
per session cycle not per operation, and threads/handles do not leak.

**Evidence.** Phase 1 `churn`: ~3 MB per cycle with 10 or 60 reads per cycle alike (P).

## D24 — Keep sessions warm; reclaim native memory by recycling the host process

**Decision.**
1. Warm sessions are kept, not recycled by operation count (`RecycleAfterOperations` stays 0).
2. Session churn is minimised: `IdleTimeout` stays at 5 minutes; do not lower it to "save
   memory" — every close/reopen cycle leaves memory behind.
3. The mechanism that returns comcntr's retained native memory is **ending the host
   process**. The supervisor (milestone 2.4) recycles a host that is idle (no session in
   use) when its working set is above a threshold, and replaces any host that crashes.
4. Idle retirement (D08) still matters — it returns most of a session's memory and frees the
   budget for other bases — but it is not a full reclaim after long churn.

**Evidence** (P §2.3). Warm sessions are flat: 300 server create+delete pairs +4 MB, 100 file
pairs +3 MB, 3 600 reads +8 MB. Churn is not: drained WS 78 → 285 MB over 120 server cycles
(still +0.96 MB/cycle), 82 → 542 MB over 90 file cycles (+2.1 MB/cycle). Holding one keeper
session flattens the file-base curve (second-half slope −0.48 MB/cycle) — the growth is tied
to the base being fully closed and reopened. One non-reproducible `0xC0000005` on the session
thread after ~65 file-base churn cycles.

**Scale check.** With a 5-minute idle timeout a base churns at most ~12 times an hour;
120 cycles is ~10 hours of the worst case. A threshold-based host recycle handles that.

**Not chosen.** `PerBaseMinWarm = 1` (keeper) would flatten file-base growth but costs
~210–460 MB per active file base permanently; revisit only if recycling proves disruptive.

## D41 — AIBA cloud account in the desktop app: login + link + legacy status only (2026-09-30)

**Decision.** User request ("point things to prod, I'll log in and connect bases"), contract
from `specs/2026-09-30-auth-and-cloud-link.md`. New `src/OneC.Cloud` (no UI):
1. Login exactly as the old Connector: phone + password form POST to `{api}/auth/login`
   (Production `api.aiba.group` by default; Development; a `cloud.json` "custom" env for the
   local stub, plain http only on loopback). Refresh on 401 only, single-flight, one retry;
   a refused refresh signs out. Both tokens DPAPI-protected in `session.json`; the password is
   never stored; the `/user/me` body (third-party OAuth tokens) is never kept. The user id sent
   to backend/1c is the JWT `sub` (what it compares). Sign-out is local, as the old app does.
2. Companies from `{api}/company/` (all pages). Linking an infobase: pick the company's
   existing 1C record (the old Connector's, preselected by name — keeps its data) or create
   one (`POST {1c}/onec`, 409 → reuse). Links live in `links.json` per (env, user, base).
3. Only the legacy status heartbeat (`PATCH /onec/connection/{id}` active/inactive every
   60 s, inactive on close), and only for records this app created.

**Not built, on purpose** (each needs the user): the connector WebSocket presence — it routes
the cloud's writes for that oneCId to this app, which cannot run cloud commands yet, and
announcing an existing record would pull a real client's write route away from their own
connector (spec §9 q2–q3); sync upload to prod — a local copy uploaded into a real company's
partition could overwrite or prune real data.

**Evidence.** `OneC.CloudStub` copies the prod rules and error codes; `CloudTests` 20/20
(phone forms, readable login errors, 429, refresh once, parallel calls share one refresh,
refused refresh signs out, session per env, no token/password/OAuth token in any file,
company paging, 409 duplicate, deleting records hidden, heartbeat only for created records).
UI driven end to end against the stub (2026-09-30): sign-in, wrong password, companies, link
dialog, record created, `active` after the 60 s beat, `inactive` on close. Nothing was sent to
a real AIBA server.

**Amended 2026-09-30 (user).** The link dialog became the old Connector's flow (Infobases = the
header company's records, "Add infobase" = `POST /onec`). The user asked how to delete a record
they had added, so **"Delete from AIBA"** was added as the old app has it (`DELETE
/onec/connection/{id}`; backend/1c then purges the record *and all its synced data* — v2
onec.py:171-201). It runs only from the user's click, after a confirmation that says it can't
be undone; never from code or tests against a real server (stub only). The Sync column shows
the cloud's own progress (`totalCount`, `percentage`, `lastError`) read-only — this app still
uploads nothing; the two "not built" items above stand.

## D42 — Sync engine: architecture approved, developer decisions (2026-09-30)

**Decision.** `SYNC_ENGINE_ARCHITECTURE.md` is approved as the sync architecture; it replaces
D39's stub-first engine (the milestone 5.9 `OneC.Sync`, deleted 2026-10-02, D48) rather than
patching it. Implementation follows `SYNC_IMPLEMENTATION_PLAN.md` blocks S0–S15 in order. (Built
under the working name "Sync Engine v2"; since D48 it is simply "Sync".) Developer decisions:

- **D-1** No old + new Connector production sync against the same base / `oneCId` at the
  same time. Default refuse; a developer override exists for controlled testing only.
- **D-2** First real backend testing is the Python backend on dev/staging only. No
  production sync until S15 is green and the developer explicitly approves it.
- **D-3** Tables whose canonical row identity changes may be rebuilt at cut-over, per table,
  each with explicit confirmation.
- **D-4** Multi-organisation routing (S10) is required before production release. A
  single-org pilot may be tested earlier.
- **D-5** Python v2 target first. Python v3 is approved as a later, separate backend block
  once the new sync engine is proven on the v2 target. No Rust target now.
- **D-6** No hard-coded global refresh interval for independent information registers:
  configurable per table, defaults chosen from S0/S9 measurements (5 min is only the
  initial large-table candidate).
- **D-7** Chart of accounts: keep. Stock snapshot and data coverage: keep only if an active
  consumer is proven; never ported only for legacy parity.
- **D-8** Drop the accounting-register night-only lane. Incremental accounting movements are
  event-driven through `SyncRecorder`; cold snapshot work stays under scheduler budgets.
  ЧекККМ manual-only stays only if it is a genuine product policy, not a performance
  workaround.
- **D-9** The unauthenticated `backend/1c` routes (audit B-3) are recorded as security bugs to
  report to the backend owner. No production backend change in this project unless
  separately approved.

**Documentation corrections made with the approval.** (1) On the Python v2 target a
sent-vs-reported row mismatch is a useful signal, but a matching total is **not** proof that
every row was stored — the audit showed duplicate-key errors swallowed while inserts are
over-reported. Recorded as a known v2 limitation (§18, K6). (2) The §15 worst-case example
now respects `syncSessionsGlobal` = 6: 3 active bases × 3 server sessions request 9, the
global cap admits 6. Budgets themselves unchanged.

**Hard limits for all S-blocks.** No upload to production, no production backend change, no
Rust target, no commit or push without the developer's word for that action.

## D43 — Sync engine build notes, S0–S6 (2026-09-30)

Engineering choices made while building (reversible, within D42's architecture):

- **Sync-only host extras are opt-in** (`syncKeys`, `afterLine`, `afterKey`, `withVersion`;
  new ops `versions`, `chart`). The old adapter's rows (D33/D34) stay byte-identical; parity tests
  unchanged. Chart rows are the old `/api/charts` rows — 60/60 identical to the running old adapter.
- **An object's `ВерсияДанных` comes from the same query as its row** (`withVersion`), not from a
  later read: a later read could store a version newer than the row sent, and the verify pass would
  then miss that change. It becomes the v3 `sourceVersion` too (8 bytes, big-endian, grows with
  every write — S0).
- **Verify pass and register refresh need no ordering**: `seen_run` stamps instead of a sorted
  merge, because 1C orders refs by its own bytes, not the GUID text.
- **Work items carry a generation**: a merge into an item that is running bumps it; completion or
  dead-lettering then releases the item instead of deleting it — a delete that arrives while a
  recorder sync runs is never lost.
- **Chart of accounts is keyed by `Код`**; old Connector chart rows had no `__rowKey` (its
  `RowIdentity` looked for `code`, the rows carry `Код`), so the chart joins the D-3 rebuild list.
- **The new engine was built as `src/OneC.SyncV2`** (namespace `OneC.SyncV2`): a namespace
  `OneC.SyncEngine` would have shadowed the old engine's `OneC.Sync.SyncEngine` class everywhere
  under `OneC.*`. Since D48 the old engine is gone and the project is `src/OneC.Sync`.
- **Snapshot readers only read**: mapping runs in its own stage so a 1C session never waits on JSON
  work (with mapping on the reader, K=1 catalog throughput was 18–37 % below plain pipe reading;
  after the split it matched it, 2 173 vs 2 152 rows/s). What remains between the pipe and the
  in-process walk (~2 200 vs 3 163 rows/s on ДоговорыКонтрагентов) is the host → supervisor hop
  itself (JSON over the pipe, parsed, re-serialised), which the old `sync` mode pays as well.

## D44 — Sync engine build notes, S7–S15 (2026-09-30)

Found by the S12–S15 tests, fixed in the engine (each with a test that failed first):

- **A restarted engine drains its feed once at start.** The stat poller only sees growth from its
  own first look on, so a restart left the stored cursor far behind the log until the log grew
  again (S15 kill test: cursor 51 KB behind, engine "idle"). Cost: one stat and a zero-byte read.
- **Leases are released at engine start** (one engine owns a sync.db, so any lease then belongs to
  a dead process): after a kill, items were locked for their 5-minute lease; convergence 195–266 s
  → 9 s in the kill test.
- **An item due now answers `DateTimeOffset.MinValue`, not "now"** — "now" was read after the
  scheduler's tick time, so a retried dead letter was never due.
- **Outages wait in the queue, not in memory.** The uploader retries a blip 3 times (1 s, 2 s);
  the executor stops a run after two rounds that only failed, so one base does not hold a slot
  while the backend is down (S15: 31 s per item before).
- **A log reset during a first copy goes to Recovery and then back to Snapshot** for the tables
  not copied yet — the verify pass follows catalogs and documents, not registers. The next mode
  is committed together with the adopted cursor (no moment of a wrong "Incremental").
- **A delete is always sent**, even for an object the engine has no record of sending. A shortcut
  that skipped "never sent" objects (1 282 create-and-delete pairs in KAN's September log) was
  wrong: the 50-kill test found an upload that landed while the process died before the version
  was stored, and the later delete skipped it — a stale document in the cloud. Instead the v2
  target reads backend/1c's "nothing stored … refusing to prune" as "already gone".
- **The stub emulates v2's real prune cap**: `max(1, int(stored × 0.05))` (backend/1c
  `prune_missing_rows`), so one delete is always allowed; the old floor made single deletes look
  refused.

backend/1c v2 facts that shape the Python target (read-only look at `backend/1c`, nothing changed there):

- every `InformationRegister_*` is a movement table (`onec_scope.py`), independent ones too; the
  router follows the backend, org-less independent rows go to the shared partition, counted;
- `totalSkipped = totalItems − totalInserted`, so the reported total always "matches" — confirmed
  by the contract test (2 reported, 1 stored for a duplicate key);
- no per-table purge for a user token and `/refids` lists ids only: a D-3 rebuild of a register
  table needs a backend purge (today its fleet-resync runbook); the engine refuses such a rebuild
  on v2 instead of leaving old-keyed rows next to new ones;
- `connection_state` ≠ `offline` = a connector socket serves the base → D-1 presence;
- **security (D-9 list):** `POST /api/v2/onec/connection/rebuild` has no auth dependency and,
  without `oneCId`, deletes every connection's cached metrics and counts.

## D45 — Live tests that open a second SessionManager run in a child process; the release gate refuses hidden skips (2026-10-01)

**Context.** The full Release suite (414 tests) aborted in 2 of 4 clean runs: the test host itself
died with `0xC0000374` (heap corruption) at ntdll+`0x117eb5` — the known 1C-internal crash (the
old oscript adapter hits it at the same offset; MIGRATION_STATUS known limits). It is only ever
seen in processes that open a **second** SessionManager next to the fixture's — a process
arrangement production never has (one host, one manager) — and its rate grew with the suite (1 in
~12 runs at 252 tests). It could not be reproduced outside the test runner (sequential managers
with forced finalisers, concurrent eviction, two concurrent managers: no mid-run crash).

**Decision.** The 6 live tests that build their own SessionManager (`MultiBaseTests` ×4,
`ConnectionLifecycleLiveTests` ×2) run as scenarios of `tests/OneCLiveChild`, one process each
(`LiveChild.Run`): a native crash fails that one test with its exit code instead of destroying the
whole run. The harness reads output asynchronously (a child stuck in 1C's exit cannot hang the test),
kills the tree at a 4-minute limit, passes the base list only through the inherited
`ONEC_TEST_BASES` path (never the command line), and the child ends through `NativeProcess.Exit`;
`LiveChildTests` prove pass / reported failure / native crash / hang-killed and that no child
survives. **Only** these 6 are isolated: every other live test uses the one fixture manager, like
production. `PressureEvicts…` now checks its rule (quiet base evicted, no self-eviction, no errors,
file sessions ≤ the cap of 2) — the exact count of 1 depended on the process working set.

**Hidden skips.** Tests whose environment is missing return early and count as passed (the
developer-run convention). In the release gate (`AIBA_TEST_GATE=1`) that is refused: the live
fixture throws without a base list / server base / file base, and the data- or backend-dependent
early returns go through `Gate.Skip` (13 places: the three Python-target tests, schema / register /
install checks, and four loops that could end having compared nothing). 2026-10-01: the two Python-target tests had "passed" in a
414/414 run without a backend.

## D46 — Sync against backend/1c's real semantics (2026-10-01 review of the Python target)

Read from `origin/development` (`ed32c71`), proved on the isolated local backend running that code:

- **Every target call stays in the partition it names (`scope=self`).** backend/1c's
  `scope=connection` widens reconcile and prune to every partition of the base, keeping only the
  keys sent. The engine reconciles each partition with that partition's live keys and always
  touches the shared one — so on a multi-organisation base every post/repost deleted the movements
  it had just uploaded to the organisation's partition (reproduced:
  `AReconcileOrPruneOfTheSharedPartitionLeavesAnOrganisationsRowsAlone` failed, then passed).
  Because calls no longer widen, an object whose partition history is unknown is deleted /
  reconciled in **every** partition (`IPartitioner.All`), and a multi-organisation snapshot records
  the partition of every document and recorder (`object_partitions`).
- **Table names are the backend's.** Two registers carry `_RecordType`
  (`AccountingRegister_Хозрасчетный_RecordType`, `AccumulationRegister_СебестоимостьПродажи_RecordType`
  — backend/1c PROVIDER_MAPPINGS, connector config.ts), others do not (`BackendTableNames`); the
  1C name to read stays plain. Movement classification follows the backend's rule by family
  (documents and every register are movement tables), overriding the config.
- **`sync-tables` is `[{table, reports}]` or `null`** (nothing stored yet ≠ "no table allowed").
- A 400 "not found" (also a failed Mongo lookup in `get_onec_with_ownership`) is retried, never a
  dead letter; a 409 "being deleted" from one **binding** is retried (bindings are re-read), only
  the connection itself pauses the base; one row over the edge's size limit is a dead letter
  instead of a retry forever.
- Known, not solved client-side: v2 over-reports inserts when it swallows a duplicate key (the
  reported total always "matches"); `/counts` is the backend's counter, not a read-back — S12 proof
  of storage is reading every row back (`sync-verify`) or, on the isolated instance, counting in Mongo.

## D47 — S12 shared-dev guards (2026-10-01)

S12 runs only against `aiba-1c-dev.aiba.uz` (`DevBackend.Root`; `*.aiba.group` refused in code),
with the token of the app's Development session (`CloudClient` refresh on 401; nothing writes a
token). The engine refuses to start unless the record's name **and** odataName start with
`SYNC-TEST` (the odataName is the old Connector's key to a local base, so no old Connector picks
it up) and its `connection_state` is `offline`; `allowWithOldConnector` and table rebuilds are
refused on dev; one base, one record per run. Failure tests inject faults locally
(`HttpFaults`: 503, dropped connection, bad token → the backend's own 401, 400 on the next upload;
crash after upload before local completion), armed only with `faults: true` on a non-stub target.
Runbook: `DEV_SYNC_TEST_RUNBOOK.md`.

## D48 — One canonical Sync engine; "Sync v2" naming retired (2026-10-02)

**Decision.** The new Connector has one canonical Sync engine. It was built as "Sync Engine v2"
(D42) beside the milestone 5.9 engine (D39) only to keep the two apart. The 5.9 engine is
deleted (recoverable from git commit `f81489e`): the project `src/OneC.Sync` (`SyncEngine`,
`SyncScheduler`, `StubBackend`, `SyncTable`, `RowIdentity`, `UploadTarget`, `IOneCSource`),
`src/OneC.Supervisor/SyncMode.cs` (the `OneC.Supervisor sync --tables …` CLI) and
`SupervisorSource.cs`, `tests/OneC.Tests/SyncTests.cs`, the old `run --sync-config` wiring and its
`GET /v1/sync` status route. D39 is superseded by D42. The new engine takes the plain names:

| Old | New |
|---|---|
| project / namespaces `src/OneC.SyncV2`, `OneC.SyncV2.*` | `src/OneC.Sync`, `OneC.Sync.*` |
| Supervisor `Sync2Mode` / `Sync2Bench` / `Sync2Dev` / `Sync2Verify`, `EdgeServer.Sync2` | `SyncMode` / `SyncBench` / `SyncDev` / `SyncVerify`, `EdgeServer.Sync` |
| CLI `run --sync2-config`, `sync2-snapshot`, `sync2-dev`, `sync2-verify --sync2-config` | `run --sync-config`, `sync-snapshot`, `sync-dev`, `sync-verify --sync-config` |
| edge routes `/v1/sync2/*` | `/v1/sync/*` |
| desktop config file `sync2.json` | `sync.json` |
| `ui.json` key `syncV2Preview`, `App.SyncV2Preview` | `syncPreview`, `App.SyncPreview` |
| `EdgeClient.Sync2Status` / `Sync2Tables` / … | `SyncStatus` / `SyncTables` / … |
| UI text "Sync engine v2" | "Sync" |
| tests `SyncV2…Tests` | `Sync…Tests` |
| env vars `AIBA_SYNCV2_BACKEND` / `AIBA_SYNCV2_SECRETS` | `AIBA_SYNC_BACKEND` / `AIBA_SYNC_SECRETS` |
| dev test-record prefix `SYNCV2-TEST` | `SYNC-TEST` (no dev record was ever created with the old prefix) |
| local test Mongo db `aiba_1c_syncv2_test` | `aiba_1c_sync_test` |
| `research/sync-v2-spikes`, `measurements/sync-v2-s0`, `measurements/sync-v2-s12-dev` | `research/sync-spikes`, `measurements/sync-s0`, `measurements/sync-s12-dev` |
| `SYNC_V2_ARCHITECTURE.md`, `SYNC_V2_IMPLEMENTATION_PLAN.md` | `SYNC_ENGINE_ARCHITECTURE.md`, `SYNC_IMPLEMENTATION_PLAN.md` |

**Compatibility.** `ui.json` `syncV2Preview` is read once and written back as `syncPreview`.
`sync2.json` is deleted on the next start (the config file is rewritten every start). No CLI alias
for `--sync2-config`: nothing outside the repo used it.

**Behaviour unchanged.** Pure rename and removal of dead code. "v2" remains only for the Python
backend protocol (`/api/v2/...`, the Python v2 target, `StubMode.V2`).

## D49 — Live tests that write 1C next to OneC.Host processes also run in a child (2026-10-02)

**Decision.** D45's child-process isolation is widened from "opens a second SessionManager" to
also "writes 1C through a SessionManager while OneC.Host processes read the same base". Today that
is `SyncLiveTests.ATestDocumentsWholeLifeReachesTheStubExactly` and
`…TheEngineRunsInTheSupervisorAndIsControlledThroughTheEdge` (`OneCLiveChild` scenarios
`sync-lifecycle`, `sync-edge`; steps and checks unchanged). Their test documents carry a run tag
(`AIBA_REWRITE_S8_<tag>`, `AIBA_REWRITE_S13_<tag>`); when such a child fails or dies, a second child
(`cleanup-owned`) deletes exactly that run's documents and refuses any other prefix. The harness
waits for the OneC.Host processes a child's Supervisor started (they end when its pipes close) and
never kills them; a hung child is killed alone, not with its process tree (AGENT.md: never kill a
stalled 1C process). The other live tests stay in the suite's process — they read 1C, or write it
with no OneC.Host on the same base, and have not crashed it.

**Evidence.** After the D48 rename the suite's own process died of `0xC0000374` (ntdll+0x117eb5)
three runs out of four, inside exactly these two tests (runs 3 and 4 identified with
`--blame-crash`). Moved to children: 5 rounds of the child tests had one `sync-lifecycle` crash —
the one test failed, the run went on, the fallback cleanup removed its document; 10 more
`sync-lifecycle` runs were clean. Then two consecutive full gate runs 417/417 (MIGRATION_STATUS).

**Still open.** The crash is inside 1C and not reproduced on demand (~1 in 15 lifecycle runs).
A native dump needs WER LocalDumps (machine-wide) or a debugger install — the developer's call.
Production is not affected the same way: there, 1C runs only in OneC.Host processes, which the
Supervisor restarts.

`quiet-base` (MultiBaseTests) checks the rule — the quiet base's idle session retires within
30 s, the busy base never loses its own, caps and budget hold, no read errors — instead of one
count taken 4.5 s after a clock that included KAN's cold Connect.

## D50 — Sync always runs; no Settings switch (2026-10-03)

**Decision (user, 2026-10-03: "that new way of sync should be a default thing, not you can turn on
in settings").** The desktop app starts the sync engine for every connected base on every start.
The Settings → Preview → Sync switch, `App.SyncPreview` and the `ui.json` keys `syncPreview` /
`syncV2Preview` are gone (an old `ui.json` keeps the key; nothing reads it). The base screen no
longer has a "Sync is off" state.

**Unchanged.** The target is still the local test target (`target: "stub"` in `sync.json`):
nothing is uploaded to AIBA until the developer's go (D-2). The base screen says so: "For now sync
copies to a test target on this computer. Nothing is sent to AIBA yet." Pause per base stays.

**Verified.** Fresh data folder with no `ui.json`, bilim imported: the app wrote `sync.json`, the
engine reached "Up to date" (5 of 5 tables) with no setting; Settings shows only Browse 1C data
(`measurements/shots/2026-10-03/`).

## D51 — Roadmap: Sync and writes first, Rust is the target backend, control plane parked (2026-10-07)

**Decision (developer, 2026-10-07).** Order: normal Sync right → normal read/write/post right →
Rust onec backend (`next-modules/onec`) as the backend the Connector is built for → prove Rust
against 1C on the test bases → Python deprecation → only then Sync Table Manifest, modules,
adaptive policy, presence/fleet, remote explorer, remote diagnostics, maintenance jobs.
`CONTROL_PLANE_DESIGN.md` is PARKED; none of P-1 … P-12 is approved. `cloud-os` is not part of the
future architecture (historical caller evidence only).

**How Rust is reached.** A new API `/api/sync/v1` in the Rust module (`RUST_SYNC_CONTRACT.md`), not
the Python-shaped routes. It writes into the existing `onec.entity_data` (the Connector's partition =
the Rust `onec_id`), so the existing readers keep working. Per-row outcomes, idempotent batch ids,
a source-version guard, one atomic multi-partition recorder call (`READ SCOPE == DELETE SCOPE`),
explicit deletes without count caps, a confirmed table purge, exact counts, a verification read,
transactional coverage, a server-side organisation guard. Connector: `RustSyncTarget`; the Python
target stays as a temporary compatibility/reference target; `RecorderSync` became one call for all
partitions.

**Rule.** Rust must match 1C. Where Python disagrees with 1C, Rust follows 1C and the difference is
recorded as a Python bug. Local only (loopback Rust, own Postgres cluster) until the R7 security
items (JWT company access, tenant binding) are closed and the developer approves.

## D52 — Rust backend: hardened access, pulled write commands, one backend per base (2026-10-08)

**R7 (built).** The Rust sync API decides access the way aiba-next does: the JWT names this tenant, the
user reaches only the companies `user_company_ids` gives them (tenant admins all), per connection and per
partition; anything not theirs answers like something that does not exist; auth failures are one flat 401;
"could not check" is 503, never "denied". Service secret compared in constant time everywhere.

**R9 (built).** Normal writes travel as durable commands stored on the Rust module and PULLED by the
Supervisor (D41 stays: the Connector opens nothing inbound). Kinds are exactly the host's write operations
(document create/update/post/unpost/mark-deleted, catalog create / compare-and-set); everything else is
refused before it is stored. The result never writes `entity_data`: the change comes back through Sync, so
the cloud only ever holds what 1C holds. Pull is a v1 transport choice, not the parked P-1; the command table
and states fit a push channel later. Catalog writes follow D18: only catalogs that have a Комментарий, only
items AIBA created. **Open product decision:** writes to objects AIBA did not create (posting users' drafts,
updating customer catalog items) — refused today.

**R10 (built).** One backend per base, recorded beside the sync state; another backend only on an explicit
switch; each backend keeps its own sync state, so a switch copies in full and a rollback catches up from its
own cursor. Every activation also sends the final data coverage of a copied table that never had one, so a
base copied before coverage existed never reads as "whole history". Production stays closed until the
developer approves (D-2).

## D53 — Write ownership is per operation; pulled commands are a temporary transport (2026-10-08)

**Decision (developer, 2026-10-08).** No blanket "AIBA-created objects only" rule (replaces D18's blanket
refusal):

| Operation | Rule |
|---|---|
| create document | AIBA idempotency marker required (unchanged) |
| post existing document | allowed on customer-created documents, by exact type + ref |
| unpost existing document | allowed by exact type + ref; a separate command kind (`document.unpost`), so it can be authorized apart as destructive |
| update existing document | typed update contract only (header fields, no tabular sections, no arbitrary mutation); an AIBA document as before, a customer document only by compare-and-set (`expected` field values and/or `expectedVersion` = ВерсияДанных); its Комментарий can never take the AIBA marker, an AIBA document's never loses it |
| catalog compare-and-set update | allowed on customer-created items (core use case), exact ref, `expected` old values REQUIRED; a difference refuses without writing |
| catalog create | AIBA marker + idempotency (unchanged) |
| mark for deletion | AIBA-owned only, until a known normal workflow needs more |
| hard delete | not a backend operation (local edge test cleanup only) |
| `_postCreateMethod`, procedures, `exchange=true` | forbidden |

**Transport.** The Supervisor polling the Rust command table is the transport for THIS phase only, not the
final architecture. The command model — id, payload, status, result, idempotency key, lease, retry — does not
depend on polling; a future push channel only wakes the runner / delivers the same command rows. No WebSocket,
presence or control plane now. **Production stays closed.**

## D54 — Renames are followed by identity; 1C writes are created by the service only (2026-10-09)

**Reference names (release blocker, F-reference-presentation-staleness).** Rows keep the old adapter's
shape: a reference is its display name (D33 compatibility; sotuv, recon, match-index, payroll key on those
names). A catalog rename changes what other rows show without changing them in 1C, so the engine follows the
item's IDENTITY: it keeps a hash of each catalog item's shown name (name, else code); when it changes, the
Host asks 1C once which synced objects reference that GUID (`ReferrerSearch`: per table, only columns whose
type can hold the item, inside the table's window) and only those are re-read — documents as recorder items
(their movements follow), catalogs forced past the unchanged-version skip. No rescan of every document, no
backend scan, no row-shape change. Not covered (recorded): charts of accounts (refreshed whole), independent
registers (refreshed whole), accounting-register dimensions other than subconto, document→document references.
The stable-GUID option (`<Field>_Key` next to the name) stays the long-term direction once consumers move.

**Command creation (release blocker P-1b).** `POST …/commands` is SERVICE-only; a user token — any role,
tenant admin included — gets 403 `commands_service_only`. A user token proves the user may SEE a company
(`user_company_ids` counts a viewer grant too), not that they may write to its 1C; per-action permissions
(`avtoprovodka.edit`, `avtoprovodka.delete`, custom roles in the control DB) are resolved by aiba-next, which
then calls the module with the service secret. Leasing and reporting stay open to the Connector (it signs in
as a user) but only for the user's own partitions, and reporting needs the lease token. A single-tenant module
that does not know its tenant (`ONEC_TENANT_SLUG` / `TENANT_SLUG`) refuses user tokens. **Open decision:** is
`avtoprovodka.edit` the permission for create/update/post/catalog writes and `avtoprovodka.delete` the one for
unpost/markDeleted (the code precedent), or do unpost/markDeleted stay service-internal in v1?

## D55 — A base that stops answering is isolated; healthy bases keep working (2026-12-03)

**Problem.** One host process serves every base of a platform (KAN, Kanstik, signum share 8.3.15). A 1C COM call
cannot be interrupted. Before D55 a call that outlived its caller was dropped from the pool and its budget slot
returned at once, so each retry opened a replacement session that hung the same way, until the base had eaten
the host's session budget and memory and its neighbours starved. `Dispose` also freed the session's queue after a
30 s join timeout while the thread was still inside 1C, which could crash the host when 1C finally returned.

**Rules (OneC.Sessions, BasePool).**
- A call whose caller gave up while it was inside 1C is *hung*: out of the pool, but it keeps its budget slot
  until its thread really ends. Its queue and handles are freed only by the last of {Dispose, thread exit}.
- The base is `unavailable` when hung calls reach `HungLimit = max(1, MaxSessions / 2)`, or when a Connect has
  outlived `ConnectWait` (120 s) while the base has no working session. Renters then fail at once with
  `ErrorCategory.Unresponsive`, retryable, nothing started (HTTP 503). No replacement session is opened. A slow
  extra Connect on a base that still has a session only degrades it: renters wait for that session. Live, eco
  had been dropped from the lease that way while its one session was idle.
- A Connect that outlives `ConnectWait` goes on in the background. If it succeeds, the session joins the pool and
  goes to the oldest waiter; if it fails, the budget slot comes back and the failure counts for the breaker.
- A cold base's first Connect, and any Connect already running longer than `SlowConnect` (10 s), is waited for,
  not doubled. Two Connects to the same file base compete for the same disk and licence and each takes as long.
  The check and the claim happen under one lock. A renter that waited `RentTimeout` for another renter's Connect
  gets a retryable `Unresponsive` refusal, not a 500.
- A base whose last Connect took longer than `SlowConnect` keeps its newest idle session for
  `SlowBaseIdleTimeout` (60 min) instead of `IdleTimeout` (5 min). Memory pressure can still evict it.
- Health per base is `healthy | degraded | unavailable` with a reason. `degraded` = hung calls, a Connect running
  longer than `SlowConnect`, or connect failures below the breaker. `unavailable` = breaker open, or the limits
  above. `/v1/bases` and the pool stats carry `state`, `reason`, `hung`, `connectingMs`, `lastConnectMs`.

**Supervisor.**
- Isolation: a base `unavailable` because of hung calls for `HungIsolateAfter` (2 min) is isolated. The other bases
  move to a fresh host process, the sick base gets its own host (`<platform>_iso_<base>`), then the old
  host is stopped once it has no request in flight (two phases and the caps: see the follow-up below). At most
  `MaxIsolationsPerHour` (3) per base. Isolation is the exception; the pool rules above are the normal defence.
- Lease: the device lease skips unavailable bases and sends `health: {oneCId: {state, reason}}` for every base
  that is not healthy, so AIBA can say why a base is not leased for.

**Dev fault.** `AIBA_HOST_FAULTS=1` maps `POST /v1/dev/bases/{base}/hang?ms&count`. The next `count` calls for that
base sleep `ms` inside the session thread, as a 1C call that does not return. The route does not exist otherwise.

**Live / Queue admission on the base's health (2026-12-03, GPT order 5).** The lease's `health` map is no longer
only shown: the module stores the pinned writer's report per connection and a `live` write is refused while it is
fresh and `unavailable` — 409 `base_unresponsive` (look at 1C), told apart from `connector_offline` (look at the
computer) and `connector_update_required` (no `command.v2`, so no start deadline). Order matters: an unavailable
base is not leased for, so its lease age goes stale while the computer is on; the base check runs first. A live
step requires `command.v2`. A queued write is never refused for health: it waits in AIBA, not on the computer.
Why not one global timeout raise: a person waiting must hear at once that nobody can start the write; the long
waits (cold connect, first call) belong to 1C and are measured, not hidden.
- Proof (native-e2e26/27, module 41664): conn 2 (computer silent 7 days) live → 409 `connector_offline`. signum
  hung (2 calls) → `baseHealth unavailable` on write-health within 10 s → live → 409 `base_unresponsive` with the
  host's reason; queue → 202, held, and after the hang cleared drained by itself → signum TA000000514. signum
  healthy → live 202, `requires ["write.v2","command.v2"]`, proto 2, queued → leased 105 ms → acked 150 ms →
  step_done 225 ms (COM 75 ms) → TA000000515.
- Cold-start breakdown (the 69 s, now measured; eco copy, fresh native launch): hosts ready 0.5–0.8 s; first
  `command.v2` lease 2.2 s; live submit → leased 71 ms → acked 237 ms; eco cold Connect 29.4 s; the first create
  in that session 19.5 s; result stored at once (done = step_done) → submit+49.3 s, 0000-000000000732. The
  pipeline (registration, doorbell, lease, ack, persistence) is ≈ 0.3 s; the rest is 1C on a cold file base.

**Live proof (2026-12-03, native-e2e20).**
- Two signum calls hung (10 min each). signum turned `unavailable` and answered 503 in 2–16 ms.
- Meanwhile KAN and Kanstik answered 200: direct tests in 4–6 ms; through the module lease in 285–1590 ms.
- A KAN receipt write landed meanwhile (К0000003000), and KAN/Kanstik sync ran without error.
- After 2 min the supervisor moved KAN and Kanstik to a fresh process and gave signum its own `_iso_signum`
  host. The old host stopped with 0 requests in flight. signum answered 200 again from the isolated host.

**eco diagnosis.** The failure is in **Connect** (loading the configuration), not in session init after
Connect, in queries, or in IPC.
- eco is a 1 GB file base (БП 3.0, 8.3.27) on D:, a 7200 rpm SATA HDD. D: was saturated by other work on the
  machine: 481 % disk time, queue 4.8, 28 ms per read.
- A cold Connect took 245 s, 203 s and over 120 s in three runs. It used 4–5 s CPU and read 55–100 MB in
  bursts with long stalls. Its first minute is the normal key-store and temp-base probing (`keystor.dat`,
  `1Cv8tmp.1CD`, tech log).
- Warm calls take about 150 ms.
- Only OneC.Host held eco's files.
- Remedy: the rules above. One Connect per cold base, the Connect finishes in the background, retryable
  refusals meanwhile, and the slow base stays warm for 60 min. For production, file bases belong on SSD.
- The second live run proved that the two renters arriving at t=0 started only one Connect.

**Follow-up after review (GPT, 2026-12-03).**
- *Two-phase migration.* The replacements (a fresh process for the other bases, one of its own for the sick
  base) start beside the old process and must both be ready before any route moves. If either fails, both are
  stopped and every route stays on the old process (`isolation of 'x' abandoned`). Then the routes switch in one
  step under the lock, the old process is put in drain (requests that already picked it get `Busy`, nothing
  started) and retired. A shutdown during an isolation stops the candidates; `Dispose` stops retired hosts too.
- *Retired hosts are not cut early.* A retired host stops when its in-flight requests have answered, or at
  `RetiredDrainTimeout` (15 min, longer than any request deadline) — no longer at `HostFatalDrainTimeout` (30 s),
  which could cut a healthy write on a slow file base. A request cut at the cap answers `Transport`, its v2 report
  says `started: true`, and the module holds a create `uncertain` until reconciled.
- *One budget per platform, split, not multiplied.* The isolated host gets a quarter of the platform's sessions
  (at least one) and the same fraction of its memory. The shared host gets the rest, minus what retired hosts
  still hold (their sessions and working set), but never less than a quarter: while a retired host finishes its
  last requests the platform may pass its budget by at most that quarter. When the retired host stops, the shared
  host's ceilings move back through the new `budget` op. Hosts report their ceilings in `stats`.
- *A Connect that never returns* (no hung call, so the hung rule never fired) is isolated the same way once it has
  run `StuckConnectIsolateAfter` (15 min) while the base has no working session. Long on purpose: eco's cold
  Connect took 287 s, and isolating starts it again from zero.
- *Several background Connects* are all tracked (a list, not one reference): two quick Connects on a warm base
  that both turn slow both count for `connectingMs`, the degraded state and the unavailable rule.
- *The memory reservation of a handed-off Connect* lasts until that Connect ends (it used to be dropped when its
  renter gave up, so admission undercounted memory while the Connect was still loading).
- *Pool events* are logged (IPC_CONTRACT §2): connects with their duration, hand-offs, hung calls and their
  return, failed probes, session closes with their reason, budget refusals when they start, breaker transitions.
  Category and first line of an error only; never a connection string; never a successful query.

Live (2026-12-03, native-e2e24): two signum calls hung. signum answered 503 in 2–34 ms; KAN and Kanstik answered
in 5–6 ms directly and 384–428 ms through the module. After 2 min: `isolating 'signum'` → both replacements ready →
`routes moved; pid=41656 retired with 0 request(s) in flight, holding 4 session(s)/314 MB`. The KAN/Kanstik host
started under a 2-session/586 MB budget (8 − 2 isolated − 4 held); when the old host stopped, it got 6/900 MB back.
signum answered 200 from `_iso_signum`. The pool log showed each `call_hung`. It also named the cause of a stale
`m1e2e` read at once (`connect_failed … 1Cv8.1CD not found`; the throwaway base had been deleted).
Tests: native 773/773 in place, including `SupervisorIsolationTests` (routes move only after both replacements are
ready and the budget is split; a failed start leaves every route in place; shutdown stops retired hosts).

**Uncertain creates: audited `resolve_not_landed` (GPT order 2, 2026-12-03).** A marker probe that finds nothing is
not proof: eco's 240 s create was found by its marker *after* the timeout. A person may now close an uncertain
document create as `resolved_not_landed` (a distinct terminal state, not a success), and only on evidence the
module checks itself, in one transaction under the write's locks:
- the request names the step's current command (`commandId`), a reason and an explicit confirmation;
- the newest answered settle probe of that step found nothing (full marker search on the write's base and document
  type), was answered after the attempt ended, and is at most 60 min old;
- the probe carries the Connector's attestation `quiet {hung: 0, writing: 0, otherProcesses: 0}`: at that moment no
  call of the base was inside 1C, no write of it was in its gate, and no retired process serving it was alive, so
  the original call can no longer land. A Connector without `quiet` cannot attest (409 `connector_cannot_attest`).
Missing evidence answers 409 with the reason and queues a fresh probe when one could give it. On success the original
command is closed `failed` (`error.class = resolved_not_landed`, with operator, reason and probe), the step and the
write become `resolved_not_landed`, and an event records operator, reason, attempt end and the probe's evidence.
Nothing is retried or created. Sending it again is the separate Retry (allowed from `resolved_not_landed`); that
create still runs the marker check and the `_duplicateGuard`, so a document that landed without its marker is refused
as a business duplicate. Contract: WRITE_V2_CONTRACT §5, §6; IPC_CONTRACT `findMarker`.

**Quiet attestation race, executor binding, retry safety (GPT review of the resolve pack, 2026-12-03).**
- *P0 — the race.* The quiet counts were read AFTER the search: the original write could commit between the marker
  search and the count, and "not found" + "nothing running" would close a landed document as not landed. Now the
  quiet is established BEFORE the search, under a per-base execution fence in `WriteGates`: a write is in flight from
  the moment it asks for its gate (waiting ones too) until it leaves; `Quiesce` closes the fence (no new write
  enters; one that arrives waits within its own budget and is answered Busy, nothing started), drains the in-flight
  ones for up to `ReconcileDrain` (10 s), and records `writing` at that moment; only then the search runs, passing
  its own fence (thread-bound owner, so a task started under the hold does not inherit the pass). `hung` is counted
  before and after the search (max), and so are the supervisor's retired processes. An abandoned call is counted hung
  on its renter's thread before its gate is left (`SessionManager.Park` → `Abandon` runs before `Use` throws), so no
  call is ever neither in flight nor hung. The answer carries `fenced: true`; the module refuses an unfenced one
  (`connector_cannot_attest`). Regression test (deterministic): `WriteFenceTests.
  AWriteThatCommitsDuringTheSearchIsStillCountedInFlight` — the original write commits while the "search" runs;
  `Running` reads 0 afterwards (what the old code saw) but the fenced count says 1. Plus: a write waiting for its
  gate is counted and drained; no write starts while the fence is held but the holder's own search does; a write
  that cannot pass the fence in its budget is Busy, not started.
- *P1 — evidence bound to the executor.* The ledger end of the attempt (`onec.command.updated_at`: its report or its
  lease running out) is kept apart from the COM call's end, which nobody saw; the audit names it
  `attemptLedgerEndedAt`. The probe must run on the attempt's machine (`leased_by`, else `executor_changed`). Each
  Connector run has an id (`Supervisor.Instance`, sent as `device.instance` on every device lease and stamped on the
  leased command as `leased_instance`; the old per-connection lease stamps NULL). If the probe's run is not the
  attempt's run — or either is unknown — the supervisor's `foreignHosts` (`OneC.Host` processes it does not own,
  i.e. an earlier run's) must be 0, else `execution_may_continue`: a restarted or replacement Connector that says 0
  about its own hosts proves nothing about the old ones. The event records `attemptExecutor` and `probe.executor`.
- *P1 — retry safety.* Same write id, frozen body and marker; done steps preserved; a retried write never gets the
  fast first-attempt marker check (it keys on the `retried` event, not on the attempt counter, which a retry resets);
  `_duplicateGuard` stays mandatory through `requires` (a Connector without `body.duplicateGuard` never leases the
  step). A newer write of the same source (a rebuild) supersedes the old one: its retry → 409 `superseded`; while
  another write of the source is open → 409 `source_in_flight`. A live write's retry is admitted like a live send
  and never becomes queued by itself; `mode: "queue"` is the person's explicit choice, recorded as `mode_changed`.
- *P2.* Conflicting cost accounts tied to one product line are refused (`ambiguous_accounts`) in either order, as
  VAT already was; the same account twice is one account.
- Tests: native 777/778 (the one failure is `EngineCodeNeverBranchesOnTheTargetKind`, which looks for sources under
  `D:\aiba\1c-arch` and fails only with `--artifacts-path`); fence tests 3× stable; module 859/859.

**Cards and their document land together; `createdRefs` (GPT order 6, 2026-12-03).** A body may ask the host to
create catalog items while resolving references (a new product card for a purchase line, a contract, a bank
account). Before, `RefResolver.Create` wrote the card at once and the document could still be refused after it (a
VAT account missing, a posting error): the card stayed, the write failed, and the retry — same frozen body,
`СоздатьНовый` — made a second card. Now `DocumentWriter.Create` runs such a body (any create flag true, at any
depth) in one 1C transaction (`НачатьТранзакцию` … `ЗафиксироватьТранзакцию`; on any exception
`ОтменитьТранзакцию` when `ТранзакцияАктивна()`; a rollback that fails throws a session-fatal error so the pool
closes the session rather than reuse one with a transaction open). A body that creates nothing is written exactly as
before. The answer lists what was made, `createdRefs [{type, clientKey, ref, name}]`; `clientKey` comes from the create
spec and is never written to the item (only the type's own attributes are set). The module keeps them in the step
result (`CatalogRef.*`, real GUIDs, ≤ 200) and requires `body.createdRefs` for such a body, so an older Connector
(non-atomic) never gets one. The purchase receipt builder keys product cards `product-line-<0-based index>` and the
contract `contract`. Dev fault for the proof: `POST /v1/dev/bases/{b}/hang?ms&count&at=write&fail=true` hangs a
document write after it started (just before `Записать`), then refuses it (or, without `fail`, writes it late). The
refusal carries the diagnostics so far, so a proof can see the card's GUID (`explicit_create`) that was rolled back.

**`_fitText` never cuts an identifier (GPT order 6, 2026-12-03).** A cut is for a copy whose whole value lives
elsewhere, never for what identifies the write or its business duplicate: `Комментарий` (the marker's field), `Номер`,
and any header field the body's `_duplicateGuard` compares (a term's field or one of its `|` alternatives; a
`Section.Column` term is not a header field). The module refuses such a body at submit and the host refuses it again
when parsing. The KAN СФ cuts `НомерВходящегоДокумента`; its guard compares other fields, so it is unaffected.

**Fence-pack review fixes (GPT, 2026-12-03).**
- A reconciliation cancelled after it closed the fence but before the writes in flight drained opens the fence again
  (`Quiesce` reopens and pulses on any exception before the hold exists). Without it every later write of the base
  waited at a closed fence and failed Busy for good. Test: `ACancelledQuiesceOpensTheFenceAgain`.
- The commit of a card-creating write is inside the failure handling: `CommitFailed` decides. A transaction still
  active and rolled back = nothing written (plain failure); anything else = unknown, retryable with the write started
  (the module holds it `uncertain`, the marker decides), and the session is retired either way.
- Retry generation: the lease token was `sha256(secret ‖ command id)`, the same on every lease of a command, so a late
  report of a retried attempt would have passed for the new one. Now `generation` (write and command, +1 per retry,
  never reset) and the delivery count are part of the token; events carry the write's generation.
- Lost answers keep their cards: the created cards are read back from the found document at the places the body asked
  to create (`refsAt` on the settle probe; the host's own marker hit on a retried create), so `createdRefs` reach the
  backend even when the original answer never did. Only a spec that itself carries a create flag is a place — an
  existing card with a created attribute is not a created card.

**Live evidence (signum, 2026-12-03).** All with `AIBA_HOST_FAULTS=1` on the e2e stack; full timelines in the status
file.
- A write that hangs inside 1C past its 240 s deadline and is then refused: resolve was refused three times while the
  call was still inside 1C (fenced probe answered `hung: 1`), then accepted on the fenced quiet probe (`hung 0`,
  `writing 0`, same executor run). Retry kept the live mode and landed exactly one document.
- The same hang that then writes: resolve was refused four times, the next probe found the marker, and the write
  settled by itself (`settled_by_marker`); one document.
- A write whose Connector was killed mid-attempt: a fenced probe from the new run was refused while another write was
  in flight (`writing: 1`) and accepted once quiet, with `foreignHosts: 0`; the audit keeps the attempt's run, the
  probe's run and the ledger end time separately.
- A document refused after its body created a Контрагент: the card is gone afterwards. The same shape that lands
  answers `createdRefs` with the card's real GUID.
- A write hung inside 1C past its deadline (its answer lost): the settle probe asked with `refsAt`, was refused 4×
  while the call was still inside 1C, then found TA000000520 and the write settled `done` with `createdRefs` = the
  card AIBA_REWRITE_E2E_CP_LATE_1796262294 in signum (`created-refs.ps1 -Step late`).

## D56 — Accounting choices move to the module; a duplicate override is narrow and single-use (2026-12-03)

**Context.** GPT's fence-pack review: the Connector should execute, not decide accounting. The host still chose a
purchase receipt's ВидОперации (`OperationCandidates`), and an accountant's duplicate confirmation existed only for
bank payments, with no binding to what was confirmed.

**Decision.**
- **ВидОперации in the module.** `purchase_receipt.rs::operation_for` chooses from the rows (goods / services /
  both) and the base's own enum members, read from the Connector's write-metadata snapshot (`META1C_WRITE_SCHEMA`
  → the attribute's `EnumRef.<name>` → `META1C_WRITE_ENUM`): «Товары» / «Услуги» where the base has them, else
  «ПокупкаКомиссия». No fitting member → WARN `operation_not_chosen`, nothing guessed. No snapshot → the host's fill
  stays as the fallback. Live: KAN, Kanstik, signum (1.3 enums) → ПокупкаКомиссия; the uic 3.0 copy → Товары.
- **Refusals name their matches.** `business_duplicate` carries `duplicate_match {ref}` per matching document
  (WRITE_V2_CONTRACT §duplicate guard).
- **EDO override (aiba-next backend `onec_dup_override.rs`).** A refusal with matches is offered as a row (refs,
  company, base, document, body hash, ≤ 24 h). The accountant confirms with a reason (`…/duplicate-override/:id/
  confirm`); only the confirming user's send of the same body for the same company, base and document can use it.
  It is spent on ONE logical write: the write's idempotency key derives from the override, so a resend, a
  concurrent send or a crash between claim and record collapses into the same module write, and that write's
  frozen body keeps the `allow` for its retries. The guard is never removed; an unconfirmed match still refuses.

**Consequences.** The host's `OperationCandidates` is a fallback for bodies without a snapshot; a base without the
write-metadata snapshot gets one with a `metadata.refresh` (live: Kanstik and signum got theirs this way). A send
whose body changed after the confirmation (another sum, number, line) is refused `duplicate_override_payload_changed`
and needs a new refusal and confirmation.

**Follow-up review (GPT, 2026-12-03) — what changed.**
- **The hash covers the rule.** `payload_hash` is taken over the receipt STEP body as sent, `_duplicateGuard`
  included; only its `allow` list is left out. A changed duplicate rule invalidates a confirmation like a changed
  sum does.
- **No guard, no override.** `allow()` reports whether the body had a guard; a send whose body has none is refused
  `duplicate_override_no_guard` (never sent without the rule the override narrows).
- **A permission of its own.** Confirming needs RBAC `avtoprovodka.dup_override` for the company (owner / tenant
  admin hold it; an accountant needs it granted; marked dangerous in the role editor). Company access alone is not
  enough. Same-user use stays (Q3: no delegation; a future delegated flow would record approver and submitter).
- **Replay, not "used".** A send with an override whose write already took it goes to that same write key: the
  module answers with the same write. That is how a lost answer, or a crash after the module accepted, is
  recovered — never a second document. `duplicate_override_used` is gone.
- **The whole set.** When a send that used override O1 (A confirmed) is refused because 1C now also holds B, the
  new offer is {A, B} (`whole_set`), linked to O1 (`supersedes`): the accountant confirms everything that matches
  now, and the history stays. One offer per refused write (unique `refused_write`).
- **Late refusals (Q2).** A queued receipt send remembers its context by module write id (`km.onec_dup_send`: base,
  document, body hash, what it carried, which override). When the reconciler settles that write as a business
  duplicate, `offer_late` stores the offer from that context; `GET …/documents/:doc/duplicate-override?infobase_id=`
  shows a document's open offer and whether the caller may confirm it.
- **Created cards reach the drawer (Q1).** A native receipt's `createdRefs` (`product-line-N`) are stamped onto the
  stored line decisions (`provodka_result.product_matches`): `matched_1c_id`, `status: auto`, `source: created`.
  Only where nothing can be mis-attached (`prixod::stamp_created_matches`): the e-invoice's line identities (name +
  МХИК, in order) must equal the send's (immediate path), the card's own name — 1C's, kept by the module since this
  change — must be line N's name now (the late path's write-time identity), and the stored decision must still ask
  to create the same line. A manual pick is never replaced; a reorder or edit attaches nothing.
- **Partial recovery is said.** The Connector reads at most 200 card places back and verifies each (actual catalog
  type from metadata, the name the body gave); anything skipped sets `createdRefsIncomplete`. The module asks for at
  most 200 places, marks a settlement with more `createdRefsIncomplete`, and passes the Connector's flag (or entries
  it had to drop) on in the step result.

## D57 — A created card is typed from 1C's metadata; its folder is found among folders (2026-12-03)

**Problem.** `RefResolver.Create` set a nested attribute value only when it named its `type`. A receipt's new product
card sent `"ЕдиницаИзмерения": {"name": "шт"}`, `"СтавкаНДС": {"name": "НДС12"}`, `"ВидНоменклатуры": {"name": "Товар"}`
— no `type`, so no case matched and the value was silently dropped; a plain string on a reference attribute went to 1C
as a string and came out empty. And every lookup excluded folders (`НЕ ЭтоГруппа`), so `"Родитель": {"code": …}` could
never find the folder (and `Родитель`, a standard attribute, was not even among the attributes Create set): only an id
reached it. GPT order F2 (2026-12-03): native receipts create the card in the receipt's own transaction and must keep
the folder and the card defaults (unit, VAT rate, kind).

**Decision (`body.createSpec`).**
- The resolver's table metadata keeps, per attribute, its XML type when it has exactly ONE type and that is a reference
  or enum (`XMLТип(Тип).ИмяТипа`, cached with the table), plus `Родитель` → the catalog itself when it is hierarchical.
- A created card's value with no `type` (an object, or a name string) takes that type: an enum by name / synonym, a
  catalog by the lookup rules (never a nested create). A typeless object on a composite or primitive attribute is
  `reference_type_missing`, a `type` that is not the attribute's own `reference_type_not_accepted`, a number or boolean
  on a reference attribute `reference_value_invalid` — refused, never skipped. Scalars on primitive attributes are set
  as before. Every value is resolved before the card is made, so `document.validate` reports them too.
- `Родитель` is searched among folders (`ЭтоГруппа`, not deleted) under the new card's owner; an id stays
  authoritative. Only `Родитель` does this.
- A `Справочник.Номенклатура` spec with `allowCreate` is looked up by its exact `Наименование` first: one active
  non-folder hit is reused (not a created card), several are `ambiguous_reference`, none creates it. Two queued receipts
  for the same new item no longer mint two cards, and a card 1C already holds under that name (a stale local copy) is
  reused — this replaces the relay's live exact-name check.
- A read-back cannot tell a reused card from a created one (it bears the asked name either way), so an `allowCreate`
  place is `conditional`: never reported, the answer is `createdRefsIncomplete`. The host marks its own spots; the
  module's `refsAt` must send `conditional: true` for them (only to a Connector announcing `body.createSpec`).

**Live (rolled-back transactions on signum and KAN).** A Номенклатура created with `Родитель` by a folder's code, a
typeless base unit and VAT rate (objects, then plain strings) lands in the folder with both set; the same `allowCreate`
again returns the same card and `Created` stays as it was; a typeless object on `Артикул` is `reference_type_missing`;
an element's code is no parent. Nothing outlives the rollback. A conditional spot read back from a real document gives
no card and a partial answer; the same spot unconditional gives the card.

**Module side (done).** `refs_at` marks a spot `conditional: true` when its spec has `allowCreate` /
`СоздатьЕслиНетоПусто` and no `СоздатьНовый`; a settle probe carrying one requires `body.createSpec`. End to end on KAN
through the backend: К0000003005 created «E2E F2 card 1203o» in folder ПРОЧЕЕ; К0000003006 (same name) reused it — one
card, both documents point at it.

## D58 — A Queue send to an offline computer is admitted at once and prepared when it is back (2026-12-03)

**Problem.** Preparing a receipt reads 1C live (the base's own accounts per goods line, folders and units for a new
card). With the computer offline each read waited out its timeout — about 120 s on KAN — and then fell back silently to
the provodka's accounts: a slow «queued» answer and a different booking. GPT order F3: no synchronous live enrichment in
offline Queue admission, and skipping enrichment must never change an accounting decision.

**Decision (backend `accounting::onec_deferred`).**
- Admission: Queue mode + native base + the module's write health saying the computer is offline (a missing health
  answer is NOT offline) → keep the request in `km.onec_deferred_send` (who, document, base, post, duplicate override),
  open the dispatch row `pending` with `request_id = deferred:<id>`, answer «Navbatga qo'yildi» at once. Nothing is read
  from 1C and nothing is decided.
- A second send of that document while it waits is refused (409). The write ledger never expires a `deferred:` claim
  into «uncertain» — it was never sent.
- Execution: the v2 reconciler's minute runs `run_due` for bases whose computer is back. Each row is taken (`DELETE`)
  before its send, so two backends never send it twice; the claim is marked failed-not-sent and the section's own send
  path runs in Queue mode. All enrichment, the duplicate check and any missing mandatory mapping happen there, before
  anything is written; a refusal lands on the dispatch row with its reason.

**Live (KAN).** Supervisor stopped → /avtoprovodka Queue send answered in 165 ms (`deferred: true`); resend 409;
supervisor back → sent 9 s later as К0000003007 with its new card. The same through /kirim: 160 ms, then sent with the
card in kirim's matched folder and VAT from its card defaults.

## D59 — resolvedRefs and reuse identity check (2026-12-03)

**Context.** D57 reuses an existing Номенклатура for an `allowCreate` spec on an exact-name hit, but the answer said
nothing about it: `createdRefs` lists only cards the write made, so the caller could not record which card a line was
bound to, and a settle read-back gave nothing for a conditional spot. And a name alone is weak identity — a card 1C
already holds under that name may be another item (another ИКПУ, a service, another unit), and reusing it books the
receipt against the wrong card. GPT review order, 2026-12-03.

**Decision (`body.resolvedRefs`).**
- The write answer (`document.create`, and `findMarker` / the host's own marker hit) carries `resolvedRefs:
  [{clientKey, type, ref, resolution, name}]` beside `createdRefs`: every find-or-create spec (`allowCreate` /
  `СоздатьЕслиНетоПусто`, not `СоздатьНовый` / `forceCreate`) that resolved to an existing card — `reused` (this write
  found it: exact name, a pinned `id`, a bank account by its key). `createdRefs` stays strictly what the write made.
- Read-back by marker: a conditional spot's card, verified like the others (actual catalog, asked name), is `recovered`
  — created or reused cannot be told. Still never in `createdRefs`, and the answer stays `createdRefsIncomplete`.
- Before reuse, every identity attribute the spec gives and the catalog has is compared with the card
  (`RefResolver.IdentityAttributes`): classifier code (`КодИзКлассификатора`, `КодИКПУ`, `ИКПУ`, `МХИК`, `КодМХИК`),
  barcode (`Штрихкод`, `ШтрихКод`), `Услуга`, unit (`БазоваяЕдиницаИзмерения`, `ЕдиницаИзмерения` — by the spec's `id`,
  else `Код`, else name). A non-empty spec value that differs from a non-empty card value is
  `catalog_identity_mismatch` (ERROR, names the card's name and code, the attribute and both values): the whole write
  is refused and its transaction rolled back. Empty on either side is no conflict; a pinned `id` is not checked (the
  caller's own pick); two exact-name hits stay `ambiguous_reference`.

**Consequences.** The module/backend can bind a reused card to its line from the answer, and tell a Connector that
reports reuse by the capability. A receipt whose new item collides by name with a different 1C card now stops with
an actionable error instead of silently booking against it. Two lines of one body with the same new name: the
first creates, the second finds it inside the transaction and is reported `reused` (and checked against it).

**aiba-next side (Claude, 2026-12-03).**
- The module keeps `resolvedRefs` on the step result (`sync::writes::resolved_refs`), with the same shape rules as
  `createdRefs`. It accepts only `reused` and `recovered`, and only entries that have a client key.
- The backend stamps such cards on their create lines (`prixod::line_cards` + `stamp_created_matches`). The guards
  are the same as for a created card: the send-time line identities and the line still asking to create. The
  match's source is `reused` or `recovered`.
- `catalog_identity_mismatch` reaches the accountant as an ordinary refusal with the host's message.

## D60 — The offline Queue deferral is a durable operation, recovered by its own idempotency key (2026-12-03)

**Context.** GPT reviewed D58 and found a P0: `run_due` DELETED the kept request before sending it. A crash between
the delete and the module's acceptance lost an operation the accountant had been told was queued, and the dispatch
row (`deferred:<id>`, which the ledger never expires) sat `pending` for ever. The same review raised these P1s:
- admission was two separate writes (the row, then the dispatch claim);
- the oldest 20 rows were read before the offline bases were filtered out, so offline bases could starve the rest;
- the revision the document was queued at was not checked;
- the sender's authorization was not re-checked at execution;
- a submission error was not separated from an unknown acceptance;
- the receipt send record was recovered by "the newest of the document" instead of by its exact key;
- a 7-day purge removed unresolved records.

**Decision (`accounting::onec_deferred`).**
- **State machine.** A row moves `pending` → claim → `preparing` (attempt + 1, a 10-minute lease) → `done` with the
  module write id, or `refused`. It is never deleted while open. Resolved rows are kept 30 days. One open operation
  per document is enforced by a partial unique index.
- **One key.** Every attempt submits under `deferred:<id>`. A task-local (`send_key`) carries it into the native
  receipt send and into `sotuv::write_prebuilt_v2_keyed`. The module dedups by key. If a re-prepared body differs,
  `v2::start` follows the write that key already queued (`idempotency_key_reused` → `find_by_key`), so the operation
  never becomes a second write.
- **Classification by key.** `v2::find_by_key` reads the module's `GET /writes?idempotencyKey=`; the module now
  returns `idempotencyKey` on the write view.
  - Before preparing: a write already found means `done`. Its dispatch row is pointed at `v2:<id>` in case the crash
    came between the module's acceptance and the link.
  - After the send:
    - a write found means `done`;
    - none found means nothing was ever accepted, so the send's own answer is final (`refused` with its reason, or
      `done`);
    - no answer from the module means unknown: the row stays `preparing` and, when the lease runs out, the next run
      asks again by the same key.
- **Claiming.** Rows are claimed only for bases whose computer is online (`due_bases`, then a per-base health
  check), `ORDER BY created_at LIMIT 20 FOR UPDATE SKIP LOCKED`. A late answer from an attempt that a recovery
  overtook is not recorded (`finish … WHERE attempt = $n`).
- **Admission.** The row is written first, then the dispatch claim. `readmit` restores a missing claim on rows older
  than a minute. If the claim is refused, the just-inserted attempt-0 row is removed and the send is refused.
- **Revision.** The queued `provodka_result` hash is stored as `source_rev`. Inside the execution, both send paths
  refuse a changed booking (`check_revision`, `CHANGED_MSG`).
- **Authorization.** Before preparing, the sender must be active in `auth.users` and be an admin or have access to
  the company (`km_repo::user_company_ids`). Otherwise the operation is refused with the reason.
- **Response.** The queued answer carries `deferred_id`.
- **Receipt send record.** `sent_record` recovers an unlinked record by the write's exact `idempotencyKey`, never by
  document. Only linked records older than 30 days are purged.
- **Crash testing.** In debug builds `AIBA_DEFERRED_FAULT=after_admit|after_claim|after_submit` aborts the process at
  that point, for live crash tests.

**Consequences.** An accepted Queue operation is always discoverable and becomes at most one module write. A crash at
any point resumes the same operation under the same key. The ledger keeps an audit trail of each operation: its
attempts, its write id and its outcome.

**Known limit.** A dead attempt's own dispatch claim (not the `deferred:` one) can be turned `uncertain` by the write
ledger's settle before the lease expires. The recovery then finds no module write under its key and resends. The
send path refuses over that `uncertain` row («natija noma'lum»), so the accountant checks 1C. That is safe: there is
no second write.

**Live crash proof (2026-12-03, KAN).** Each of after_admit, after_claim and after_submit ended `done` with exactly one
module write under `deferred:<id>`: К0000003010, К0000003011 and К0000003012.

## D61 — A corporate cheque on a native base is built by the module, by ref only (2026-12-03)

**Context.** The relay path built the cheque's АвансовыйОтчет in the backend and sent ФизЛицо, Склад, the supplier and
the unit by NAME, for the adapter to resolve, or to create on a miss. A native base has no such adapter. GPT's
corporate-receipts order (2026-12-03) asked for:
- a module-owned builder on the same execution path as the purchase receipt;
- valid employee, organization and settlement refs;
- a supplier found by ИНН, with ambiguous matches rejected;
- the currency validated;
- the invoice decided by business rules;
- movement reconciliation.

**Decision.**
- **Builder.** `onec::corporate_cheque::build` (`POST /connections/:conn/corporate-cheque`) is pure. It takes the
  cheque's facts, its lines with their matched cards, and the profile's REFS. It returns the steps, the warnings and
  `expected` Дт totals.
- **Refusals.** Each refusal has a code; nothing is guessed:
  - `profile_ref_missing`: ФизЛицо or Склад is not a 1C ref (a name is not accepted);
  - `line_unmatched`;
  - `line_service_unsupported`: the matched card is a service;
  - `line_incomplete`: a non-positive quantity or sum, or a rate that is neither given nor exactly 12 / 15 %;
  - `line_vat_invalid`;
  - `totals_mismatch`: the lines do not add up to the cheque total to the tiyin;
  - `unsupported_currency`: anything but the som;
  - `account_missing`: an account not in the base's chart;
  - `counterparty_missing`.
- **Supplier.** By ref, else found by ИНН or created with it (`allowCreate`, `clientKey: supplier`). Two cards with the
  ИНН are the host's `ambiguous_reference`. The СФ step finds the supplier by ИНН and never creates it.
- **Currency.** Валюта is sent by code 860, never by the name «Сум».
- **Price registration.** `РегистрироватьЦены` is set only with a picked ТипЦен ref. Live, 1C refused the posting with
  «Тип цен» empty.
- **Duplicate guard.** `_duplicateGuard`: the same organization with a row of the same supplier and the same cheque
  number and date. The number and date are matched either as НомерСФ/ДатаСФ (ours) or as
  НомерВходящегоДокумента/ДатаВходящегоДокумента (the accountant's own).
- **Invoice.** The СчетФактураПолученный step is added only when Soliq registered the cheque WITH VAT (`hasVat`) and a
  line carries VAT. It is filled from the report (`_fillFromBasis`, basis `$step 0`).
- **Backend.**
  - `corporate_chek::send_to_1c` asks the builder for a native base before the dispatch row opens, so a refusal sent
    nothing.
  - Lines go out as `fiscal_cheque::line_maths` (the payable gross, after discount).
  - A posted report's Дт totals are read back live and compared (`reconcile_movements`). A mismatch is reported in
    `movements`; it never fails the landed write.
  - The credit side (the accountable person's settlement account) is the base's own and is not asserted. The Kanstik
    etalon is a characterization, not a rule.
- **Schema.** A native base's document schema (needed by the existing `avans::check` duplicate check) comes from the
  write metadata (`ved_onec_schema::native_doc_schema`; `metadata.refresh {docTypes}` when it is missing). The native
  Connector runs QUERY only, never the adapter's GET.

**Live (Kanstik).** The template was AF013000034 (water, 108 000 including 11 571.43 VAT at 12 %, «ISTIQLOL EXPRES»).
- AF013000044 posted: Дт 10.90 96 428.57 and Дт 44.10 11 571.43, both Кт 69.71 (the accountable person).
- СФ A1/00000002 posted on that basis.
- The reconciliation reported ok; a re-send answers `already_written`.

**Not yet.**
- The card advance (KREA-70 `send_advance`, etalon №50) still uses the relay body on every base.
- Monthly reports.
- Services and mixed cheques: a service line needs its expense account («Прочее»). A line whose matched card is a
  service (`matched_is_service`, passed through as `service`) is refused, `line_service_unsupported`, and the whole
  cheque is not sent. It is never booked as stock. **Superseded by D62.**

## D62 — GPT's D60/D61 review: fenced deferral, strict corporate builder, exact reconciliation, VAT precedence (2026-12-03)

**Context.** GPT provisionally accepted D60 and D61 and listed targeted corrections (a P0 and five P1s in D60; a P0,
five P1s and a P2 in D61). It answered the three open questions:
- Q-A: services go to «Прочее» with a per-line expense account;
- Q-B: the card advance moves into the module as a second shape;
- Q-C: assert the Кт side too.

**Decision — deferral (`onec_deferred.rs`, `write_ledger.rs`).**
- **Fence (P0).** Every dispatch mutation an attempt makes is preceded by `renew`: the lease is extended only while
  `(id, attempt, state = preparing)` still holds. Once renewed, no other backend can claim the operation for a whole
  lease, so an overtaken attempt changes nothing. `refuse`, `handed_off` and the pre-send `dispatch_failed_in` are all
  behind it.
- **Lease budget (P1).** Each operation of a claimed batch renews its lease when it starts, so a long batch never runs
  an operation whose lease ran out while it waited.
- **Hand-off (P1).** `done` only after the dispatch row's link to `v2:<writeId>` is read back. Otherwise the operation
  goes back to `pending` and the next run links it again, by key.
- **Ambiguous submission (P1).** A send error that may still be accepted (the ledger's own «outcome unknown» class:
  timeouts, dropped connections, or a 502/503/504) is not a refusal. The operation stays `preparing`, and after its
  lease it is asked by key again. Any resubmission goes under the same key, so it is still one write.
- **Authorization (P1).** Re-checked as before. This IS the send endpoints' exact gate (`require_company_access`);
  there is no narrower send permission. The target base is re-resolved for the company inside the send path.
- **Revision (P1).** `source_rev` hashes every field the builders read: `provodka_result`, `aiba_requisites`, the
  signed ЭСФ `json_data`, the parties, the contract and the totals. It is `v2:`-prefixed. An operation queued before
  compares by its legacy booking-only hash. Statuses and timestamps are not part of it.
- **Known limit closed.** On a recovery attempt (attempt > 1) whose module holds no write under the key,
  `write_ledger::resend_on_evidence` moves an `uncertain` dispatch row to `failed_retryable`.
  - Audited as machine evidence (`evidence_not_sent`, actor `system:onec_deferred`), never as a person.
  - Only `uncertain` is moved; `needs_human`, `verify_mismatch`, `drifted` and written rows are untouched.
  - No accountant has to check 1C for a submission the module never accepted.

**Decision — corporate builder (`onec::corporate_cheque`).**
- **Line kind (P0).** A line's kind must be an explicit JSON bool (`service`). Null or unknown is refused,
  `line_kind_unknown`; it is never booked as stock.
- **Services and mixed (Q-A).** A service goes to «Прочее» with `Содержание`, `Сумма`, `СтавкаНДС`, `СуммаНДС`,
  `СчетЗатрат` (by Код), `СчетУчетаНДС` and `Поставщик`, plus the cheque requisites (the relay's service row).
  - Expense account precedence: the line's own `account` → its `mappedAccount` → the profile's `accountExpense`
    (adv_schet_zatrat) → refused, `expense_account_missing`.
  - Each account must be in the base's chart.
  - Subconto is not sent (the relay sends none). Each service line warns `expense_subconto_unverified`.
  - A mixed cheque fills both tabs of one report. The duplicate guard covers each tab it fills.
- **VAT (P1).** An explicit rate must agree with the VAT: `round2(net × rate / 100)` vs `round2(vat)` within one tiyin
  (`line_vat_invalid`).
- **VAT registration (P1).** `hasVat` is required (`vat_registration_unknown`); the backend no longer defaults it to
  true. A cheque registered without VAT carries no line VAT (`vat_not_registered`), its rows go out БезНДС, and it
  has no invoice.
- **Totals and chart (P1).** A missing or non-numeric total is refused (`totals_missing`). An unknown chart is refused
  (`chart_unverified`); an account is never let through unverified.
- **`expected`.** Per-account Дт entries (goods, each expense account, VAT), with `kt` when the profile names the
  settlement account (`accountSettlement`). The per-cheque profile has none today: the `adv_schet_rasch` default 6970
  is the KREA-70 card advance's, and it is wrong on Kanstik.

**Decision — reconciliation (`corporate_chek::reconcile_movements`, P1/P2, Q-C).**
- Reads with `refs: guid` and keeps only the movements whose registrar is the EXACT landed ref.
- Compares in `rust_decimal`:
  - each expected Дт total;
  - any posting to an unexpected Дт account;
  - the Кт side: the named `kt`, else ONE settlement account for all movements, reported as `settlement` and never
    assumed;
  - the accountable person: the Кт subconto must be the profile's ФизЛицо ref.
- A mismatch is `review: true` (accounting review). It never fails a landed write.
- The organization is not compared yet: the backend does not hold the binding's org ref.

**Decision — Q2 card VAT precedence (`onec::purchase_receipt::card_plan`).** A new card's `card_defaults` now WIN over
the plan's derived `card_spec` values. They never set a key that identifies or classifies the card (the twin of
aiba-next `CARD_DEFAULT_RESERVED`).
- The kirim path puts the invoice line's own charged rate into `card_defaults.СтавкаНДС` (KANSL-144,
  `stamp_new_card_facts`).
- The resulting order is: the line's rate → the company's card policy → the base's habit (the group's usual rate) →
  nothing. No rate is invented.
- Before this change, on the native path the group habit in `card_spec` beat both the line's rate and the policy.
- The receipt ROW always carries the invoice line's own СтавкаНДС / СуммаНДС, whatever the card says.

**Tests.**

| Suite | Passed |
|---|---|
| module | 870 serial, 1 ignored (pre-existing `tenants.rs`) |
| corporate_cheque | 6 |
| purchase_receipt | 25 |
| backend corporate_chek | 47 |
| onec_deferred (incl. DB) | 5 |
| write_ledger_db (incl. new `evidence_resolves_only_an_uncertain_row`) | 21 |

**Live results (2026-12-03).**

| Proof | Base | Result |
|---|---|---|
| Q2 VAT precedence | KAN | ПоступлениеТоваровУслуг К0000003013, posted. Policy БезНДС; the invoice line was 12 %. New card «E2E Q2 card 1203q» (00000043052) got 12 %, so the line beat the policy. The row keeps 12 %. The policy was restored. |
| Mixed goods + service cheque, LIVE | Kanstik | АвансовыйОтчет AF013000046 + СФ A1/00000004, posted. Reconciliation `checked:true, ok:true`, 4 movements, `settlement: 69.71`, holder = profile ФизЛицо. |
| Services-only cheque, Queue with the computer ONLINE | Kanstik | AF013000047 + СФ A1/00000005. Written straight through, as Queue does when online. |
| Services-only cheque, GENUINE Queue (computer OFFLINE) | Kanstik | Admitted at once as `deferred` (operation `corporate`/`1c_avans`, dispatch `pending deferred:<id>`). After the computer came back the operation went `done` in 1 attempt: AF013000048, posted. Movements: Дт 94.20 30 000 and Дт 44.10 3 600, both Кт 69.71 with the accountable person. A re-send answers `already_written` (AF013000048). |

**Gaps found live and fixed.**
- The corporate send never set `matched_is_service`, so the module refused every line with `line_kind_unknown`. The
  backend now fills it from the nomenclature mirror (`nomenclature::fill_service_flags`) before the module request.
  The Kanstik mirror needed a row for the service card (km.nomenclature 498651, «Dostavka»).
- The reconciliation QUERY failed with «Different numbers of fields in combined queries»: the sentinel `UNION` row
  still had 3 columns after `reg`/`kt1` were added. It now has `MOVEMENT_COLS = 5`, and a test pins the width.
- A corporate Queue send with the computer offline was refused 422 (the card accounts are read from 1C before
  anything else). It was never deferred.
  - Fix: `onec_deferred::Section::Corporate` now keeps it. The section owns its dispatch target (`1c_avans`), and
    every deferral query is target-aware.
  - The revision is `c1:` plus a sha256 over the cheque's lines, totals, VAT registration, seller, number, date and
    payment (`corporate_revision`).
  - The execution re-runs the same send (`corporate_chek::send_deferred`) under the operation's key. The cheque's own
    pending `deferred:` row, and its own earlier v2 write, are not treated as a second send.
- The cheque duplicate gate (`avans::check`) also matches by the cheque number's digits. A re-run must use a new
  number and different sums; this is by design.

Tests after the fixes: onec_deferred + corporate_chek 53 pass (new: `a_corporate_cheque_revision_covers_its_lines_and_totals_only`).

## D63 — KREA-70 card advance on the native path (`kind: "card_advance"`) (2026-12-03)

**Decision.** A corporate-CARD cheque (the KREA-70 «Авансовый отчет по карте») is a second shape on the same module
endpoint as the per-cheque one (D60/D62): `POST …/corporate-cheque/build` with `kind: "card_advance"`. `per_cheque`
stays the default when `kind` is absent; any other `kind` is refused `400 unknown_kind`. A later `monthly` shape will
join the same discriminator. The write goes through the same v2 write ledger, duplicate protection and reconciliation
as the per-cheque shape (GPT: "Reuse the same endpoint, execution ledger, duplicate protection and reconciliation
infrastructure").

**Split of work (GPT Q-B).**
- The backend only COLLECTS: `corporate_chek_avans::plan` runs as before (advance Списание, holder, warehouse,
  department, card accounts from the profile, comment). On a native base (`PlanIn.native`) it stops at
  `native_tail` and returns `Plan.native_request` instead of a relay payload. No new backend payload builder.
- The module BUILDS: `modules/_wt-write-v2-onec/src/corporate_advance.rs` turns the request into the АвансовыйОтчет
  body. The field names are resolved from the base's own `META1C_WRITE_SCHEMA` (candidate lists ported from the relay
  builder), and every ref slot is checked against its declared type.
- The relay path (`plan.payload`) is unchanged.

**Accounts.** No account is hard-coded in the module. The backend sends the profile's `accounts`
(goods / vat / advance / settle / expense); the module verifies each one exists and is postable in the base's chart
and refuses `account_missing` / `chart_unverified` otherwise. The etalon values (1030, 4410.3, 4220, 6970) stay only as
the backend's characterized defaults (GPT: "Do not hard-code 4220 or 6970 … resolve the applicable accounts from the
validated profile and configuration").

**Expected accounting plan — per movement.** The module returns `expected` entries `{dt, kt, sum}`:
- each debit (goods, each expense account, VAT) against the settlement account, `Кт = settle`;
- the settlement against the advance account for the cheque total, `Дт settle / Кт advance`.
Reconciliation (`movement_mismatches`) compares PER PAIR when one Дт has several Кт; the single-Кт `settlement`
summary is reported only when there is exactly one Кт. The accountable-person check runs on `kt1` (GPT Q-C:
assert Кт from the plan, never hard-code; verify the person ref).

**Organization verdict.** The module returns the resolved `orgRef` (its context's organization, else the request's).
After a write, `reconcile_org` reads the landed document's Организация by its exact ref
(`avans_org_query`, 2 columns + sentinel) and reports `organization: ok | mismatch | unverified`. Missing evidence is
`unverified`, never `ok` (GPT: "Missing organization evidence must be reported as unverified"). The same check now
runs for the per-cheque shape too.

**Refusals (module, in order).** cheque_number_missing, date_missing, unsupported_currency, advance_missing,
holder_missing, profile_ref_missing, org_unresolved, chart_unverified, account_missing, line_unmatched,
line_kind_unknown, line_incomplete, line_vat_invalid, expense_account_missing, totals_missing, totals_mismatch,
schema_unknown, schema_missing, schema_type.

**Duplicate guard.** `_duplicateGuard.any` = `[org, Авансы.ДокументАванса]` plus, per filled tab,
`[org, tab.НомерЧека, tab.ДатаЧека]`: one Списание never backs two reports, one cheque never lands twice.

**Tests.** Module: 5 new (`corporate_advance`, incl. the settlement subconto), corporate 11, whole binary 875 pass
serial. Backend: new `a_card_advance_reconciles_per_movement_and_by_its_organization` (incl. the empty person
subconto) and `a_native_base_reads_the_advance_by_query_with_its_holder_only_when_a_person`; accounting lib 3701 pass,
17 ignored.

**Gap found live and fixed.** The plan found the advance Списание by QUERY, then read its ref and Контрагент with a
`documents/СписаниеСРасчетногоСчета` GET. The native Connector refuses GET ("method GET is not run by the native
Connector (QUERY only)"), so every card cheque on a native base failed 422. On a native base the read is now
`advance_ref_query` (number + day, `refs: guid`, Контрагент person flag + name) → `advance_of_rows` (exactly one
document, else not read). The bookkeeper-picked holder check (`person_by_id`) on native reads the live persons with
`refs: guid` and matches the GUID in code (a query text cannot hold a GUID literal; native QUERY takes no parameters).
The relay keeps its GET (its adapter has no `refs: guid` on QUERY). Test:
`a_native_base_reads_the_advance_by_query_with_its_holder_only_when_a_person`.

**Eco seed (test data on the throwaway copy).** The advance Списание needs the HEADER
`СчетУчетаРасчетовСКонтрагентом` (4220). Posting reads its `.Валютный` as `РасчетыВВалюте`
(`УчетВзаиморасчетовСПодотчетниками`, line 1599); left empty it dies «Cannot convert value to Boolean». Seed:
`C:\aiba\_e2e\eco-advance-seed.ps1` → Списание 0000-000000000733 (2026-09-03, 145 600, «… по картам 31.08.2026»),
Дт 4220 (ALIMOV) / Кт 5530 (new 22620 account «E2E corp card 22620000900000000001»).

**Second gap found live and fixed — the person subconto.** The first Live report (0000-000001) posted Дт 1030 100 000
and Дт 9430 30 000 against Кт 6970 with an EMPTY person subconto; only the VAT rows and Дт 6970 / Кт 4220 carried
ALIMOV. The person's 6970 balance would stay open by 130 000. The reconciliation passed it, because it judged only
non-empty `kt1` values.
- Cause: the 3.0-family АвансовыйОтчет takes the settlement subconto from the header `СубконтоРасчет1` (AnyRef),
  not from `ФизЛицо`. Neither the relay builder nor the module filled it.
- Module: `SETTLE_SUBCONTO = ["СубконтоРасчет1"]`, optional. When the base has it and its type takes a person
  (AnyRef or ФизическиеЛица), it is set to the holder. Test: `the_settlement_subconto_carries_the_person_where_the_base_has_it`.
- Reconciliation: when the holder is known, a row on a Кт account that carries the person on other rows, but has an
  empty subconto itself, is a mismatch («hisobdor shaxs subkontosi bo'sh»). A register that never shows the person on
  that account is not judged.
- Not fixed here: the relay builder (`corporate_chek_avans` step 9+) has the same gap on 3.0-family bases. Flagged
  for the relay owner.

**Live results (eco copy, conn 3, 2026-12-03).**

| Proof | Result |
|---|---|
| Live, before the subconto fix (cheque 70c1, 145 600) | АвансовыйОтчет 0000-000001, posted; `organization: ok`. 5 movements, but goods + expense had no person subconto (see above). It stays as residue. |
| Live, after both fixes (cheque 70c2, 134 400, Списание 0000-000000000734) | 0000-000002, posted, 7.2 s. Movements: Дт 1030 100 000, Дт 9430 20 000, Дт 4410.3 12 000 + 2 400, all Кт 6970 ALIMOV; Дт 6970 / Кт 4220 134 400 ALIMOV. `movements.ok: true`, `organization: ok`. Re-send: `already_written`. |
| GENUINE Queue, computer OFFLINE (cheque 70q1, 123 200, Списание 0000-000000000735) | Admitted at once as `deferred` (176 ms). After reconnect: operation `done` in 1 attempt, 0000-000003, posted. Every Кт 6970 row carries ALIMOV; Дт 6970 / Кт 4220 123 200. Re-send: `already_written`. |

**Observed, not changed (raised with GPT).** While a deferred operation runs, its dispatch row reads `failed`
(«connector_offline: navbatda edi, endi yuborilmoqda»). That is `onec_deferred::execute` releasing the `deferred:` row
so the send can re-claim it. On a card cheque the plan's live reads took ~66 s on a cold host, so `failed` showed for
about a minute. This is shared by every deferred section. `corp-queue.ps1` now waits on the operation's state.
Fixed in D64.

## D64 — GPT's D63 review: preparing deferral, required analytics, relay subconto, strict VAT/currency (2026-12-03)

GPT provisionally accepted KREA-70 and approved both proposed fixes ("Continue without another approval round").

**Deferred dispatch is `preparing`, never `failed` (closes D62 dispatch-ownership findings).** GPT: "A request
undergoing preparation is not a failed request … The send path may reclaim its own pending dispatch only when the exact
deferred operation ID, execution attempt and idempotency key match."
- `onec_deferred::execute` no longer calls `dispatch_failed_in`. It calls `write_ledger::mark_preparing(key, token)`:
  the dispatch row (fenced by `request_id = deferred:<op id>`) becomes `state = claimed`, `status = pending`,
  `claim_token = deferred:<op id>:<attempt>`, a 15-min lease (`PREPARING_LEASE_SECS`), audit action `preparing`.
  Allowed only from `submitting` / `claimed` / `failed_*`; never from a written, uncertain or in-flight row.
- `onec_deferred::reclaim(doc_id)` returns `(key, token)` only inside that document's execution (task-local `Exec`
  now carries `attempt`).
- `prixod::dispatch_pending` (the one facade every section claims through, kirim included) calls
  `write_ledger::claim_reclaiming(.., reclaim)`. The ledger treats the row as reclaimable only when it is `claimed`
  AND its `request_id` equals the key AND its `claim_token` equals the token. A person's send, another operation, or a
  stale attempt's token gets `InFlight`.
- The avtoprovodka pre-check (`pending_blocks_resend`) exempts the document's own deferred execution, the same way
  `corporate_chek` already did. The ledger claim still fences it.
- UI: the row reads `pending` («tayyorlanmoqda (urinish N)») for the whole preparation.
- Tests: DB `a_preparing_deferred_claim_is_taken_over_only_by_its_own_attempt` (write_ledger_db, 22/22 against
  Postgres); unit `the_operation_reaches_only_its_own_documents_send` extended with `reclaim`.

**Required analytics (P1 "all-empty subconto passes").**
- Module `expected` entries declare `ktSubconto` / `dtSubconto` `{type: "CatalogRef.ФизическиеЛица", ref: holder,
  required: true}` on every Кт settle row and on Дт settle / Кт advance.
- Backend reconciliation reads `СубконтоДт1` too (`MOVEMENT_COLS = 6`) and checks each declared required subconto per
  pair: empty is a mismatch («Кт subkontosi bo'sh»), a different ref is a mismatch.
- New `analytics` field: `mismatch` | `partial` (an `expense_subconto_unverified` warning) | `verified` |
  `unverified` (nothing declared) | `unavailable` (posting not read). `ok: true` with `partial` is no longer presented
  as full verification.

**Relay subconto (GPT: "fix now, metadata-aware").** `corporate_chek_avans` reads the base schema: when
`СубконтоРасчет1` exists and is AnyRef or takes `CatalogRef.ФизическиеЛица`, the relay payload sets it to the holder.
Otherwise nothing is added. Previously posted documents are not touched. Test:
`the_settlement_subconto_slot_is_taken_only_when_it_holds_a_person`.

**Strict inputs.**
- VAT: a missing/null line VAT is `line_incomplete`, a non-numeric one `line_vat_invalid`; an explicit 0 stands. Same
  rule on the per-cheque shape.
- Currency: required; only UZS. The backend sends the cheque's fiscal currency (`fiscal_currency`), never an
  implicit UZS default inside the module.
- `native_tail` forwards each line's mapped account (`line_accounts`) so the module checks the expense account per
  line.

**Invoice applicability.** The card-advance response carries `invoice: {applicable: false, reason}`: a card
АвансовыйОтчет has no СФ step. The backend passes the module's `invoice` through.

**Duplicate guard across sections (P1).** A host guard term cannot reference a tab that is empty in this write (the
host fails the write `duplicate_check_unavailable`), so the guard names only the tabs this write fills. The
cross-section case (a cheque already written in the OTHER tab) is caught before the build by the backend plan step 3,
`avans::check`, which queries both ТоварыИУслуги and Прочее by cheque number + date. Test:
`the_guard_names_only_the_tabs_this_write_fills`.

**E2E runbook note (P2).** A seed advance Списание on a 3.0-family base needs the header
`СчетУчетаРасчетовСКонтрагентом` (see D63 «Eco seed»), otherwise posting fails «Cannot convert value to Boolean».

## D65 — Monthly card advance report (`kind: "monthly"`) and shared cheque reservations (2026-12-03)

**Decision.** A person's corporate-card cheques of a period can be written as ONE АвансовыйОтчет on a native base.
Same module endpoint, `kind: "monthly"`. The relay «Oylik» flow (`send-monthly`: add one cheque to an EXISTING report
the accountant picked) is unchanged and stays the relay path.

**Reservations (`km.corporate_chek_reservation`, backend).** GPT: "Atomic constituent reservation shared across
per_cheque / card_advance / monthly; reservations held while uncertain."
- One row per cheque, owned by exactly one write: `corpchek:<pk>` (every per-cheque / card-advance send, and the
  relay `send-monthly`) or `corpmonth:<id>` (a monthly report).
- A write reserves all its cheques in one transaction, in key order (`INSERT … ON CONFLICT DO UPDATE … WHERE owner =
  EXCLUDED.owner RETURNING`): all or none, no deadlock between overlapping reports. A cheque held by another owner
  refuses (`409 cheque_reserved`, naming who holds it and whether it is written).
- Per-cheque sends reserve right after the base is picked, before any 1C read or deferral. After the send, the
  reservation is settled by the dispatch row(s): `pending`/`uncertain` → kept; `sent` → `written` (permanent);
  nothing / `failed` → released. A reservation is never released on an unread dispatch row.

**Monthly operation (`km.corporate_chek_monthly`).**
- `POST /api/v2/corporate_chek/companies/:company_id/monthly-report` `{infobase_id, cheques:[{fiscal_sign,
  payment_no}], date?, post, write_mode}` admits: each cheque is loaded, persisted, its source revision
  (`corporate_revision`) frozen; a cheque whose individual dispatch row is `sent` is refused
  (`cheque_already_written`); all are reserved atomically; then the report runs.
- `POST …/monthly-report/:id/send` runs the SAME frozen report again. No new cheque ever joins.
  `GET …/monthly-report/:id` shows it (an open write is refreshed from its dispatch row).
  `POST …/monthly-report/:id/cancel` closes a report nothing was written for and frees its cheques.
- States: `admitted` → `sent` | `uncertain` | `queued` | `deferred` | `failed` (retryable, still reserved) |
  `refused` / `conflict` / `cancelled` (closed, reservations released).
- Execution: every member's revision is compared first; a changed cheque closes the report
  (`revision_conflict`). Then each cheque is planned as its own card advance (`corporate_chek_avans::plan`: the
  Списание, the holder, the live 1C duplicate check). A report already in 1C, ours or made by hand, refuses with its
  number. `monthly_request` merges the plans: one holder / warehouse / department / org / account set (a difference
  is refused, never averaged), each advance Списание once with the sum of its cheques, each cheque with its own
  requisites, supplier and lines.
- The module's `members` echo must equal the frozen keys (`members_agree`), else nothing is sent.
- Write: dispatch `doc_id = corpmonth:<id>`, target `1c_avans`, idempotency key `corpmonth:<id>:<attempt>`. A restart,
  a deferred retry and a resend of the same attempt are the same module write. A definite failure bumps `attempt`.
- Offline + Queue: deferred (`onec_deferred`, Section::Corporate, `corpmonth:` doc id). The execution runs the frozen
  report when the computer is back.
- Landed: every member is stamped with the report's number/ref; movements and organization are reconciled like a card
  advance.

**Module (`corporate_monthly.rs`).** Request `{kind:"monthly", date, holder, warehouse, department, orgRef?,
responsible?, comment, accounts, advances:[{ref, day, sum}], cheques:[{key, number, date, currency, total,
seller:{ref?}, lines}]}`. The card-advance build was split into shared steps (cheque head, lines, totals, names,
header, rows, expected); card_advance behaviour and its tests are unchanged. New refusals: no_cheques,
cheque_duplicate, cheque_key_missing, advance_duplicate, advance_total_mismatch (Σ advances must equal Σ cheques).
Every per-cheque refusal names the cheque. Response adds `members:[{key, number, date, total}]` and
`invoice:{applicable:false}`.

**Invoice.** A card advance books its input VAT in the report itself (Дт VAT / Кт settle), so there is no СФ step and
no "resume the invoice only" case for card monthly reports. Per-supplier invoices apply only when a non-card monthly
shape is added.

**Known limit — the host guard with many rows.** `DocumentWriter` collects each term's distinct values across all rows
and checks each term separately. An existing report that has one of our numbers on one row and one of our dates on
another matches. The guard can therefore refuse a non-duplicate (`business_duplicate`, overridable), never pass a real
one. The risk grows with the cheque count. The backend's per-cheque `avans::check` is the exact check. Raised with GPT.

**Live results (eco copy, conn 3, 2026-12-03).**
- D64 card Live (70c3): 0000-000004, posted, `analytics: partial`, organization ok, `invoice.applicable:false`,
  reservation `written`, re-send `already_written`.
- D64 card Queue with the connector offline (70q2): the dispatch row went `pending/submitting` (deferred claim) →
  `pending/claimed` «tayyorlanmoqda (urinish 1)» → `pending/submitting` (own takeover) → `sent/written_posted`.
  It never read `failed`. Operation `done` in 1 attempt; 0000-000006.
- D65 monthly Live (m1a 78 400 + m1b 56 000): one report 0000-000005, posted, 9 movements ok, organization ok, both
  cheques `written` under `corpmonth:<id>`.
- Acceptance: an individual send of a member → 409 `cheque_reserved`; an overlapping monthly → 409
  `cheque_reserved`; a monthly with an individually written cheque → 409 `cheque_already_written`; a re-send of the
  sent monthly → `already_written` with the stored result; a refused member → report `refused`, cheques free.
- Not yet run live: revision conflict, uncertain hold, monthly offline Queue, backend restart mid-write. These are
  covered by code paths and unit tests only.

## D66 — Row-tuple duplicate guard (`_duplicateGuard.rows`) (2026-12-03)

**Decision.** The D65 known limit is fixed in the native executor, once and generically, not with a document-specific
detector. `_duplicateGuard` gets a second clause kind, `rows`, announced as `body.duplicateGuard.rows`
(`CommandRunner.Capabilities`). GPT: "The guard must preserve each cheque's identity as a tuple … Match all applicable
fields against the same existing row. Do not independently collect numbers, dates and suppliers into separate sets."
`any` is unchanged, byte for byte in the query it builds.

**Shape.** `"rows": [{"header"?: [term, …], "sections": {"<section>": ["[?]<Column>", …], …}}, …]`. Header terms are
the `any` header terms (modes, `|Alt`, `?`). Column lists are positional (position i is the same identity field in every
section) and must have one length; a column is a plain name with an optional `?`, no modes; each list needs one
required column. `any` + `rows` ≤ 4 clauses; ≤ 4 sections; ≤ 12 columns; ≤ 200 distinct tuples per clause.

**Semantics (`DocumentWriter.GuardQuery` / `AskRows`, pure).** A document matches when it is active, all header terms
match, and one row of any listed section of it matches one tuple of this write on every position of that row. The
tuples come from every row of every listed section this write fills (read by the guard's non-creating resolver);
every listed section is searched, so a cheque written to Товары is found under Прочее. Date columns compare by calendar
day, others by equality. A required column with no value or an unreadable one, a listed section or required column the
configuration lacks, a write that fills none of the sections, more than 200 tuples, or a tuple left with no column in
a section → `duplicate_check_unavailable`, never a silent downgrade to the old per-column sets. An optional column empty
in a row is left out of that tuple only; an optional column a section lacks is left out for that section only. A tuple
holding a value 1C does not have yet is skipped; all of them skipped → the clause cannot match. `allow`,
`duplicate_match`, `business_duplicate`, `duplicate_guard_clear` and the readable `Asked` text cover rows clauses.

**Parse refusals beyond the brief.** A list of optional columns only (it could match every row) and a column named
twice in one list are refused at parse. A rows header term may not be `Section.Column`. Rows header fields count as
identifying for `_fitText`.

**Tests (`DuplicateGuardRowsTests`, 37).** Parse (shape, unequal list lengths, bad identifiers, any+rows clause limit,
`_fitText`); crossed numbers and dates (each tuple's number and date in one parenthesised condition on the row alias
`Т`, never the old OR-sets); a genuine single cheque; cross-section (write fills Товары → Товары and Прочее searched);
several suppliers and deduplication; optional supplier empty in one row; required column empty or unreadable; listed
section / required column missing from the configuration and an optional one missing; a write filling no listed
section; no rows reader; a tuple not yet in 1C skipped and all skipped; the 200-tuple cap; any and rows together.
Full `tests/OneC.Tests`: 913 passed, 0 failed.

**Module side (onec `_wt-write-v2-onec`).** `sync/commands.rs` checks the host's rows grammar at submit
(`guard_rows_clause_ok`: header 0–12 terms with no `Section.Column`, 1–4 plain sections, positional lists of one length,
distinct names, a required column; `any` + `rows` 1–4 clauses, no empty guard) and counts rows header fields as
identifying for `_fitText`. `sync/writes.rs` plan adds `requires: body.duplicateGuard.rows` (constant
`GUARD_ROWS_CAPABILITY`) to any step whose guard has `rows`, on top of `body.duplicateGuard`: an older Connector is
never leased the write, and the guard is never re-sent as `any` terms. `corporate_advance.rs` (card advance, and the
monthly through it) now sends `any: [[Организация, Авансы.ДокументАванса]]` plus ONE rows clause: header
`[Организация]`, every tab of the schema that carries the cheque requisites (read from the schema, not only the tabs
this write fills) → `[НомерЧека, ДатаЧека, ?Поставщик]`. The per-tab `Section.Column` terms are gone. The per-cheque
(non-card) report keeps its `any` terms: one cheque per write, so its values cannot cross. Module tests 884 passed.

**Live (eco copy, conn 3, 2026-12-03).**
- Monthly m2a+m2b (Queue, computer offline) landed as 0000-000007 with `requires [write.v2, body.duplicateGuard,
  body.duplicateGuard.rows]`, guard clear, posted, movements ok, org ok.
- Preflight proof (`document.validate`, nothing written; `C:\aiba\_e2e\guard-rows-live.ps1`) with 0000-000007's own
  body, the Списание term removed and a fresh marker:
  - genuine (same rows) → `business_duplicate` / `duplicate_match` 0000-000007;
  - crossed tuples (000022, 25.10) + (N000022, 13.10): the old per-column sets would have matched 0000-000007 (number
    000022 on one row, day 13.10 on a row) → `duplicate_guard_clear`;
  - foreign numbers → `duplicate_guard_clear`.
- Not proven live: a cheque booked in only ONE tab found from the other (every e2e report holds its cheques in both
  tabs); unit-tested (`DuplicateGuardRowsTests` cross-section).

**D66 review fixes (2026-12-03).** Two edge cases in `AskRows`, both real. (1) When every tuple was skipped as not yet
in 1C, `AskRows` returned "cannot match" before it looked at the schema error, so a listed section or required column
missing from the configuration was counted as unmatchable instead of refused. The target schema is now checked first:
a schema error is `duplicate_check_unavailable` whatever the write's rows hold. (2) An optional column whose value 1C
does not hold yet (a `?Поставщик` the write would create) skipped the whole tuple, so a cheque already booked under its
number and date was never asked. Such a position is now left out of that tuple only, exactly like an optional column
with no value (a wider match, never a narrower one); a REQUIRED value not yet in 1C still skips its tuple. The rows
header keeps the `any` rule (a header reference not yet in 1C makes the clause unmatchable). Tests: 3 new or reworked in
`DuplicateGuardRowsTests` (required value not in 1C skipped, optional value not in 1C left out, schema error with every
tuple skipped → unavailable), 39 there; full `tests/OneC.Tests`: 915 passed, 0 failed.

## D67 — `link_write` fence, monthly acceptance live, restart-safe monthly re-send (2026-12-03)

**`link_write` fence (GPT Q3, mandatory).** `onec_deferred::link_write` points a dispatch row at `v2:<writeId>` only
when the row is still `pending` AND (its `request_id` is this operation's key `deferred:<op>` OR the current attempt's
`km.dispatch_attempt.evidence->>'reclaimed_from'` is that key). `write_ledger::claim_reclaiming` records
`reclaimed_from: <key>` in the attempt evidence when an operation takes its own preparing row over (a plain claim
records only `caller_request_id`). Another sender's row, a stale attempt or a row already settled is never re-pointed;
the fallback stays the ledger-guarded `dispatch_pending`. DB test
`a_preparing_deferred_claim_is_taken_over_only_by_its_own_attempt` asserts the evidence (22/22); accounting lib 3707.

**Restart-safe monthly re-send (found while preparing the restart case).** A backend killed mid-write left the
monthly `admitted` with an open dispatch row; a re-send re-planned it, and the live per-cheque duplicate check would
find our own landed report and close the report `refused`, releasing the reservations of written cheques. Now:
- `execute` (not the operation's own deferred run, not a deferred op): an open dispatch row (`pending`/`uncertain`)
  → answers `uncertain` («hali tugamagan … qayta yubormang»), never re-plans;
- `refresh` reads a `sent` dispatch row for `admitted`/`failed` too (a run cut off after the write landed), and stamps
  every member cheque with the report's ref + number and stores a result (`finished_by: reconciler`) — before, a report
  finished by the reconciler left its members unstamped;
- `execute`'s own Written path stores the number on the dispatch row too (the reconciler already did).

**Monthly acceptance, live (GPT Q2).** `C:\aiba\_e2e\corp-monthly-cases.ps1 -Case queue|conflict|uncertain|restart`.

| Case | Result |
|---|---|
| Offline Queue (m2a+m2b) | admit → `deferred`, both cheques `held`, dispatch `pending` under `deferred:<op>` → computer back → operation `done` in 1 attempt → 0000-000007, `sent`, both `written` |
| Revision conflict (m4a) | admit Queue offline → `deferred` → seller name edited → computer back → `conflict` «chek … o'zgargan», reservation released, operation `refused`, dispatch `failed`, nothing written |
| Uncertain hold (m4b) | write hangs 270 s in 1C (dev fault), deadline 240 s → answer after 97 s: `uncertain`, cheque `held`, dispatch `uncertain`; re-send → `uncertain` (no new write); cancel → 409 → marker probe finds it → write `done` 0000-000009 → reconciler `sent`, reservation `written`, one module write. (Ran before the `refresh` stamping fix: cheque 64 carries no stamp.) |
| Backend restart mid-write (m3b) | write hangs 120 s; dispatch `pending` linked to `v2:<write>`, monthly `admitted`, cheque `held` → backend killed → restarted → re-send answers `uncertain`, never re-plans → the same write lands → reconciler `sent` 0000-000010, `result.finished_by: reconciler`, reservation `written`, cheque 66 stamped 0000-000010; module writes for the report: exactly one (`corpmonth:<id>:1 done`) |

Not covered live: a kill BEFORE the write is linked (`request_id` still the ledger attempt key). Then the row waits for
the ledger lease → `settle` → `uncertain` → `needs_human`; it is never re-planned and never resent on its own.

(A first conflict run with one tag never edited the cheque — a PowerShell one-element-list bug in the script — and
went through as a plain Queue report, 0000-000008.)

## D68 — Pre-link recovery by key, attempt fence, monthly P0/P1, per-cheque row guard (2026-12-03)

GPT's reply to D66/D67 (notes: `C:\aiba\_gpt-pack\20261203-d67\GPT-REPLY-notes.md`).

**Pre-link crash recovery by the exact key (GPT Q1), shared.** Every writer on `sotuv::write_prebuilt_v2_keyed`
(Sotuv, avans/corporate, the monthly report, VED, and retail when it moves there) now:
- records the module write's idempotency key on the open dispatch row BEFORE the submit
  (`km.prixod_dispatch.write_key`, new column, `tenant_bootstrap.sql` ledger section). Not recorded = not sent
  (`Sent::PathUnknown`, retryable): a write that could never be found again is never submitted;
- links `request_id = v2:<writeId>` fenced on that key (`AND write_key = $key`): a newer send of the same row, under
  another key, is never pointed back at this write.
- `sotuv::relink_unlinked_v2`, run by the v2 reconciler every tick (`bank_posting_write::spawn_v2_reconcile`), takes
  open rows (`pending`/`uncertain`) with a `write_key`, no `v2:`/`deferred:` link, idle ≥ `RELINK_IDLE_SECS` (300 s,
  ≤ 3 days), and asks the module by THAT key (`onec_write_v2::find_by_key`):
  - found → linked (`request_id = v2:<writeId>`, fenced on id + key + the request id it read); the existing reconcile
    then finishes it whatever the module state: done → `sent`, failed → `failed`, pending/running → kept, uncertain →
    stays `uncertain` for a person — reservations follow the dispatch row as before;
  - not found → kept (a missing write is no proof it cannot still land);
  - module unreachable → next tick.
  No new key, no attempt bump. Rows of a deferred operation (`deferred:` request ids) stay `onec_deferred`'s, which
  already recovers by the same key.
- Crash hook (debug builds): `AIBA_DEFERRED_FAULT=before_link` aborts right after the module accepted the write.
- The send calls `write_ledger::ensure_schema` before recording (the column comes with the ledger DDL, applied lazily
  per database; found live: the e2e tenant had no `write_key` until the first ledger claim).

Live (eco copy, conn 3; `corp-monthly-cases.ps1 -Case prelink`, cheque m5a / corpchek 68, log
`C:\aiba\_e2e\corp\mcase-prelink.log`):
- backend started with `before_link`; monthly admitted Queue → the module accepted write `3b29a2f3…`
  (`corpmonth:08e38ba6…:1`) → backend aborted; dispatch `pending/submitting`, `request_id` = the ledger attempt key
  (NOT linked), `write_key = corpmonth:08e38ba6…:1`, cheque `held`;
- backend restarted without the fault; a re-send → 503 (the dead run's execution lease, by design — never re-planned);
- the reconciler relinked the row by the exact key after ~270 s → `v2:3b29a2f3…` → `sent` 0000-000011, posted;
- `refresh`: monthly `sent`, `finished_by: reconciler`, movements checked against the STORED plan (5 movements, ok,
  organization ok), cheque 68 stamped 0000-000011, reservation `written`; module writes for the report: exactly one
  (`…:1 done`).

**Attempt fence (GPT D67 fence).** `write_ledger::mark_preparing` now refuses a STALE attempt: `stale_preparing(current,
key, token)` compares `<key>:<n>` tokens of one operation (held attempt > ours → refused; the same attempt → allowed; a
token of another shape never blocks). `claim_reclaiming` records `reclaimed_token` next to `reclaimed_from`, and the new
`write_ledger::link_own_write` (used by `onec_deferred::link_write`) links only when the row's request id + claim token
are this attempt's, or the current attempt's evidence names this attempt's key AND token. DB tests:
`a_preparing_deferred_claim_is_taken_over_only_by_its_own_attempt` (stale `mark_preparing`, stale/foreign/own link),
`a_preparing_claim_is_linked_only_by_the_attempt_holding_it`, unit `stale_preparing_compares_attempts_of_one_operation`.

**Monthly P0s (fixed before the reservation infrastructure is reused for retail).**
- Reservation + admission are ONE transaction (`admit_rows`: `reserve_on` + the report insert): a crash between them
  leaves neither.
- Execution lease `km.corporate_chek_monthly.exec_until` (`claim_exec`, 900 s): one run at a time; a busy report answers
  503 (a deferred run keeps its operation). `cancel` (`cancel_on`) runs under the report's row lock in one transaction:
  refused while the lease is live, while any dispatch row is `pending`/`uncertain`/`sent`, or while a deferred operation
  is open (`onec_deferred::is_open_on`); otherwise state `cancelled` + held reservations deleted together. A run that
  died is recoverable once its lease runs out.
- `dispatch_statuses` returns `Result`: `execute` refuses to send (503) and `refresh` changes nothing when unread.
- `set_state` returns `Result`; `close_refused` closes the state and frees the cheques in one transaction
  (`close_on`) — a closing that was not recorded keeps the reservations.

**Monthly P1s.**
- The plan (`report_date`, holder, org ref, expected movements, warnings) is stored on the report BEFORE the write
  (`plan jsonb`; not stored = not sent). A write that lands after its run (queued, uncertain, cut off) is reconciled
  against it in `refresh` when posted (movements + organization), like `execute` does for a write it saw land.
- `AlreadyExists` names no document: the report and its dispatch row go `uncertain`, cheques stay `held` — never marked
  written onto an unchecked document.
- DB tests (IKPU_TEST_ADMIN_DSN): `db_admission_reserves_and_records_together_or_not_at_all` (insert failing after the
  reservation → none left; a taken cheque → nothing reserved or recorded), `db_a_cancel_never_frees_cheques_under_a_
  preparing_run` (lease held → refused + cheques held; open dispatch → refused; lease expired → cancelled + freed
  together; a cancelled report never claimed), `db_closing_a_refused_report_frees_its_cheques_atomically`.

**Per-cheque (non-card) guard → rows (GPT Q2).** `corporate_cheque.rs` builds two `rows` clauses (Поставщик + НомерСФ
+ ДатаСФ; Поставщик + НомерВходящегоДокумента + ДатаВходящегоДокумента), EACH over both «Товары» and «Прочее», whatever
tabs the cheque fills; no `any` terms. Module tests 885 passed.

Live cross-section proof (Kanstik clone, conn 5, preflight only — nothing written; `C:\aiba\_e2e\guard-rows-cheque.ps1`),
body of AF013000044 (cheque rows ONLY in «Товары»), fresh marker, today's guard:
- genuine (rows in Товары) → `business_duplicate` AF013000044;
- moved (the same rows ONLY in «Прочее») → `business_duplicate` AF013000044 — the cross-section case;
- crossed tuples (E2E1203c, 25.10) + (NE2E1203c, 03.12) → `duplicate_guard_clear`;
- foreign number → `duplicate_guard_clear`.
(Same result on AF013000045, rows in both tabs.)

**Native AskRows review fixes** (D66 review, above) built into the running connector (`dotnet build` Host +
Supervisor, 0 errors).

## D69 — GPT's D68 review: shared send fence, monthly lease token, retail native day live (2026-12-03)

GPT accepted D68 (pre-link recovery, cross-section guard) and answered the retail questions: merge compatible terminals
of one warehouse-day into ONE report (later); per-cheque reservations NOW in a shared fiscal namespace; offline Queue
must admit offline (freeze + defer); report-only on native approved where the configuration is verified. Three P0s on
shared infrastructure, fixed here.

**P0 — the send records its key on exactly ONE owned row** (`sotuv::write_prebuilt_v2_keyed`).
- `UPDATE km.prixod_dispatch SET write_key … WHERE doc_id, target, onec_id = <this base>, status = 'pending' AND
  (write_key IS NULL OR write_key = <key>) RETURNING claim_token`; anything but exactly one row → not sent
  (`Sent::PathUnknown`).
- The link is fenced on doc, target, base, key AND the claim token read at recording.
- `write_ledger::claim_reclaiming`: a new claim clears `write_key`; an OPEN row (`pending`/`uncertain`) that recorded a
  key is never claimed again under a new attempt, even when its lease ran out (the submit may have reached the module):
  refused `OutcomeUnknown` + audited `claim_refused/open_write_key`, unless it is the deferred execution's own attempt
  or a human `confirm_resend`. DB test `an_expired_claim_with_a_recorded_write_key_is_never_resent` (ledger 25/25).

**P0 — monthly execution lease has an owner token** (`corporate_chek_monthly`): `exec_token uuid`; `claim_exec` →
`Option<token>`; `save_plan` (also renews), `renew_exec` (the last fence right before the submit; lost → dispatch
released `failed`, nothing sent), `set_state_on(Some(token))`, `close_on`, the attempt bump and `release_exec` all
require the token and a live lease. DB test `db_a_run_that_lost_its_lease_is_fenced_out`: A loses the lease, B takes
it, A can no longer store a plan, pass the fence, record a state, close or release B's lease; B can.

**P1 — relink has no age cap**: `relink_unlinked_v2` scans any age, fairly (`relink_checked_at` stamped per ask,
`ORDER BY relink_checked_at NULLS FIRST`), backoff = idle/10 clamped 5 min…1 h. Column added to the ledger DDL.

**Retail native day — first live proof** (eco COPY, conn 3, company 2; soliq stub `C:\aiba\_e2e\soliq-stub.js` +
`soliq-cheques.json`; the e2e tenant's `soliq_module_url` = the stub).
- Native path fixes found live: the relay's `GET enums/…` is not run by the native Connector (QUERY only) → on native the
  backend skips its enum reads, the cheque-document plan and the relay payload audits; the module checks enums against
  `META1C_WRITE_ENUM`. The dry run now ASKS the module builder (pure) and shows its 422 as blocker
  `native_builder_refused` (`<code>: <detail>`) plus a `native` preview (steps, expected, members, warnings). On native
  the sent report IS the day (`report_is_day`): a re-send / dry run after it answers `already_written` (before: the 3.0
  «report first, cheque next» logic reported our own report as «not AIBA's»).
- Test data: the eco test item «E2E retail goods» is kind «Товары» (stock 1010, no income/expense in the register) →
  `accounts_unresolved`, correctly. Proof uses «ГОЛУБИКА СВЕЖАЯ» (Готовая продукция: 2810 / 9010.1 / 9110.1, VAT 6410.1).
  eco has NO «ВидыОплатОрганизаций» elements → card/mixed days cannot be proven on eco (blocker `card_kind_unresolved`).
- **2026-11-21, cash, 2 cheques, 168000, Live** → «Отчет о розничных продажах» 0000-000001 posted, one module write,
  dispatch `sent`. Movements = plan: Дт5010/Кт9010.1 150000, Дт5010/Кт6410.1 18000 (+ Дт9110.1/Кт2810 0 — cost, no
  stock in the copy). Re-send and dry run → `already_written`. (`corp\retail-1121-live.log`.)
- **2026-11-24, Queue (computer online)** → 0000-000003 posted, re-send `already_written` (`corp\retail-1124-queue.log`).
- **Crash between module accept and link** (2026-11-22, `retail-crash.ps1`, `AIBA_DEFERRED_FAULT=before_link`): row
  pending + key recorded; restart → re-send 409 «yozilmoqda»; reconciler relinked by the exact key (one module write).
  That write then failed «deadline_passed — nothing was started»: the connector leases THROUGH the backend, the crash
  killed the backend mid-lease-reply, the lease expired after 5 min, the Live 3-min deadline had passed. Safe outcome.
  Found: the retail module key was per generation (`<doc>:g<gen>`), so the retry got the same failed write back forever.
  Fix: key = `native_attempt_key` `<doc>:g<gen>:a<dispatch attempt>` (an open attempt is never re-claimed, so recovery
  keeps its key); the generation (`native_write_key`) stays the reservation owner. Retry → `…:g1:a4` → 0000-000002
  posted, exactly one report on 22.11 in 1C, movements Дт5010/Кт9010.1 200000, Дт5010/Кт6410.1 24000.
- **Kanstik clone** (conn 5, trade configuration: one report per cheque, `СчетУчетаБУ/СчетДоходовБУ` columns, cash
  account 50.10): the module builder refuses explicitly (422 `account_missing` «Kassa hisobi 5010 … yo'q — hech narsa
  yozilmadi»); the backend stops earlier on unresolved item/accounts. Nothing written. A configuration-level refusal
  (`schema_unknown` by shape) is the better target — open.

**Module retail P1s** (`retail_day.rs`): explicit `price` reconciled with qty × price vs gross (`line_price_mismatch`);
every cheque needs a `total` (`member_total_missing`) and they must add up to `total` (`members_total_mismatch`);
request `currency` — absent/UZS only, anything else `currency_unsupported`. Members echo `{key, number?, total}`. The
backend now sends each cheque's number and total and `currency: "UZS"`. Module tests 892.

**Shared per-cheque reservations** (GPT Q2; `fiscal_reservation.rs`, table `km.fiscal_cheque_reservation`, DDL in
`tenant_bootstrap.sql`): key `ofd:<TERMINAL>:<PAYMENT_NO>` (trimmed, upper-cased) — the Soliq/OFD identity both the
retail feed and corporate cheques carry; revision (FNV-1a of id/number/total), amount (tiyin), source, owner, state
`held|written`. Retail native: all of a day's cheques reserved in ONE transaction before the dispatch row opens (owner
= the generation); taken → `cheque_reserved_elsewhere` (+ `reserved[]`), missing identity → `cheque_identity_missing`;
the dry run checks read-only; `written` on landing; a released day moves/deletes older generations' rows. Corporate
monthly admission reserves its members' `ofd:` keys in the same transaction (closing/cancel/written kept in step;
`km.corporate_chek_reservation` unchanged). Tests 103 (fiscal_reservation 6, fiscal_cheque_days 36, corporate).
Live: the 22.11 cheque re-imported under 23.11 → dry and real `cheque_reserved_elsewhere`, no write, no dispatch row
(`corp\retail-reserve-conflict.log`).
Open: the key is tenant-wide — a cheque one company SOLD and another company of the same tenant BOUGHT with its
corporate card would block the buyer's monthly report (question to GPT: scope by company/role?). Per-cheque corporate
sends (`corpchek:<pk>`) do not reserve in the shared table yet; corporate cheques without a terminal get no shared row.

**Open (retail):** offline Queue admission (freeze + defer, in progress), multi-terminal merge, card/mixed days on a base
with payment kinds, returns (refused `native_refund_unsupported`), cost-of-sales and card legs in `expected`, durable
retail plan (expected/org/members stored before the submit like monthly).

## D70 — GPT's D69 review: claim-token origin, frozen membership, atomic admission, inventory proof (2026-12-03)

GPT accepted D69 provisionally. Answers:
- **Q1, reservation scope.** Identity = tenant + company + accounting role (`sale` | `purchase`) + fiscal source +
  canonical cheque id.
  - Retail (individual or aggregated) is the sale side.
  - Corporate per-cheque, card advance and monthly share the purchase side.
  - Never add terminal, warehouse, base or report type as ownership dimensions.
  - Verify that TERMINAL + PAYMENT_NO is unique in the provider's contract.
- **Q2, Live deadline vs lease.** Keep the 3-minute Live deadline.
  - Recover unacknowledged leases sooner only when it is provable that nothing started.
  - Never reclaim acknowledged commands on a shorter timeout.
  - Retry stays an explicit action.
  - Direct module→Connector transport is deferred to the resilience milestone.
- **Q3, configuration checks.** Capability checks run up front, with distinct codes:
  - `configuration_unsupported`: the structure or capability is absent;
  - `account_missing`: the structure is supported but a mapping is missing;
  - `schema_unverified`: metadata is unavailable;
  - `configuration_revision_changed`.

Review findings:
- **P0:** the record step reads the current claim token instead of the caller's original one, so a stale worker could
  take over a newer claim.
- **P0:** `reserve_exactly` lets a generation change its membership.
- **P0:** reservation, write history and dispatch admission are separate operations, so a crash can orphan
  reservations.
- **P1:** the source revision covers only id + number + total.
- **P1:** duplicate claim keys are silently deduplicated.
- **P1:** uncertain-state updates are not fenced on base + claim.

Revised retail order:
1. fencing/reservation fixes;
2. durable retail plan;
3. genuine offline Queue;
4. card/mixed;
5. multi-terminal;
6. returns (parity gaps recorded, never blocking VED);
7. VED.

**Inventory proof (GPT §3), live on the eco COPY.** The D69 cost line was 0 because ГОЛУБИКА's stock on 2810 is
153028 units at sum 0. Isolated item instead:
1. `inv-seed.ps1` posted ПоступлениеТоваровУслуг 0000-000528 on 25.11, creating «AIBA_REWRITE_E2E stock item» inline
   (kind «Товары на складах»). Movements: 10 units Дт2910/Кт6010 500000 and Дт4410.3/Кт6010 60000.
2. A 26.11 cheque sold 4 units for 320000. The dry run takes accounts from the register (2910 / 9020.1 / 9120.1),
   not base practice.
3. Live → ОтчетОРозничныхПродажах 0000-000004, posted:
   - Дт9120.1/Кт2910 200000 for 4 units (real cost of sales);
   - Дт5010/Кт9020.1 285714.29;
   - Дт5010/Кт6410.1 34285.71.
4. Stock after: 6 units / 300000. The re-send returned `already_written`.
5. Note: a new item resolves only after the catalog delta sync. The first list showed `nomenclature_unresolved` until
   the sync it spawned had landed.

Logs: `corp\inv-seed-i1.log`, `corp\retail-1126-*.log`, `corp\inv-1126-movements.log`.

**Card payment kinds on native bases.**
- No test base has any `ВидыОплатОрганизаций` row: conns 1, 2, 3, 7 and 8 are empty; 4, 5 and 6 have no catalog.
- `paykind-seed.ps1` created «AIBA_REWRITE_E2E card» (ТипОплаты ПлатежнаяКарта, account 5720) inline, inside an
  UNPOSTED carrier ОтчетОРозничныхПродажах 0000-000005 dated 01.10.2026 (residue).
- Found: `ved_onec_schema::fetch_table_options` falls back to the relay's `GET catalogs/…`, which the native Connector
  never runs. Every live catalog list on a native base was empty, so retail answered `card_kind_unresolved`.
- Fix: on a native base, `fetch_catalog_query` reads `Справочник.<catalog>` through a QUERY (`refs: guid`). The
  catalog name is validated as an identifier. If 1C refuses the `ЭтоГруппа` field (catalog without groups), the query
  is retried without it. `adapter_rows` is shared with the relay path.
- Unit test: `a_native_catalog_query_reply_reads_as_options`.

**Claim-token origin (P0 1).**
- New `prixod::dispatch_pending_claim` (and kirim `dispatch_pending_claim` / `dispatch_pending_ctx_claim`) returns the
  ledger claim's token; `dispatch_pending` delegates to it.
- `PrebuiltV2.claim_token: &str` is REQUIRED, so the compiler lists every sender. Each sender passes the token from its
  own preceding claim:
  - sotuv `run_step_v2`; kirim sotuv `native_step`;
  - avtoprovodka_native via `Receipt.claim_token`, from both callers;
  - corporate_chek СФ, avans and advance-native; corporate monthly; retail report; kansler bank.
- `sotuv::record_write_key` records the key only with `claim_token = <caller's token>` and exactly 1 row. An empty token
  is refused. The link UPDATE is fenced on the same token. Nothing reads the row's current token any more.
- Deferred runs need no change: `claim_reclaiming` returns the preparing claim's new token.
- Behaviour change: kirim avtoprovodka's native path no longer sends after a failed claim (empty token, nothing
  recorded, nothing sent). Its relay path is unchanged.
- DB test: `prixod_write_key_only_under_the_senders_own_claim`. A's token is refused after B's claim, B's records, then
  B's is refused after a takeover. Tests: prixod 65, fiscal_cheque_days 41.

**Reservations, admission, revision (P0 2/3, P1, Q1).**
- **Frozen membership.** `reserve_on` never deletes or merges. The same owner with an identical set is idempotent; a
  different set is refused with `membership_changed` (added / removed / changed). A changed day needs
  `succeed_generation`, in one transaction that:
  - locks the write row;
  - re-checks the generation;
  - refuses while any cheque or report dispatch row of the day is pending, uncertain or sent in any base, or any held
    cheque is written;
  - then bumps the generation and releases the old generation's held rows.
- **Atomic admission.** `admit_native` commits the write record, the generation check, the dispatch claim and the
  reservations together. `write_ledger::claim_in` runs the claim in the caller's transaction; a refusal's audit row
  rolls back with it.
- **Revision.** `cheque_revision` covers id, number, total, the cash/card split, and per line the name, ИКПУ, package,
  quantity, sum, price, VAT and rate.
- **Duplicates.** Identical duplicate keys merge; conflicting ones are refused (`ConflictingDuplicates`).
- **Uncertain fence.** `write_ledger::mark_uncertain_claimed` touches only that base's row under the caller's claim
  token.
- **Scope.** The identity is (company, role `sale`|`purchase`, cheque key). DDL adds `role` and backfills it from
  `source`; the unique index is built before the old primary key is dropped. Retail = sale; corporate monthly =
  purchase. A sale and a purchase of one cheque both pass; two sales in one company are refused.
- Tests: fiscal_reservation + fiscal_cheque_days + corporate_chek + onec_deferred 121/121, ledger DB 25/25.

**Genuine offline Queue (order 03), live.**
- When the computer is offline (native base, Queue):
  - The dry run answers `computer_offline` with `can_queue` and admits nothing.
  - The write runs `admit_offline` (local checks only), then `admit_native` with a deferred operation. One transaction
    holds the operation with the frozen membership (day, terminal, warehouse, doc, generation, total, each cheque's
    key, revision and amount), the claim `deferred:<op>` and the `sale` reservations.
  - The answer is `queued`; a re-send returns 409.
- On reconnect, `onec_deferred::execute` runs `Section::Retail`, which calls `send_deferred`. It reloads the day and
  compares doc, generation and each cheque's key, revision and amount.
  - **Same:** `write_resolved` in Queue mode, under the module key `deferred:<op>`.
  - **Different:** the dispatch row is failed first, then in one transaction the operation closes as `conflict` and its
    held cheques are released.
- Live proof (`retail-offline.ps1`, `corp\retail-offline*.log`), with my own native supervisor stopped:
  - 28.11 and 29.11 were queued while offline; each held its cheque and opened `deferred:<op>`.
  - The 29.11 cheque was then re-imported at 160000.
  - Computer back: 28.11 → ОтчетОРозничныхПродажах 0000-000007, posted (Дт9120.1/Кт2910 50000 for 1 unit,
    Дт5010/Кт9020.1 71428.57, Дт5010/Кт6410.1 8571.43). Its reservation is `written`.
  - 29.11 → operation `conflict` («revision_conflict … o'zgargan: ofd:E2E-RT1:RT1129-1»), dispatch failed, reservation
    released, 0 module writes.
- Not covered: the card-kind setting is not frozen. A queued day that comes back `blocked` keeps its cheques held, as a
  failed online write does.

**Card/mixed day (order 04), live.**
- 27.11: three cheques — cash 160000, card 80000, mixed 40000 cash + 120000 card. Total 400000 = cash 200000 + card
  200000.
- ОтчетОРозничныхПродажах 0000-000006, posted:
  - Дт9120.1/Кт2910 250000 for 5 units;
  - Дт4090/Кт9020.1 357142.86;
  - Дт4090/Кт6410.1 42857.14;
  - Дт5720/Кт4090 200000 (card, the payment kind's account);
  - Дт5010/Кт4090 200000 (cash).
- The re-send returned `already_written`. Stock after all sales: 0 (10 in; 4 + 5 + 1 out; cost exact).
- FINDING: on a day with a card part, 1C routes revenue, VAT and both payments through 4090. The module's `expected`
  (Дт5010/Кт9020.1, Дт5010/Кт6410.1) has the right net per account but the wrong leg shape. The card leg and the cost
  leg are not predicted at all (`expected_card_unasserted`, `expected_partial`). Asked GPT whether `expected` must be
  exact legs or net per account.

**Residue (eco copy):**
- ПоступлениеТоваровУслуг 0000-000528 and item «AIBA_REWRITE_E2E stock item»;
- payment kind «AIBA_REWRITE_E2E card» and its unposted carrier ОтчетОРозничныхПродажах 0000-000005;
- ОтчетОРозничныхПродажах 0000-000004, 0000-000006 and 0000-000007.

## D71 — GPT's D70 reply: safety corrections, exact legs + post-write reconciliation, durable plan (2026-12-07)

GPT's D70 answers: exact legs (net per account only as a secondary check); cost is 1C's, verified after posting; freeze
the card kind; a blocked queued day stays held as «action required» (retry / cancel, no auto-expiry); the plan is
persisted before submit.

**Safety corrections (backend, `fiscal_cheque_days.rs`, `onec_deferred.rs`, `fiscal_reservation.rs`):**
- P0: a queued day that changed is closed in ONE transaction, fenced to the executing attempt (operation row
  `FOR UPDATE`, attempt number + claim token): dispatch row failed, operation `conflict`, reservations released. A stale
  attempt changes nothing (`onec_deferred::close_attempt`).
- P1: the deferred write is built from the snapshot its send validated, never a second read of the day.
- P1: `reserve_on` takes `pg_advisory_xact_lock(hashtextextended('fiscal_reservation:' || owner, 0))` first, so two
  FIRST reservations of one owner with disjoint cheque sets cannot both pass.
- P1: the reservations migration is one transaction behind a DDL advisory lock and fails closed (old key kept, error
  reported). `admit_native` refuses when the schema is not ready.
- Q3: a queued day refused for a fixable reason is `blocked`: cheques stay held, the list shows `action_required`.
  The accountant retries (the SAME operation, its frozen membership) or cancels (cheques freed). No auto-expiry.
- The card payment kind is frozen at queue admission (`frozen_day.card_kind_id`). Changed since → `card_kind_changed`,
  blocked, action required.

**Exact legs (module `retail_day.rs` + backend):**
- The backend reads both routing accounts through QUERY (`fiscal_retail_reconcile::routing_accounts`): the chart's
  predefined `РасчетыСРозничнымиПокупателями` (4090 on eco) and the card kind's `ВидыОплатОрганизаций.СчетУчетаРасчетов`
  (5720). They go into the request as `settlementAccount` and `card.account`. Unread or empty → `card_accounts_unresolved`.
- The module refuses a card day without both accounts (`card_accounts_unresolved`) and checks both against the chart.
  Expected for a card day: Дт settle / Кт income and VAT; Дт cash / Кт settle (cash part); Дт card / Кт settle. A
  cash-only day: Дт cash / Кт income and VAT.

**Post-write reconciliation (`fiscal_retail_reconcile.rs`):**
- After a posted native report, every movement of `РегистрБухгалтерии.Хозрасчетный` for that registrar (number + day,
  kept to the exact ref) is aggregated per (Дт, Кт) and compared with `expected` (±0.01).
- Cost of sales: each sold line's (expense, stock) pair must be present with the sold quantity; any sum (1C's).
- A missing leg, another amount or an extra leg is a mismatch: `reconcile: {checked, ok:false, review:true}`. It never
  undoes the write. Not checked yet: a landing the reconciler recovers later (uncertain → sent).

**Durable plan (GPT order 02):** `admit_native_planned` stores the attempt's plan on `km.dispatch_attempt.body` (+
`body_hash`) in the SAME transaction as the claim and reservations: the module request (membership, payment split, card
kind + routing accounts, per-line accounts, org, warehouse), the built document, the expected legs, the cost pairs.

**Live proof (eco copy, conn 3):**
- Stock: ПоступлениеТоваровУслуг 0000-000529, 5 units at 50000.
- 30.11 (RT1130-1 cash 80000 1 unit; RT1130-2 cash 40000 + card 120000, 2 units) → ОтчетОРозничныхПродажах 0000-000008,
  posted. `reconcile: {checked:true, ok:true, movements:5, mismatches:[]}`:
  - Дт4090/Кт9020.1 214285.71; Дт4090/Кт6410.1 25714.29; Дт5010/Кт4090 120000; Дт5720/Кт4090 120000;
  - cost Дт9120.1/Кт2910 150000 for 3 units.
- Plan row: attempt 1, kind `retail_day_plan`, 4 legs, 4090 / 5720, cost pair, 64-char hash. Re-send: `already_written`.

Tests: accounting (reconcile, reservation, cheque days, deferred, corporate) 131; module 893.
Logs: `C:\aiba\_e2e\corp\retail-1130-live.log`, `retail-1130-plan.log`, `inv-seed-i2.log`, `d71-test.log`.

**Residue added (eco copy):** ПоступлениеТоваровУслуг 0000-000529; ОтчетОРозничныхПродажах 0000-000008.

## D72 — GPT's D71 reply: frozen-plan retry, authorized rebuild, durable post-landing verification, the 7 findings (2026-12-09)

GPT D71 (provisionally accepted) answered both questions:
- A late landing is reconciled against the ORIGINAL stored plan of the exact landed write, in the shared path, with its
  own durable status.
- A retry reuses the frozen plan; a rebuild is a separate, explicitly authorized action.
It also listed 7 findings. All are done.

**Shared post-landing verification (`crates/accounting/src/modules/write_verification.rs`, new).**
- One row per (document, target, base, attempt) in `km.write_verification` (also in `tenant_bootstrap.sql`):
  `pending`, then `verified` / `partial` / `mismatch`, or `unavailable`.
- An `unavailable` read is retried with a backoff (1 min doubling to 1 h, at most 20 tries). It never fails the landed
  write and never causes another document.
- The plan checked is the one the exact landed attempt stored (`km.dispatch_attempt.body`, found by the attempt's claim
  token: the send's own token, or the dispatch row's current one for a late landing). It is never the document's latest
  plan.
- Immediate landing: `native_report` calls `write_verification::check` (in place of the D71 direct reconcile).
- Late landing: the shared v2 reconciler (`bank_posting_write::reconcile_v2_one`) calls `fiscal_cheque_days::stamp_landed`
  for `1c_retail_report` rows. That marks the generation's cheques written, then checks the posting. Its tick also runs
  the due verifications (`write_verification::run_due`).
- The day list shows each report's latest verification (`verification`).

**Frozen-plan retry and authorized rebuild (`fiscal_cheque_days.rs`).**
- The plan now carries:
  - `generation`;
  - `claims` (the source revision snapshot: key, revision, amount per cheque);
  - `config` + `config_rev` (warehouse, currency, cash account, operation, settlement account, card allocation,
    per-line accounts);
  - `orgRef` (from the module);
  - the module's steps, expected legs, members and warnings;
  - cost legs per item and warehouse;
  - `rebuild_of` for a rebuilt plan.
- `latest_plan(doc, base, generation)` finds the generation's frozen plan. When there is one, `native_report` re-sends it
  unchanged (no module build) — a new attempt, the same plan hash.
- `plan_drift` compares the day as it would be planned now with the frozen plan (request keys and the cheque
  revisions). Any difference refuses the write and the dry run with `plan_changed`
  `{plan_hash, attempt, changed}`.
- Only `rebuild_from = <that plan_hash>` rebuilds — and only while it is the generation's latest plan and its write is
  closed with nothing written. The day moves to its next generation (`succeed_generation`: new marker, cheques
  re-reserved) and is planned afresh. The new plan keeps `rebuild_of {generation, plan_hash, by, at}`.
- A queued day blocked by `plan_changed`: cancel the operation, then rebuild online. Rebuild is not offered inside a
  queued operation.

**The 7 findings.**
1. P1 card kind only compared by GUID.
   - The routing accounts read for a kind are remembered per base (`km.fiscal_card_routing_seen`).
   - A day queued offline freezes them (`settlement_account`, `card_account`).
   - When the computer is back, `send_deferred` reads them live; changed = `card_routing_changed`, action required.
   - Online writes freeze them in the plan, so a retry with changed routing is `plan_changed`.
   - Other acquiring attributes of the kind are not frozen.
2. P1 plan lacked the source revisions, configuration revision and orgRef: added (above).
3. P1 cost checked by account pair only.
   - `fiscal_retail_reconcile.rs` now reads `РегистрБухгалтерии.Хозрасчетный.ДвиженияССубконто` (12 columns: registrar,
     Дт, Кт, sum, quantity, organization, Дт and Кт subconto 1–3).
   - Cost is checked per (Дт, Кт, item, warehouse) by quantity. A cost row of no planned item is a mismatch.
   - If the stock account keeps no warehouse, the item alone is checked and "warehouse" is not_inspected.
4. P1 payment kind not checked for deletion or organization.
   - The kinds query reads the deletion mark and `Владелец.ИНН`. Deleted or another organization's kind = blocked.
   - LIVE FINDING: eco's `ВидыОплатОрганизаций` has NO `Владелец` («Field not found "ВО.Владелец.ИНН"»). The read
     retries without it (`no_owner_field`), so the organization of a kind cannot be checked on such configurations.
5. P2 currency.
   - The module requires `currency: "UZS"` (`currency_missing` otherwise) and always writes `ВалютаДокумента` by
     code 860. A supplied `currencyId` is ignored with a warning.
   - The backend no longer sends `currencyId` and no longer blocks native days with `currency_unresolved`.
   - The relay path still writes the resolved currency id at 1/1 (open, outside the native scope).
6. Retry of a blocked queued day replaced the frozen card kind.
   - `retry_queued` compares the frozen settings (card kind, its settlement and own account) with today's.
   - Any change = 409 `settings_confirmation_required` with `changes [{field, from, to}]`.
   - The accountant's `confirm` must be exactly those changes. The authorization `{by, at, changes}` is kept on the
     operation in the same statement that re-freezes the values.
7. `ok:true` claimed too much. `reconcile` now returns `status` `verified` / `partial` / `mismatch` / `unavailable` with
   `inspected` / `not_inspected`:
   - inspected: legs, amounts, cost quantity by item, warehouse, organization (when the plan has orgRef), acquiring
     analytics (when the card account posts the payment kind in a subconto);
   - `inventory_valuation` is never inspected (1C's cost sum), so a real read is at best `partial`;
   - an empty registrar is `unavailable`, not `mismatch`.

**Tests.** Backend D72 subset (reconcile, reservation, cheque days, deferred, corporate, write_verification) 140/140 with
the ledger DB (`C:\aiba\_e2e\corp\d72-test.log`). Module 894 passed, 1 ignored (`d72-module-review.log`).

**Live (eco copy, conn 3; `C:\aiba\_e2e\retail-d72.ps1`, logs `C:\aiba\_e2e\corp\d72-*.log`).**
Setup: stock receipt 0000-000530 (10 units); a second payment kind «AIBA_REWRITE_E2E card 2» via the unposted carrier
0000-000009.

| Case | Day | What happened | Result |
|---|---|---|---|
| verify | 01.12 | Written live. | ОРП 0000-000010. Verification row `partial`, 5 movements, 0 mismatches. Inspected: legs, amounts, cost_quantity_by_item, warehouse. Not inspected: organization (the module pins no org), acquiring_analytics (5720 carries no kind), inventory_valuation. Cost 1 unit = 50000. |
| retry | 02.12 | Attempt 1 refused by the dev fault (`hang?at=write&fail=true`); attempt 2 re-sent the same frozen plan. | ОРП 0000-000011. Both attempts carry hash `fe92e37336eb…`. Verification of attempt 2 `partial`. Reservation `written`. |
| rebuild | 03.12 | Attempt 1 refused; the settings' card kind changed to «card 2». The dry run and the plain write were both blocked `plan_changed` («o'zgargan: card», hash `3e3cb6ab…`); the write with `rebuild_from` went through. | Generation 2, new plan with `rebuild_of = 3e3cb6ab…`, ОРП 0000-000012, verification `partial`, reservations moved to `:g2`. Settings restored. |
| late | 04.12 | The 1C write hung 250 s (dev fault `fail=false`), past the module's deadline: answer `uncertain`, dispatch `uncertain`, reservation `held`. | 850 s later the shared v2 reconciler marked it `sent` (ОРП 0000-000013). `stamp_landed` marked the reservation `written` and verified the posting against attempt 1's plan (the landed write id): `partial`, 0 mismatches. |

**Residue added (eco copy):** ПоступлениеТоваровУслуг 0000-000530; carrier ОРП 0000-000009 and the payment kind «AIBA_REWRITE_E2E
card 2»; ОРП 0000-000010, 0000-000011, 0000-000012 and 0000-000013.

**Open for GPT.**
- The reconcile refinements beyond the spec: the `ДвиженияССубконто` source, the rule for a card account that posts no
  payment kind, and warehouse detection.
- Organization compatibility where kinds have no owner.
- The relay path's currency id.

GPT's D72 reply (accepted provisionally):
- All three refinements approved.
- An unchecked kind organization is reported as unverified.
- The relay currency at 1/1 is an accounting-correctness item: fix before release.
- The other acquiring attributes are completed with multi-terminal.
- The 850 s late landing is recorded for the performance milestone.
- Two fixes in `write_verification` (done in D73).

## D73 — Multi-terminal native retail day (GPT order 02); phase 0 backup; D72 follow-ups; VED scoping (2026-12-09)

**Contract.** On a native base ONE ОтчетОРозничныхПродажах is written per organization × warehouse × day (the module's
duplicate guard), so a day whose warehouse has cheques from several fiscal terminals is ONE combined report:
- revenue and VAT of all terminals combined;
- cash combined;
- each terminal's card part a separate acquiring allocation with that terminal's own payment kind.

The relay path is unchanged (per terminal).

**Module (`retail_day.rs`).**
- The request takes `payments: [{terminalKey, kindId, account, sum}]`. The legacy `card` object is byte-identical.
- Both given = `payments_ambiguous`. A bad entry = `payment_invalid`. cash + Σ payments off by more than 0.01 from the
  total = `payments_unbalanced`.
- One Оплата row per allocation, in request order.
- `expected`: Дт settlement / Кт income and VAT; Дт cash / Кт settlement; one Дт account / Кт settlement leg per
  allocation (two on one account stay two legs).
- Module tests: 901.

**Backend (`fiscal_cheque_days.rs`).**
- Grouping:
  - `DayGroup` has `cheque_terminals` and `terminals` (each terminal's card part).
  - `merge_native_terminals` turns 2+ terminals of the same day + warehouse + refund flag into one group `*`
    (`NATIVE_ALL_TERMINALS`), with lines merged by the same key as per-terminal grouping.
  - Merged only on native bases (`load_days` reads the path once: `DaysCtx.native`); the list, the write and
    `send_deferred` agree.
  - A one-terminal day keeps its per-terminal group and doc id.
  - `native_multi_terminal_unsupported` is gone; refunds stay refused.
- Settings: `terminal_card_kinds [{terminal, card_kind_id, card_kind_name}]` (jsonb, default empty; a body without it
  keeps the stored ones). The effective kind = the terminal's mapping, else the default.
- Each terminal with a card part:
  - its kind is resolved (`card_kind_unresolved` names the terminal);
  - routing is read once per kind;
  - one allocation sends `card` (as today), several send `payments`.
- Offline Queue:
  - a `*` day freezes `terminal_card_kinds` with each kind's last-seen routing;
  - `queued_settings_changed`, `send_deferred` and `retry_queued` compare per terminal; changes name the terminal.
- Reviewer fixes:
  - an unknown write path refuses retryably (`require_path`; previously it could close a queued `*` day as a conflict);
  - the 1C verdict counts the day's combined report for every terminal;
  - `take_over_terminal_days`: a terminal's day closed with nothing written gives its held cheques to the `*` day
    (the `succeed_generation` rule);
  - the list's write order is `!native`.

**D72 follow-ups (GPT D72 reply).**
- `write_verification::latest` filters by base.
- `record_missing`: a landed write whose verification row was never recorded gets one against its landed attempt, from
  the reconciler tick (`any_due` sees it).
- `Routing.org_checked`; the request carries `kindOrgChecked`. When it is false, the verification lists
  `payment_kind_organization` as not inspected (`verified` becomes `partial`).

**Phase 0 (no git write).**
- `C:\aiba\_e2e\backup-uncommitted.ps1` + `backup-verify.ps1` → `D:\aiba_backups\20261209-131059` (581 MB):
  - per worktree: HEAD + branch, status, the tracked patch, every untracked file;
  - bundles of every local-only commit (backend 671, frontend 584, module 9, native 3; all `git bundle verify` ok);
  - docs and the E2E harness (secrets excluded; one `.env` copy found and overwritten);
  - `MANIFEST.sha256` (1706 files).
- Restore test: shared clones under `D:\aiba_restore_check`; patch applied onto HEAD, untracked copied; every
  changed/untracked file equal by SHA-256 (backend 53, native 128, frontend 253; module 20 with 1 file an agent was
  editing).
- `INTEGRATION_PLAN.md`: the commit series per repo, trial merges in throwaway clones (backend 17 conflicting files,
  frontend 21, module 6, native 0), the guarded recipe (temp index + commit-tree + update-ref) and the test gates. It
  waits for the owner's authorization.

**VED (order 04) scoping.** See `VED_NATIVE_PLAN.md`.
- Blocker: every next VED payload sends `_idempotencyMarker`, which the module refuses — no VED write can succeed
  natively today.
- Also: new НомераГТД are refused; an extra СФ step is added on native; no offline deferral; late landings
  half-recorded.
- Harness: `ved-stub.js` on :18192 (`control.tenants.ved_module_url` wired), `ved-survey.ps1` (read-only).
  Recommended base: the eco copy (services, then realization, then import receipt); signum second for imports.

**Tests.** Backend subset 152/152 with the ledger DB (`C:\aiba\_e2e\corp\d73-test.log`). Module 901.

**Live (eco copy; `C:\aiba\_e2e\retail-d73.ps1`, logs `C:\aiba\_e2e\corp\d73-*.log`).** RT1 books with «AIBA_REWRITE_E2E
card», RT2 with «card 2». Stock: receipt 0000-000531 (10 units).

| Case | Day | Result |
|---|---|---|
| combined | 05.12 | One group `*` [RT1, RT2], total 240000 (cash 40000, card 200000). ОРП 0000-000014. 1C Оплата: 40000 «card» + 160000 «card 2» (two allocations). Expected: two 5720/4090 legs. Verification `partial`, 6 movements, 0 mismatches. Not inspected: organization, acquiring_analytics, inventory_valuation, payment_kind_organization. Both terminals' cheques `written` under `*`. Re-send: `already_written`. |
| overlap | 06.12 | RT1 written alone (ОРП 0000-000015). RT2 cheque added → the day became `*` → dry run and write refused `cheque_reserved_elsewhere` (names RT1 and the fix). No second report. |
| queue | 07.12 | Computer offline: `computer_offline` / can_queue, then `queued`, frozen per-terminal kinds + routing (4090/5720). Back online: deferred op `done` in 55 s. ОРП 0000-000016 with two allocations, verification `partial`, cheques `written`. |
| late | 08.12 | Two terminals; the 1C write hung 250 s → `uncertain`, cheques `held`. The shared reconciler marked it `sent` 850 s later (ОРП 0000-000017). Verification of the landed attempt 1 `partial`, both terminals' cheques `written`. |

**VED blocker 1 fixed.** `onec_write_v2::body_from_relay` drops `_idempotencyMarker`: the module stamps its own marker and
refused any body carrying one. The writer's token stays in Комментарий. Platform tests 14/14.

**Known limits (documented).**
- A day queued for one terminal before its day became combined closes as a conflict (its cheques freed).
- A module without `payments` refuses a multi-allocation day (nothing written).
- The frontend shows the `*` group as the terminal «*» (no UI change yet).

**Residue added (eco copy):** ПТУ 0000-000531; ОРП 0000-000014, 0000-000015, 0000-000016 and 0000-000017.

## D74 — GPT's D73 reply: atomic takeover; VED step 1 (explicit native steps, no automatic СФ); VED services slice (2026-12-09)

GPT D73 accepted D73 provisionally (6.5/10). It decided the VED questions:
- **D-VED-1:** native atomic find-or-create of НомераГТД by verified identity.
- **D-VED-2:** never an automatic СФ. Characterize it per operation; at most one explicit invoice step.
- **D-VED-4:** both a live QUERY and the native `_duplicateGuard`, with the existing override.

**Takeover atomicity (GPT D73 finding).**
- `take_over_terminal_days` released a terminal day's held cheques in its own transaction before the combined admission.
  It is now `take_over_in`, inside `admit_native(_planned)`'s transaction (new `take_over: Option<&TakeOver>`).
- The take-over locks the terminal's write row, checks the day is still closed with nothing written, cancels its
  blocked operation (`onec_deferred::cancel_blocked_in`, the caller's transaction) and frees its held cheques, right
  before `reserve_on`. Any refusal rolls back all of it.
- `terminals_taken_over` (read-only) serves the preview.
- DB test included; 81/81.

**VED step 1 (`sotuv::NativePlan`).** `run_write_step` takes the caller's native step plan:
- `Sotuv`: byte-identical to before (document + `sf_registration_step` for ПТУ/Реализация), source `sotuv`.
- `Ved`: the document alone, source `ved` (module marker `AIBA_VED_…`). All 5 VED writers use it.
- `VedInvoice`: a СФ alone, `_fillFromBasis` from its `ДокументОснование`. The relay adapter filled a rowless СФ from its
  basis; the native host fills only when told.
- The realization's ONE invoice path is `write_sf`. On a native base it now also runs for legacy-profile companies.

Golden test: 6 VED bodies (5 documents + the realization's СФ) built from the writers' own fixtures
(`ved_fixtures/write_v2_ved_bodies.json`, copied to the module's `sync/fixtures`). The module test
`every_ved_v2_body_from_next_be_passes_plan` shows `plan()` accepts every one under `sourceApp: ved`; a relay body with its
marker is still refused.

**Invoice rules (`VED_INVOICE_RULES.md`, eco + signum evidence).**

| Operation | Invoice |
|---|---|
| Export realization | YES: one per posted realization (eco 64/64) |
| Customs-fee receipt | CONDITIONAL on company practice: eco 6/8 (AIBA's own relay writes 2/2), signum 2/6 |
| Import receipt | CONDITIONAL: eco 5/5, signum 16.5 % |
| ГТДИмпорт | NO |
| Additional expenses | CONDITIONAL; neither path ever added one |

**Tests.** The accounting subset (takeover, reservation, deferred, verification, all `ved_*`, sotuv) passes: 1580, 2
ignored (`C:\aiba\_e2e\corp\d74-test.log`).

**VED services slice, setup on the eco copy (`C:\aiba\_e2e\ved-services-seed.ps1`).**
- The customs post rule 26003 → «Божхона Тошкент ш.» (contract «основной от 01.01.2026»).
- The services profile, every value read from eco's own posted customs-fee receipts (0000-000518, 0000-000524):
  - service «таможенные пошлины и сборы», cost 9410, expense item «таможенные пошлины и сборы» (Прочие доходы и расходы),
    VAT БезНДС on 4410.4;
  - settlement 6010, advances 4310.
- `settings/suggest` found nothing ("no_fee_receipts": it reads the mirror).
- The preview of EK20260991110 (fees 10 = 412000, 12 = 103000) is `ready`.

**First native VED write (`C:\aiba\_e2e\ved-services.ps1`, log `corp\ved-services-live.log`).**
- live: EK20260991110 → ПоступлениеТоваровУслуг **0000-000532**, posted, source `ved`. Module marker `AIBA_VED_DO2JAMAQXH`
  follows the VED token in Комментарий.
- Movements: Дт9410/Кт6010 412000 + 103000, exactly eco's own fee receipts.
- dup: a second press is `already_sent` — one module write, one document.
- Right after a backend restart the existing-fee lookup answered `connector_offline` (`fee_receipt_check_failed`)
  until the connector re-attached (~2 min). That is the safe side: blocked, never "none".

**Services slice, native completeness (built on top).**
- **Invoice (D-VED-2).** `write_svc_sf`: the posted fee receipt's СчетФактураПолученный as its own explicit write
  (guard row `vedusl_sf:<ref>`, target `1c_ved_usl_sf`, `NativePlan::VedInvoice`, Queue). Rules:
  - native bases only (the relay Connector registers one itself);
  - only where the company's own practice for this customs office says so: a live count of its posted receipts since 2
    years with a СФ based on them, more than half (eco 6/8 → yes, signum 2/6 → no);
  - never a second one (a live СФ by basis is taken).

  The payload copies the company's own: the receipt's date, incoming number (act number), comment, parties and basis;
  1C fills the rest.
- **Offline Queue.** Section `VedServices` (`vs1:` revision = the declaration's content hash). A Queue write to an
  offline native base is admitted before any 1C read. When the computer is back, `send_deferred` reads the declaration
  again from the VED module (tenant resolved from the state): changed = conflict, unreadable = kept.
- **Late landing.** The shared reconciler calls `ved_services::stamp_landed` for `1c_ved_usl` (number + ref recorded).
  The guard view falls back to the dispatch row's `external_number`.
- **Live findings, both fixed.**
  1. The practice counted AIBA's own native receipts (0000-000532/533, written without an invoice), so eco read 3/6
     and no invoice was written. Now only HAND-MADE receipts count (`НЕ ПОДСТРОКА(Комментарий, 1, 1000) ПОДОБНО
     "%AIBA%"`): eco 2/3 → yes. «post» on a posted receipt resumes its invoice alone (`resume_svc_sf`).
  2. An offline Queue write (EK…112) was admitted correctly (`deferred:<op>`, row `pending`). But its first run after
     the computer came back met a 1C read failure remembered from while it was away (`fee_receipt_check_failed`),
     answered `blocked`, and the operation closed `done` with its row left `pending`. Now `send_deferred` never
     returns a blocked answer as success: only unreadable 1C behind it gives 503 (kept, asked again); anything else is
     action required (refused, row freed). The stuck test row was set `failed` by hand.
  3. The next run was correctly refused instead of closing silently, but for the wrong reason: its own `pending`
     deferred claim read as «unfinished». Inside the declaration's deferred execution its `pending` row is now its own
     claim (as the retail day treats its row).
- **Invoice live.**
  - EK…113 → receipt **0000-000534** + СчетФактураПолученный **0000-000531**, both posted. Practice «2/3»
    (hand-made receipts of «Божхона Тошкент ш.»).
  - «post» on the earlier receipts resumed their invoices alone: 0000-000532 → СФ 0000-000532, 0000-000533 →
    СФ 0000-000533.
  - Each receipt has exactly one posted invoice.
- **Accounting verification.** `verify_svc_receipt`:
  - expected = per fee line Дт its cost account / Кт the header settlement account (9410/6010);
  - checked with the receipt's organization by the shared reader, now generic per document type
    (`fiscal_retail_reconcile::movements_query_for` / `reconcile_doc`);
  - immediate answer `reconcile`. It is not yet a durable `write_verification` row: the services claim stores no plan
    body.

## D75 — VED remaining writers: reuse the existing payloads, close the relay-parity gaps in native (2026-12-10)

**Decision (owner, 2026-12-10).** No per-slice rebuild. The VED writers already go through `sotuv::run_write_step`,
which writes native on a native base (realization, import receipt, ГТДИмпорт, additional expenses, services). Their
payloads stay as built. The work is only (a) the few things the relay adapter did silently that native refuses, added
to native once, (b) test setup, (c) one live pass per writer with the accounting check.

**Relay-parity gaps found and closed:**
- **`НомераГТД` (D-VED-1).** The relay created a missing element from a plain string. Native now does the same, only
  where the field's own type is `CatalogRef.НомераГТД` (on eco the ГТДИмпорт header `НомерГТД` is a ref, on other
  configurations a string — so the backend cannot wrap it). Found by `Код` (eco's catalog has no Наименование; its
  Код holds graph 7), by exact Наименование where a configuration has no code; created on a miss inside the write's
  transaction (`RefResolver.FromText` → `Lookup` with `allowCreate`; `AllowsCreateOnMiss`).
- **`СтранаПроисхождения`.** The backend sent the graph-16 NAME; the relay minted a missing country under a made-up
  code (`УстановитьНовыйКод`). Native refused it (`no active CatalogRef.СтраныМира named or coded 'КИТАЙ'` on eco).
  Now the receipt row sends `{type: CatalogRef.СтраныМира, Код: <3-digit ОКСМ from graph 16>, Наименование,
  СоздатьЕслиНетоПусто}`; native finds by Код and creates only under that code (a country `allowCreate` without a Код
  is refused). No code in the declaration → the plain name as before. The receipt's payload guard
  (`receipt_ref_offenders`) refuses any ref without an id and any flag inside a ref; it now exempts exactly this
  shape (`sotuv::is_country_create_flag`: type `СтраныМира` + a 3-digit Код) — any other code is still an offender.
- **Mirror tables.** The ГТД duplicate check (`gtd_check_failed`) reads the sync mirror; a native base syncs only the
  tables its config lists. The e2e eco list now has `ГТДИмпорт`, `ПоступлениеТоваровУслуг`, `ПоступлениеДопРасходов`
  (production: the «1C jadvallarini yoqish» switch).

- **Realization row accounts.** Legacy mode sends only item accounts the company SAVED; the relay adapter filled
  the rest from «СчетаУчетаНоменклатуры». Native fills none (D38: accounts are the payload's), and 1C refused eco's
  realization: «Both accounts are empty». Now on a native base unsaved item accounts are the existing
  `item_accounts_unsaved` blocker in either mode (`ved_realization::accounts_needed`); relay keeps today's rule.
- **Realization header settlement accounts.** Same cause («Debit account is missing»): the relay chose them from
  «СчетаУчетаРасчетовСКонтрагентами». On a native base the payload now carries receivables 40.10 / 40.11 and
  advances received 63.10 / 63.11 fitted to the base's chart by the import receipt's fit (eco: 4010/6310, FX
  4015/6315); a chart without them is `accounts_empty` (`sale_header_accounts`). Relay unchanged.
- **Additional expenses: the row's tax cost item.** The builder put the purchase статья
  (`СтатьиЗатратНаПриобретение`) into `Товары.СтатьяЗатратНУ` on every base. On eco that column takes
  `ПрочиеДоходыИРасходы | СтатьиЗатрат`: native refused the write by type; the relay had set it empty without a
  word. Now it is sent only where the base's column type takes it (`row_statya_fits`, from the schema's column
  types); elsewhere it is dropped like any column the base lacks and reported in `dropped_attrs`.
- **kansler_ved (mgi port).** Its ГТДИмпорт and import receipt still called the relay directly
  (`onec_write::write_document_to_1c` with its own claim) — on a native base that is the fail-closed 503. Now a native
  base goes through `sotuv::run_write_step` (`kansler_ved::ved_write::native_write`: its atomic claim, the
  `NativePlan::Ved` body, the ledger row, the reconciler); the reply keeps the module's shape. Relay and 1UZ bases
  keep the relay call unchanged (1UZ needs its own system tag).
- **Catalog create on a native base.** `sotuv::create_catalog_ref` (13 callers: item, counterparty, contract,
  bank-account cards…) is relay-only (`create_ref`). The module and the native host already carry a write-v2
  `catalog.create` step (marker-stamped, so a retry is the same card) that nothing called. New
  `sotuv::create_catalog_ref_native` sends it under a `km.prixod_dispatch` claim (`1c_catalog`); VED's item-card
  create (`ved_imp_nom::create`) uses it on a native base, with the twin check as a read-only QUERY instead of the
  relay list. Then every other caller moved too, through `create_catalog_ref_any` (native `catalog.create` keyed
  `cat:<base>:<catalog>:<name>`, else the relay unchanged): EDO item cards, trade points, counterparties (Sotuv,
  bank, capital party, FX supplier), contracts (bank, FX), organization bank accounts. Their «is it in
  1C already» checks moved with them (`fetch_catalog_by_exact_name_any`, and the counterparty ИНН probe): on a native
  base a read-only QUERY (`equality_query`, refs as GUIDs, the read relay's sentinel — a query that did not run is an
  error, never «none»). Not moved: callers of `kirim::sotuv` (the mgi Sotuv copy, its own types) — its 2 creates and 2 probes, and
  kansler_bank's contract create, which goes through it.
- **Native catalog create: `Родитель`.** The first live item-card create on eco was refused by native: «Справочник.
  Номенклатура has no 'Родитель'» — the catalog write schema listed Реквизиты, Наименование, Код and Владелец, not the
  hierarchy's standard Родитель. Now a hierarchical catalog has it, and its value is looked for among the catalog's
  FOLDERS (`RefResolver.Folder`), the rule a card created inside a document already followed.
- **Customs debt transfer (KREA-46, КорректировкаДолга).** Its relay call (own CAS state machine, marker token in
  Комментарий) now goes through `run_write_step` on a native base (`customs_transfer_write::landed_of_step` maps the
  step onto the relay's `Landed`, so the marker probe and the read-back after it stay as they are; ledger target
  `1c_custmove` — the column is varchar(16); `1c_customs_transfer` was refused «value too long» live). Relay bases
  unchanged.
- **GPT on the D75 handoff (2026-12-10): provisionally accepted.** Decisions, to implement next:
  1. Legacy «sum» realization on a foreign-currency contract: refuse it (`foreign_contract_mode_required`, with an
     actionable message); never switch the company's mode automatically, never reinterpret a frozen plan.
  2. A realization that lands late (queue / lost answer): when its authorized workflow included the СФ, recovery
     resumes the invoice step automatically (exact ref → invoice → verify), through the existing operation and its
     duplicate protection; an invoice failure never re-writes the realization. Realization-only workflows: no СФ.
  Built: (1) `Blocker::ForeignContractModeRequired` (`foreign_contract_mode_required`) — native base, legacy mode, a
  contract not in сум (`legacy_refused`: foreign, third currency, у.е.; an unread currency only warns). (2)
  `ved_realization::resume_sf_after_landing`, called by the v2 reconciler when a `1c_ved_real` write lands posted:
  the same `write_sf` «post» runs (its applicability, guard row `vedsf:<ref>`, live check); linked / unposted
  documents get nothing; any failure is logged and stays resumable by «post».
  Live (eco, 2026-12-10): EK…112's realization queued while the computer was away, landed as 0000-000000000174
  (posted) and the reconciler wrote its СФ 0000-000000000171 by itself (one invoice, posted; log «invoice step
  resumed»). Legacy mode on the USD contract → EK…113 preview `foreign_contract_mode_required`; mode restored to
  contract. Tests: accounting 1549 passed (`legacy_sum_mode_is_refused_on_a_foreign_contract` new).
- **Import receipt: offline Queue and late landing.** The first offline Queue run answered `blocked`: preparing the
  receipt reads 1C live, and only the services slice had a deferral. Now `onec_deferred::Section::VedImpReceipt`
  (`vr1:` = the declaration's content hash): `ved_imp_receipt::defer_offline` admits a Queue write to an offline native
  base; `send_deferred` replays the same send under the same locks when the computer is back (a changed declaration is
  a conflict; a blocked answer is retryable only when every reason is an unanswered 1C read). The operation's own
  `pending` row is not «unfinished» inside its execution. A late landing is recorded like an immediate one
  (`ved_imp_receipt::stamp_landed`, reconciler hook on `1c_gtd_rcpt`: receipt link, document record).
  Live: EK EDO990141 queued offline (`deferred:…`), landed 60 s after the computer came back as 0000-000537 (1010/6015
  50 678 124), its ГТДИмпорт preview then ready (link recorded).
- **Customs transfer on native: its schema read.** The dry run on eco refused «1C sxemasi o'qilmadi: GET is not run by
  the native Connector»: `korr_schema` read `schema/documents/КорректировкаДолга` and two enums by adapter GET. On a
  native base it now reads the write metadata (`ved_onec_schema::live_doc_schema_raw`, refreshed on demand) and the
  enum members (`native_enum_members`: `META1C_WRITE_ENUM`, one `metadata.refresh {enums}` when missing).
  Then the write itself refused «connector_version_unknown … `_autofill` (kerak: 1.3.136+)»: the old Connector's
  version gate, a relay matter — on a native base the host takes `_autofill` as a write-v2 directive; the gate now
  runs on relay bases only.
  Then the shared write audit refused three relay-only shapes in its payload: the `КредиторскаяЗадолженность` section
  (now a known container, with `ДебиторскаяЗадолженность`), `ВидАвансаЗадолженности` (an enum member name, now a
  known scalar) and `ВалютаДокумента` = «сум» by name (on native now the base's code-860 currency by id,
  `bank_posting_write::national_currency_id`; none found → refused, never by name).
  Setup on the test tenant: `customs_act` module enabled; the act served by the soliq stub (`customs-acts.json`:
  office 27 → 26, 5 000 000, 20.11.2026); eco's own customs cards on both posts.
  Live (eco, 2026-12-10): leg 27→26 5 000 000 (20.11.2026) → КорректировкаДолга 0000-000001, posted, Дт 6990 /
  Кт 6990 5 000 000 between the two posts' cards; read-back: no mismatch; one document; a second confirm refused
  `already_confirmed`.
- Import receipt late landing (live): EDO990142 written while 1C hung 250 s → `uncertain`; the reconciler landed it
  after 910 s as 0000-000538 and recorded it («late landing 0000-000538 recorded (link, document)»); one receipt in 1C.
- **GPT on the follow-up (2026-12-10): accepted; core VED milestone closed.** Still required: (a) an UNREAD contract
  currency must refuse the realization (today it only warns); (b) the automatic invoice must rest on the original
  operation having authorized it, across restarts — today `write_sf`'s applicability (modern mode or any native
  base) is deterministic, but it is not recorded on the operation. Final-acceptance list: kansler_ved (upstream),
  customs bank payment (feed), durable VED verification, НомераГТД identity validation (a by-name reuse must check
  the element's Код), native regression suite run from a separate output directory. Next: remaining relay-only
  writers.
- **Not run live, and why:** kansler_ved — it reads each declaration live from the customs-portal upstream
  (`st.customs`, the company's certificate), which the e2e stack does not have; customs bank payment — eco's bank feed
  is not wired into the bank stub (the write is the bank writer's native Списание, proven in earlier rounds).
- **Open (pre-existing, not changed): legacy «sum» mode on a foreign contract** writes a сум document with
  КурсВзаиморасчетов 1 against a USD contract — the 1/1 GPT forbids. The contract-currency mode does it right
  (USD at the CBU rate of the release day, eco: 11911.71). To decide: block legacy on a foreign contract, or switch.

**Also.** The source-level guard test (`every_ved_writer_is_guarded_before_it_writes`) followed the services
`prepare` → `prepare_detail` split; the 1UZ guard already ran on every build path.

## D76 — VED native writers proven on five bases; the Uzbek 1.3 gaps eco could not show (2026-12-12)

**Why.** One base proves one configuration. The owner asked for KAN, signum, eco, bus («бус бизнес нур») and
AI_AgroImpexGold. Each base's values were read from its OWN posted documents (`_e2e/ved-seed-scan.ps1`,
`ved-usd-scan.ps1`, `ved-card-scan.ps1` → `ved-bases.json`); the customs fixtures were cloned per company with its
own INN and graph-7 / blank numbers (`ved-clone-fixtures.js`). bus and agro are throwaway copies in D:\aiba_testbases.

**Live result** (posted unless said; every second send refused `already_sent` / `already_in_1c`):

| | config | item card | import ПТУ | ГТДИмпорт | доп. расходы | export + СФ |
|---|---|---|---|---|---|---|
| eco | 3.0 file | ✓ | ✓ (D75) | ✓ (D75) | ✓ (D75) | ✓ (D75) |
| bus | 3.0 file | ✓ | ✓ 1010 | ✓ | ✓ | n/a — no USD buyer in the base |
| agro | 3.0 file | ✓ | ✓ 0720 | ✓ | ✓ | ✓ 4015/9020.1 + СФ |
| KAN | 1.3 PG | ✓ | ✓ 29.10/60.11 | ✓ 29.10/44.10/69.90 | ✗ 1.3 shape (below) | ✓ 40.11/90.20, cost 91.20/29.10 + СФ |
| signum | 1.3 MSSQL | ✓ | written, not posted (below) | ✓ | ✗ 1.3 shape | n/a — GRAND TRADING has no USD sale |

**Fixed (aiba-next `_wt-write-v2-be`, tests with each; 1148 VED tests pass):**
- `line_accounts::purchase_register_queries`: Uzbek 1.3 keeps `СчетУчетаБУ` + `СчетУчетаНДСПоПриобретеннымЦенностям`
  in «Счета учета номенклатуры» (no `ВидНоменклатуры`, no `СчетУчетаНДС`); no variant matched → line_account_unknown.
- `ved_realization::row_account_attr`: sale row accounts go under the base's own spelling (1.3: `…БУ`); KAN dropped
  them silently, signum got 3.0 names.
- `ved_realization::taken_sf_number`: the native Connector hands back 1C's ENGLISH «The value "X" of the field
  "Number" is not unique» — the СФ-number retry never fired (agro). Live: retried, СФ 0000-0000009/26-9 written.
- `ved_imp_receipt_core::country_catalog` + `ved_onec_schema::fetch_col_type`: the ПТУ row country type comes from the
  base's dump (1.3: `КлассификаторСтранМира`). Its codes are hand-kept, not ОКСМ (KAN: Китай «4», **«840» = Англия**),
  so on 1.3 the country is found by NAME only, never by Код, never created (the Connector refuses none / several).
- `ved_imp_gtd_core::deposit_goes_to_sum_twin`: 1.3 has `ДоговорКонтрагентаРегл` too, but every posted ГТДИмпорт of
  KAN / signum keeps the customs contract in `ДоговорКонтрагента` and 1C refuses an empty «Договор». KREA 3.0 unchanged.
- `ved_imp_gtd_core` `excise_from_stock`: 1.3 refuses a ГТД row without «Счет учета акциза»; its own rows carry the
  stock account there (29.10 = 29.10 on every row read).

**Open.**
1. **1.3 ПоступлениеДопРасходов is another shape**: the sum, VAT, Содержание and `СтатьиЗатрат` are on the HEADER;
   rows carry `СуммаТовара` (the distribution base), `Сумма` 0, `СчетУчетаБУ`. The writer builds 3.0's per-row
   `Сумма`/`СтатьяЗатратНУ`. Needs a 1.3 payload variant — not built.
2. **signum ПТУ cannot be posted over COM**: its `ОбработкаПроведения` calls the custom `ПроведениеРеализацииПакетДокументов()`
   client→server with a mutable parameter, which 1C refuses in an external connection — any COM writer, the old
   adapter included. A configuration matter (Designer), not ours on a prod clone. The ГТД posts.
3. **A manual contract pick is not checked against the document's organization**: on multi-org signum a contract of
   GRAND SIRIUS was accepted for GRAND TRADING; an unposted draft G0000000210 (signum, 30.10.2026) carries it — to be
   marked deleted by a person. 1C itself refuses such a contract at posting.
4. Each base has its own posting policy the writer meets as 1C refusals (KAN: no negative stock; signum: one item per
   document once) — correct refusals, nothing written (verified: no draft left).

**Environment notes.** C: filled up (0.1 GB) mid-run; the shared sccache (21 GB) was cleared with the owner's OK.
The native Connector's 1200 MB per-host budget holds about two ~1 GB file bases; eco was taken out of the sync while
bus and agro ran.

## D77 — «Every possible way»: the rest of the matrix, failure modes, and what each surfaced (2026-12-12)

**Asked.** The owner: test every way, make it work like clockwork, then move on. D76 left additional expenses on 1.3,
services and customs transfer off eco, and no failure-mode runs.

**Live, posted unless said (every re-send refused):**
- Additional expenses, Uzbek 1.3: KAN К0000000011/К0000000012 (Дт 29.10 Кт 60.10 + Дт 44.10 «Выделен НДС»),
  signum G0000000080 (12 000 000 spread over the 90 rows of receipt G0000000193; VAT booked; Дт 60.10 Кт 43.10).
  A second invoice for the same receipt is held as `partially_in_1c` until confirmed; the same invoice under another
  act number is refused `already_in_1c`.
- Services (customs fees): agro 0000-000263 + СФ 0000-000269 (Дт 9410 Кт 6990); signum G0000000212 written unposted
  (the 1.3 COM posting limit, D76 open 2).
- Customs transfer: agro КорректировкаДолга 0000-000001, Дт 6990 «…шахар» / Кт 6990 «…вилояти» 5 000 000; reprobe
  `written`, second confirm `already_confirmed`.
- Failure modes: (a) computer offline → import receipt admitted `pending` → second send answered «queued» with no
  second operation → Connector back → landed once (bus 0000-000012); (b) the same with the BACKEND killed while queued
  → landed once (agro 0000-000264); (c) two identical sends at the same instant → one posted, the other `busy`, one
  document in 1C (KAN К0000003016); (d) 1C refusals (stock, duplicate item, empty contract) roll back, no draft left.
- Regression: accounting 3793 / bank-posting 1376 / native Connector 915 (from a separate output directory) — all pass.

**Fixed (aiba-next `_wt-write-v2-be`, a test with each):**
- Manual contract pick vetted (`vet_manual_pick`): another organisation's contract refused (`manual_other_org`), a
  contract proven in another currency reported; an unknown currency stays the accountant's confirmation.
- Additional expenses on 1.3: the статья on the header `СтатьиЗатрат` (`statya_slot`), no row статья; the duplicate
  read in both spellings (it failed on every 1.3 send); `УчитыватьНДС` sent where the schema has it (KAN posted no VAT
  without it); settings accounts checked against the base's chart in the preview (`account_not_in_chart`, the
  Connector no longer the first to refuse); code defaults the chart lacks taken from the base's own practice and shown
  (`accounts_from_practice`); the settings PUT carries `rasch_account` / `avans_account` / `vat_account`; a receipt tied
  to its ГТД only through ГТДИмпорт.ДокументОснование (1.3: no row carries the ГТД) is found, and its guid matched by
  number AND day (numbers repeat across years).
- Services: a department is a valid cost analytic (`Субконто1`) — 1.3's 94.20 is kept by department; the picker lists
  departments (`fetch_service_items`).
- Customs transfer: the saved 4-digit account fitted to the base's chart spelling (`fit_settings_accounts`, 6990 →
  69.90 on 1.3); the read-back sums a transfer split into several entries (agro settles by documents) — was a false
  `written_mismatch`.

**Open — not built, and why it is safe today:**
1. **Offline Queue for additional expenses, ГТДИмпорт and realization.** Only the import receipt and services use the
   deferred path (`onec_deferred`). Offline, these three refuse at the live duplicate read (`dup_read_failed`) — fail
   safe, but not queued. Needs a Section each, as receipt/services have.
2. **Customs transfer on Uzbek 1.3.** Its КорректировкаДолга is another model (header КонтрагентДебитор/Кредитор,
   СчетДт/СчетКт, table `СуммыДолга`; no `КредиторскаяЗадолженность`, no `ВидАвансаЗадолженности`). The preview refuses
   it naming the three missing pieces. Needs a 1.3 payload variant.
3. Still from D76: signum ПТУ posting over COM (configuration); bus has no foreign buyer (export n/a); the unposted
   draft G0000000210 on signum to be marked deleted by a person.

**Test harness.** The soliq stub serves eco's customs act to every company: a forced scan for another company
overwrites its act (company name) — scan with `-NoForce` after seeding (`customs-transfer.ps1`).

## D78 — The offline Queue for ГТДИмпорт, realization and additional expenses (D77 open 1) (2026-12-13)

**Asked.** Close D77 open 1: these three refused offline at their live 1C reads instead of queueing.

**Built** (`onec_deferred` sections, as the import receipt and services have):
- `VedImpGtd` (`vg1:<decl hash>:<currency>`), `VedRealization` (`vz1:<sha256 of the declaration JSON>`): admitted
  offline, sent when the computer is back under the same lock, by the same person, Queue mode; a changed declaration
  is a conflict, nothing written.
- `VedDop` — **one operation per document** (owner's choice): a faktura books one ПоступлениеДопРасходов per
  (ГТД × статья × QQS), each its own dispatch row and write, and an operation's crash-safety rests on ONE write key.
  So each document is its own operation, `doc_id` = the live dispatch id `<inn>#<act>#<idx>`, the faktura and the
  group key frozen on it (`defer_frozen`). Admitted offline only when every line's ГТД is picked on the faktura (the
  groups are then computable without 1C, in the live fold's key order — tested against `group_allocations`); a line
  that needs the live AWB / truck lookup still refuses offline, saying why. The send writes its one group only, and
  only if that group is still the same document (same key at the same index) — else refused, nothing written.
- Shared: `ved_imp_receipt::deferred_outcome` (busy / unread 1C → retryable 503; a person's fix → action required).

**Two bugs the live runs caught (fixed, guarded by tests):** `same_revision` dispatched on a fixed prefix list —
`vg1:`/`vz1:` fell to the legacy comparison and every deferred ГТД / sale was refused «changed» (fail-safe: nothing
written, verified in 1C); and inside its own execution a ГТД / sale read its queue claim as an earlier send
(`already_sent` / `unfinished`). A source-level test now holds every deferred VED writer to the in-execution check.

**Live (computer offline → admitted `pending` → resend while queued: no second operation → Connector back → `done`,
one attempt each):** bus ГТДИмпорт 0000-000007 (posted); agro realization 0000-000000000378 (posted, the only new sale
that day); bus additional expenses act FR6-MULTI over two ГТД → two operations → 0000-000022 (receipt 0000-000011) and
0000-000023 (receipt 0000-000012), 1 120 000 each, posted. Accounting 3794 tests pass.

**Still open (D77 open 2):** customs transfer on Uzbek 1.3 (another document model). Next: GPT's safety asks.

## D79 — GPT's four safety asks built (D75 follow-up, final-acceptance list) (2026-12-13)

1. **Unread / unknown contract currency refuses the realization** (`ved_realization::unseen_currency_blocker`). The 1C
   contract list did not answer → `contract_currency_unread` (retryable: a deferred send waits for 1C); the contract
   not in the list or with no currency against a FOREIGN declaration → `contract_currency_unknown` (the accountant
   fills «Валюта взаиморасчетов»). A сум declaration still writes сум (warning). Applies to the contract mode and to the
   legacy «sum» mode on a native base. Live (agro, EK20260997311): buyer pointed at a contract 1C lacks → preview and
   write both `blocked [contract_currency_unknown]`, no dispatch row; restored → ready.
2. **The invoice step's authorization is recorded on the write** (`km.ved_real_doc.sf_authorized_by`, set before the
   call: the person, when the write asked to post AND the СФ is ours — modern mode or any native base; else «»). A late
   landing (reconciler) resumes the СФ only for a named author, as that author (`late_sf_authorized`), never from
   settings read later; a failed record is «» (fail-safe: «post» resumes it). Live (agro): posted sale
   0000-000000000379 + СФ 0000-0000011/26-9 → `e2e_writer`; a draft write (0000-000000000380, left in the throwaway
   copy) → «».
3. **НомераГТД identity** (`RefResolver`): a coded НомераГТД found by its Наименование alone is reused only when its
   Код is that declaration number (`gtd_number_identity_mismatch` otherwise), and is never created without a Код.
   Today's payloads send the number as text, which is looked up by Код — this closes the by-name route.
4. **Durable VED verification** (services, the VED writer with an accounting check): the expected movements are
   recorded before the call (`km.ved_services_doc.expect`); the immediate landing, the reconciler's late landing and
   the sweep (`record_missing`, a landed posted fee receipt with no row) each keep a `write_verification` row of kind
   `ved_services` carrying its own expectation (`expect` column — the VED claim stores no plan body). The VED sweep is
   its own query (only where the VED table exists), so it never stops the retail one. The expectation gained an `upto`
   leg: with an advance account 1C offsets the post's advance (Дт 6990 / Кт 4310) — allowed up to the planned total,
   absent is fine, above it is a mismatch. Live (agro): 0000-000265 (immediate, before `upto`) → `mismatch` on exactly
   that offset — the gap that led to `upto`; 0000-000266 landed late (1C hung 250 s, landed after 840 s) → row
   `partial`, no mismatch; row deleted → recreated by the sweep in ~40 s, same verdict.

**Harness fix:** `ved-clone-fixtures.js` now renumbers the export declaration's graph 7 too (the services duplicate
check keys on it; gen 3 collided with gen 2's receipt 0000-000263 — refused, nothing written).

Tests: accounting 3798, bank-posting 1376, native 805 (unit, separate artifacts dir) pass.

**Not covered:** the other VED writers (receipt, ГТДИмпорт, realization, additional expenses) have no accounting
expectation yet, so no verification row; `contract_currency_unread` is unit-tested only (the list read failing live
was not staged).

## D80 — Customs post-to-post transfer on Uzbek 1.3 (D77 open 2) (2026-12-22)

**The model, read from the bases' own postings** (KAN К0000000051 20.09.2024 and К0000000040, signum M0000000011),
not guessed: 1.3's «Корректировка долга / Перенос задолженности» has ONE table, `СуммыДолга`, and its roles are the
REVERSE of 3.0's — `КонтрагентДебитор` is the OLD holder (the rows' contracts are its), `КонтрагентКредитор` the NEW
one (the header `ДоговорКонтрагента` is its); a «Дебиторская» row posts Дт header `СчетДт` / Кт row
`СчетУчетаРасчетов`. Customs prepayments sit on 48.90, so a post transfer moves a debit balance: Дт 48.90 B / Кт 48.90
A. KAN keeps its posts as CONTRACTS of one «ГТК Руз» card; signum keeps one card per regional office.

**Built** (`customs_transfer.rs`, `customs_transfer_write.rs`):
1. **Two payload shapes, one transfer.** `KorrSchema::shape()` picks 3.0 (`КредиторскаяЗадолженность`, frozen) or 1.3
   (`СуммыДолга` and no 3.0 table) from the live schema; `build_payload_13` sends A as Дебитор with its contract and
   account on a «Дебиторская» row, B as Кредитор with its contract, `СчетДт` and `СчетКт` on the header. 1.3's blockers
   name 1.3's own fields; the row kind's enum `ВидыЗадолженности` is read by name. Both shapes post the same movement,
   so the 1C check and the movement read-back stay shared; the header/row read-back has a 1.3 QUERY in the 3.0
   columns' meaning; the marker probe is a shape-free QUERY (a reprobe needs no schema).
2. **A post is (card, contract)** (`same_post`): the scan, the live re-check and the confirm no longer call two
   contracts of one card «same card». The 1C check keeps `СубконтоДт2/Кт2` when both sides of a movement are one card
   and then matches the contract too (`is_side`); two cards stay compared by card alone (3.0 behaviour).
3. **A's balance** on its account and contract at the leg's date (`РегистрБухгалтерии.Хозрасчетный.Остатки`,
   organisation by ИНН) is checked in the confirm: short → a dry-run WARNING `balance_short`, unread →
   `balance_unread`. A warning, not a blocker: the act is the truth, and the confirm dialog has no override for a
   blocker other than «possible in 1C» — it shows the warning before the accountant confirms.
4. **Reprobe** reads back against the accounts as the chart spells them (it compared the saved «6990» before).

**Found live, fixed:**
- the native write's choke point (`sotuv::unguarded_refs_without_id`) refused the 1.3 row — `СуммыДолга` is now a
  container and `ВидЗадолженности` an enum name there (nothing reached 1C);
- 1.3's fill check refused the post without header `СчетКт` («Счет зачисления кредиторской задолженности») even with
  only a «Дебиторская» row — K51 has it filled too; we send `СчетКт` = `СчетДт`. The host rolled the document back:
  no draft was left (checked by marker), and the row was `write_failed`, as it said.

**Live on KAN (native, company 3 → base 4, account 4890, act 20.11.2026 office 27 → 26, 5 000 000):**
- two cards (27 = «ГТК … по г.Самарканду» / Самарканд, 26 = ГТК Руз / 757/17): dry run `ready`, shape 1.3, nothing
  dropped, the roles as above, and `balance_short` with 1C's own figure (478 710,40 < 5 000 000). Not written.
- one card, two contracts (27 = ГТК Руз / 757/17, 26 = ГТК Руз / 26010) — formerly `same_card`, now `not_in_1c`; dry
  run ready, no warning (A holds 213 169 410,10); written: **К0000000007**, posted, read back clean. 1C, read
  directly: header Дебитор/Кредитор ГТК Руз, header contract 26010, СчетДт 48.90; row 757/17, 48.90, «Дебиторская»,
  5 000 000; movement **Дт 48.90 ГТК Руз/26010 / Кт 48.90 ГТК Руз/757-17 5 000 000**; 48.90 balances 757/17
  213 169 410,10 → 208 169 410,10, 26010 0 → 5 000 000. A second confirm → 409 `already_confirmed`; rescan →
  `in_1c_aiba` (M0); reprobe → `written`.
- 3.0 regression on agro (native): rescan `in_1c_aiba`, reprobe `written`, clean.

**Harness:** the reboot lost the e2e Postgres container (data recovered from its anonymous volume, postgres:17) and
reserved TCP 18162–18561 — the soliq/ved stubs now listen on 18141/18142 (tenant URLs updated); the soliq stub answers
with the asking company's own name (the act's Организация — KAN's contracts are KANSLER's).

Tests: accounting 3799, bank-posting 1387 pass (13 new: shape and blockers, the golden 1.3 payload and the roles vs
3.0, fit/read-back/probe QUERYs, contract matching of K51's movement, the balance QUERY and figure, the choke point).

**Not covered:** eco (3.0 on the relay) is not in this connector's config — its relay path is unit-tested only; signum
was not written (GRAND TRADING pays only the Tashkent office — no second post contract, and none is created); the
1.3 account is the setting (4890), not learned from the base's own customs payments.

## D81 — Durable accounting verification for the other four VED writers (D79 «not covered») (2026-12-22)

**Asked.** The owner: the accounting checks for the other writers — import receipt, ГТДИмпорт, realization, additional
expenses (services had it since D79).

**How the rules were found — from 1C, not guessed.** The onec module keeps every payload it sent (`onec.write_v2.steps`):
each of the 22 landed e2e documents was paired with the movements 1C posted (`corp\ved-evidence.ps1` →
`corp\vedev\`), and each writer's rule was then replayed against the bases' own posted history (read-only QUERY):
ГТДИмпорт 623/623 (KAN, signum, bus, agro), additional expenses 630/630, import receipt 238/262 before the currency
offset below (then the bus 2025–26 gap closes), realization 4/4 e2e + agro's hand-made 089/369.

**Built** (`write_verification.rs`, `fiscal_retail_reconcile.rs`, one pure `…expected_legs` per writer):
1. **One shared expectation table** `km.ved_write_expect (doc_id, target, onec_id)`: every send records what it expects
   BEFORE the call (`record_ved_expect`); kind `ved_doc` runs through the services' verifier. The immediate answer
   (`reconcile` in each writer's reply), a draft posted later («post» on receipt, ГТД, realization), the v2
   reconciler's late landing (`VED_DOC_TARGETS` hook) and the crash sweep (`MISSING_VED_DOC`) all check against it —
   one row per landed attempt. No legs (e.g. a relay payload without header accounts) → nothing recorded, «not
   checked»; an unknown registrar → `unavailable`, never «posted nothing».
2. **The rules** — receipt: goods Дт stock / Кт settlement, Σ Сумма × rate rounded ONCE per document; ГТДИмпорт: duty,
   excise, VAT (+ excess) per row, the fee spread by invoice value as 1C rounds it, signum-shaped 1.3 credits duty/VAT
   to 69.90; realization: revenue per row at the document rate, cost of goods and crates as quantity-by-item cost legs;
   additional expenses: 3.0 through transit 1510, 1.3 direct, VAT only with `УчитыватьНДС` on 1.3, 1C's spread rule
   per config. Advance offsets are `upto`.
3. **Two comparer extensions**, as leg flags (no call site changed): `any` — a foreign document's revaluation of the
   contract's EARLIER balance (its amount is not this document's; reported `fx_revaluation_amount` not inspected);
   `fx_offset` on a receipt's advance offset — 3.0 offsets the advance at ITS old rate (bus 2025–26: 55 of 59), so the
   goods are held to the offset's сум + the rest at the document rate and the offset to the document in currency
   (the movements query now reads `ВалютнаяСуммаДт/Кт`).

**Live** (native, fresh declarations; every reply's `reconcile` read 1C's movements; `partial` = every inspected
dimension matched, cost valuation is never inspected):
- agro (3.0): receipt 0000-000267, ГТД 0000-000011, additional expenses 0000-000010, realization 0000-000000000381
  (cost by item 7 500; the revaluation 1C posted reported, not inspected) — 0 mismatches each;
- KAN (1.3): receipt К0000003017, ГТД К0000000010, additional expenses К0000000013, realization К00000002627 (cost by
  item 1 100 and warehouse inspected) — 0 mismatches each;
- sweep: verification row of 0000-000010 deleted → recreated by the reconciler in < 75 s, same verdict;
- reconciler hook: the KAN realization's landing seen by the reconciler reused its row (one per attempt);
- deferred: connector stopped → receipt queued (`deferred`) → connector back → written 0000-000269 → verified;
- draft posted later: ГТД 0000-000012 written unposted, «post» → verified (6 movements, 0 mismatches).

**Harness:** KAN refuses negative stock — export gen 4 (e2e40003-…111) scaled to 1 100 kg (the free stock) in
`ved-declarations.json`; `ved-imp-seed-base.ps1 -Gen n` seeds a fresh generation; the KAN invoice number field holds
10 characters (a longer test number was refused cleanly by the host).

Tests: accounting 3815, bank-posting 1387 pass (16 new, all built from real postings).

**Not covered:** a receipt with rows on several stock accounts AND an advance offset is held as one total (the split
by account is reported not inspected); the 1.3 ГТД fine has no posted example on any base; the organization of ГТДИмпорт
is not inspected where the payload names it by ИНН only (all e2e bases); eco (relay) not run.

## D82 — D81's open items: eco on the native path, the ГТД organization, the Uzbek 1.3 customs fine (2026-12-22)

**eco** (3.0, company 2 → base 3): the native Connector's 1200 MB budget holds two ~1 GB file bases, so eco went back
into `sync-e2e.json` in bus's place (bus done in D76–D81). Fresh declarations (gen 2) — every writer posted, every
`reconcile` `partial` with 0 mismatches: receipt **0000-000539**, ГТДИмпорт **0000-000008**, additional expenses
**0000-000009**, realization **0000-000000000175** + СФ 0000-000000000172 (cost by item 7 500 and warehouse inspected).
Customs transfer (3.0, D80's regression on eco): rescan `in_1c_aiba`, reprobe `written` (0000-000001, posted), a second
confirm 409.

**The ГТД organization** (`ved_imp_gtd_core::org_by_inn`): no profile pick → the payload names the organization by ИНН
and the host resolves it; the expectation now holds the ONE element of the base's Организации with that ИНН (the core
dump the receipt already reads), so the organization is inspected on every base. None / several / unread → not
inspected, as before (the host refuses those anyway).

**The Uzbek 1.3 customs fine — a real bug, found by writing one.** No 1.3 base has ever posted a fine (KAN 23, signum
502 ГТДИмпорт; `СчетУчетаРасходовБУ` empty on all of them). A KAN declaration with graph-47 code 62 = 150 000 (gen 5)
was REFUSED at posting: «Не заполнено значение реквизита "Счет учета расходов по штрафам"» (rolled back, no draft —
checked). `default_fine_account`: a 1.3 ГТД (dotted settlement account) with a fine and the attribute in the schema gets
the profile's `gtd_header_accounts.СчетУчетаРасходовБУ`, else **94.30** «Прочие операционные расходы» — the 1.3 twin of
the 9430 that 3.0 books the fine on by itself — and the preview says so (`fine_account_default`); the handler's chart
fit refuses it where the chart lacks it. Live: **К0000000011** posted, Дт 94.30 / Кт 69.90 150 000 beside duty, fee and
VAT; `reconcile` `partial`, 0 mismatches, organization inspected (KANSLER 304144925). 3.0 is unchanged (9430, 1C's own).

Tests: accounting 3817, bank-posting 1387 pass (2 new: the organization by ИНН; the 1.3 fine account and its leg).

**Still not inspected** (reported as such, never as a pass): the split of a multi-account receipt's goods when 1C
offsets an advance at its old rate (the total is held); the fine's «Статья прочих расходов» where the base has no
«Таможенная служба» element (KAN: `expense_item_unset` warns, 1C posts without it).
