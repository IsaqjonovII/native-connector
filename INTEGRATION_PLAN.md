# write-v2 integration plan — secure, commit, merge (2026-12-09)

Read-only analysis. Nothing was committed, pushed, merged, stashed or reset. Every step below needs the owner's go,
and every push needs its own go. Commit messages carry no AI attribution (owner rule).

- Checked 13:15–13:50 Tashkent.
- `origin/development` was fetched for backend and frontend at ~13:20. The onec and native remote refs equal the live
  remotes (`git ls-remote`). By 13:59 the remote `development` had moved again (backend 9ac04c269, frontend
  3c916c7f0), so fetch and redo §2 right before the merge.
- Re-verified 13:55–14:20 by a read-only review (trees rebuilt in a scratch object dir, nothing written to the repos).
  Counts, file lists, trial merges, backups and CI facts hold, except where corrected below.
- Trial merges and the commit recipe were dry-run in throwaway `git clone --shared` copies in the Claude scratchpad,
  never in the worktrees.

## 0. Facts

### 0.1 Branches and distance to upstream

| Repo, worktree | Branch @ HEAD | Own remote branch: ahead / behind | `origin/development`: ahead / behind | Last common commit with `origin/development` | Local-only commits |
|---|---|---|---|---|---|
| backend `C:\aiba\aiba-next\_wt-write-v2-be` | `feat/write-v2` @ 211e4ee3d | `origin/feat/write-v2` 99997545c (10-15): **2629 / 0** | 7ea161e05 (12-09 08:07 UTC): **5 / 1326** | 1a76b9e95 (11-25), «Merge branch 'fix/ai-settings-superadmin'» | ea499c8ac, merges b498d87e6, 211e4ee3d |
| onec `C:\aiba\aiba-next\modules\_wt-write-v2-onec` | `feat/write-v2` @ 5d3ff67 | `origin/feat/write-v2` 4ba7321: **95 / 0** | e9f2036 (12-07): **4 / 27**. `origin/master` 6e1127c: 4 / 30 | f89ebac (11-25), «fix(entity): accept by-type reads as POST…» | merge c363376, b2d95da, merge 5d3ff67 |
| native `C:\aiba\_wt-write-v2-native` (git dir `D:\aiba\native-connector\.git`) | `feat/write-v2` @ d8653dd | none: never pushed. `origin` = github.com/IsaqjonovII/native-connector | d7086d1: **3 / 0**. `origin/master` 6d0bb2f: 7 / 0 | d7086d1, the target tip itself | ed24d02 (also on local `master`, which is 5 ahead of `origin/master`), b401f25, d8653dd |
| frontend `C:\aiba\aiba-next\_wt-write-v2-fe` | `feat/onec-writes-page` @ 0a09529a2 | `origin/feat/onec-writes-page` 173526012: **2192 / 0** | e18ef5f4d (12-09 08:03 UTC): **6 / 776**. `origin/main`: 6 / 877 | 6458f7dfb (11-25), «Merge branch 'fix/kansl-145-bank-filter-timeout'» | merge 4b71ea9f5, 32ab2fb07, 0f30f12d1, merge 0a09529a2 |

- The large «ahead of own remote» counts come from the `origin/development` merges of 11-25 (and onec's c363376 of
  10-21), which were never pushed.
- Every branch is 0 behind its own remote branch, so every later push is a fast-forward. No force push is needed.

### 0.2 Uncommitted work, and who is still writing

| Repo | Modified | Untracked | Changed after the 13:10 backup (other sessions, still active) |
|---|---|---|---|
| backend | 42 | 11: 8 source/doc, plus `err.log`, `out.log`, `pid` | `crates/accounting/src/modules/fiscal_cheque_days.rs`, still changing: last write 14:17, then +1106/−149 against the backup (13:35 at planning). D73 multi-terminal retail day (`C:\aiba\_e2e\retail-d73.ps1`) |
| onec | 11 | 9 | `src/retail_day.rs`, last write 14:04, +321/−32 against the backup. Same D73 work |
| native | 83 | 45, plus `VED_NATIVE_PLAN.md` (13:40, a parallel session's GPT order 04 scoping) and this file | none. Code untouched since 12-03 19:05; `DECISIONS.md` (13:09) is in the backup |
| frontend | 64 | 189: 179 in `.vite-e2e-cache/`, `vite.e2e.config.ts`, 9 source | none. Untouched since 12-03 09:50 |

The local E2E stack runs from these worktrees: backend :18101, module :18112, native Supervisor :55993, Postgres
:25435, stub :18190 (`C:\aiba\_gpt-pack\STATUS-REPORT-20261209.md`, «Environment today»).

### 0.3 Backups (all re-verified today)

- **`D:\aiba_backups\20261209-131059`**: `tracked.patch` + `untracked\` per worktree, plus `local-commits.bundle` and
  `MANIFEST.sha256` (added 13:24–13:26).
  - Hashes re-checked at 13:45: the 4 patches and 75 untracked files match the manifest (`sha256sum -c`: all OK).
    The review re-ran it at 13:58 on the patches, the bundles and all 254 untracked files (179 of them
    `.vite-e2e-cache/`): all OK.
  - Restore drill in a scratch clone at 13:19: backend, native and frontend came back byte-identical to the live
    worktrees. onec differed only in `src/retail_day.rs` (D73, after the backup), as the backup's own `VERIFY.txt`
    says. Since then the D73 edits in §0.2 changed one more file, in backend.
  - `D:\aiba_backups\20261209-1310` is an INCOMPLETE first attempt (no patches). Do not use it, and never copy it off
    this PC: its `e2e\backend.env` (638 bytes, 11-26) is the pre-fix copy that `VERIFY.txt` calls «a copy of local
    secrets», while 131059 holds the 89-byte placeholder (sizes only; the file was not read). Delete it with the
    owner's go.
- **Older snapshots in `C:\aiba\_backups`.** Each one was re-applied in a scratch clone onto today's HEAD, and each
  applies cleanly:

  | Snapshot | Time | Content |
  |---|---|---|
  | `20261126-native-pre-m1.tracked.patch` + `.untracked.tar` | 11-26 01:10 | native, before M1 |
  | `20261126-onec-codex-safety.patch` | 11-26 01:57 | onec, Codex's review fix |
  | `20261126-m3-doorbell\{backend,onec,native}.diff` + `{onec,native}-untracked.tar` | 11-26 04:47 | M1 + M3 |
  | `20261202-gpt-p0p1\20261202-p0p1.zip` | 12-02 21:00 | backend, onec and native diffs + untracked, after GPT round 2 |

## 1. Commits per worktree

### 1.1 Method (recommended): snapshot commits, built without touching a single file

**Why not one commit per D-number.** The work runs from 2026-10-21 to today, and its hunks interleave across D-numbers in
hub files. Examples: backend `mod.rs`, `sotuv.rs`, `write_ledger.rs`, `tenant_bootstrap.sql`; native `Supervisor.cs`,
`CommandRunner.cs`; module `sync/writes.rs`. Two ways to split them, both bad:
- per hunk needs `git add -p`, which is interactive and not available here;
- hand-cut patches produce commits that never compiled.

**Why snapshots.** The verified snapshots above are real earlier states of each worktree. Each was built and run at
the time:
- M1: `dotnet test` 665 → 687 (status file L92, L118);
- M3: doorbell measured;
- 12-02: GPT round 2 test runs.

So each commit below is a state that existed, except two cuts by whole files: N4 (13:10 code with the 12-02 docs) and F1
(13:10 without the F2 files). Neither uses anything its next commit adds (checked: F1 declares `provodka_source` but
never reads it, and has no `postingsUnverified`). The last commit of each series is the **13:10 backup**, the D72
checkpoint:
- backend D72 subset 140/140;
- module 894 passed, 1 ignored;
- built and run on the E2E stack (STATUS-REPORT update).

**Two phases.**
- **1a — now. No freeze is needed.** It builds every commit up to 13:10 from the backups. The in-flight D73 edits stay
  uncommitted on top. The working tree is never touched.
- **1b — after the D73 session reports green.** Its files go in with a plain `git commit -- <paths>` (§1.6).

**How the commits are built.** A temp index plus `commit-tree`, then the branch moves once with
`update-ref <new> <old>`, which fails if the branch moved meanwhile. Then `git reset -q` syncs the index (files are not
touched). No hooks and no commit signing are configured in these repos (checked), so plumbing skips nothing.

**Dry run, 13:45, in scratch clones, same inputs.**
- File counts per commit: native 100 / 17 / 19 / 36 / 4; onec 3 / 7 / 10 / 14; backend 3 / 9 / 47; frontend 63 / 10.
- Final trees:
  - native: equal to the live worktree, apart from the two new untracked docs (`VED_NATIVE_PLAN.md` and this file);
  - backend and onec: differ from the live worktree only in the two D73 files (and backend's excluded junk);
  - frontend: equal to the live worktree, minus the excluded files.

Common part (Git Bash). Paste it in the worktree you are committing, after the `cd`:

```bash
B=/c/aiba/_backups; S=/d/aiba_backups/20261209-131059; X=$(mktemp -d)
IDX="$(git rev-parse --git-dir)/wv2-build.index"         # temp index; .git/index is not used
tree_from() {  # base patch untracked-dir|- exclude-regex  -> tree id
  GIT_INDEX_FILE=$IDX git read-tree "$1" && GIT_INDEX_FILE=$IDX git apply --cached --binary "$2" || return 1
  [ "$3" = - ] || (cd "$3" && find . -type f | sed 's|^\./||') | { grep -v -E "$4" || true; } |
    while IFS= read -r f; do
      GIT_INDEX_FILE=$IDX git update-index --add --cacheinfo 100644,"$(git hash-object -w --path="$f" "$3/$f")","$f"
    done
  GIT_INDEX_FILE=$IDX git write-tree; }
mix() {        # tree from-tree path...  -> <tree> with <path...> taken from <from-tree>
  local t=$1 from=$2; shift 2
  GIT_INDEX_FILE=$IDX git read-tree "$t" &&
  git ls-tree -r "$from" -- "$@" | GIT_INDEX_FILE=$IDX git update-index --index-info &&
  GIT_INDEX_FILE=$IDX git write-tree; }
commit() { GIT_AUTHOR_DATE="$3" git commit-tree "$1" -p "$2" -m "$4" ${5:+-F "$5"}; }   # tree parent author-date subject [body-file]
precheck() { [ "$(git rev-parse HEAD)" = "$1" ] && git diff --cached --quiet || { echo "STOP: HEAD moved or index not clean"; return 1; }; }
land() {       # branch old new: move the branch once, then sync the index only (files untouched)
  git update-ref -m "write-v2: commits from verified snapshots" "refs/heads/$1" "$3" "$2" &&
  git reset -q && rm -rf "$IDX" "$X" && git status --short; }
```

Each repo block below runs in a `( set -e … )` subshell, with `precheck` as a command of its own, so a failed
`precheck`, `tar`, `unzip` or patch stops the block before `land`. Pasted without it, a block runs on after `STOP`:
with a staged file and an unmoved HEAD, native and onec would land early commits without their new files, and `land`'s
`git reset -q` would unstage the other session's file. The dry run used the same commands without the wrapper.

Before running it:
- verify the backup: `sha256sum` of the four `tracked.patch` files against `MANIFEST.sha256`;
- tell the D73 and VED sessions that HEAD will move under them. Their files are untouched; `git diff HEAD` will then
  show only their own new work.

Order: native → onec → backend → frontend, about a minute each.

Check after each `land`:
- `git log --stat <base>..HEAD` file counts must match the tables below;
- `git status --short` must show only the expected lines;
- if `land` printed an `index.lock` error, the branch has moved but the index has not: run `git reset -q` again before
  anything else. Until then `git status` shows the new commits as staged reversals, and a plain `git commit` would
  undo them.

**Undo, at any time before the merge step.** `git update-ref refs/heads/<branch> <base> <new HEAD>`, then `git reset -q`.
That is exactly today's state; the commits stay in the reflog.

### 1.2 native — `feat/write-v2` @ d8653ddcf8c03f8795a520c187b35b9a38673632

```bash
cd /c/aiba/_wt-write-v2-native        # then the common part
( set -e
base=d8653ddcf8c03f8795a520c187b35b9a38673632; precheck $base; mkdir -p $X/pre $X/m3 $X/z
tar -xf $B/20261126-native-pre-m1.untracked.tar -C $X/pre
tar -xf $B/20261126-m3-doorbell/native-untracked.tar -C $X/m3
unzip -q $B/20261202-gpt-p0p1/20261202-p0p1.zip -d $X/z
t1=$(tree_from $base $B/20261126-native-pre-m1.tracked.patch $X/pre '^$')
t2=$(tree_from $base $B/20261126-m3-doorbell/native.diff $X/m3 '^$')
t3=$(tree_from $base $X/z/native.diff $X/z/native-untracked '^$')
t5=$(tree_from $base $S/native/tracked.patch $S/native/untracked '^$')
t4=$(mix $t3 $t5 src tests)
c1=$(commit $t1 $base 2026-11-26T01:10:00+05:00 "feat(desktop): old-Connector lessons C1-C9/B5, sync history window, relay/native write-path naming")
c2=$(commit $t2 $c1 2026-11-26T04:47:00+05:00 "feat(write-v2): command v2 envelope, adapter.read, doorbell socket (M1, M3)")
c3=$(commit $t3 $c2 2026-12-02T21:00:00+05:00 "feat(write-v2): native executor for Avtoprovodka, GPT round 2 P0/P1 (M7)")
c4=$(commit $t4 $c3 2026-12-03T19:05:00+05:00 "feat(write-v2): hung-base isolation, resolve-not-landed fence, create spec, resolvedRefs, row-tuple duplicate guard (D55-D57, D59, D66)")
c5=$(commit $t5 $c4 2026-12-09T13:09:00+05:00 "docs(write-v2): DECISIONS D55-D72, IPC section 9, write-v2 contract, local E2E runbook")
land feat/write-v2 $base $c5          # expect: ?? INTEGRATION_PLAN.md, ?? VED_NATIVE_PLAN.md
)
```

| # | Source | Files | Lines | Content |
|---|---|---|---|---|
| N1 | pre-M1 snapshot (11-26 01:10) | 100 | +6306 / −436 | **Not write-v2.** Pre-mission desktop/sync work (2026-10-21 → 11-12): old-Connector lessons C1–C9/B5 (session end, device lease, restart policy, autostart, rotating scrubbed log, update-required), critique-2 D4 host-fatal policy, sync history window, 1C user list, AIBA table list, relay/native write-path naming + `WritePathDialog`. Also the 6 files that the stopped session d0fe85e3 touched at 01:06 (status file L90): `CommandEnvelope.cs`, `CommandEvents.cs`, `Envelope.cs`, `PipeServer.cs`, `DeviceCommandRunner.cs`, `RustSyncTarget.cs` |
| N2 | M3 snapshot (11-26 04:47) | 17 | +1703 / −82 | M1 typed command v2 envelope and refusals, `adapter.read.v1` QUERY, M3 doorbell |
| N3 | 12-02 21:00 snapshot | 19 | +872 / −39 | M7 executor: QUERY reads, cross-version columns, catalog owners, GPT round 2 P0/P1 (marker scan with `firstAttempt`, deadline re-checked after the ack, `startBy`) |
| N4 | 13:10 backup, `src` + `tests` | 36 | +4882 / −236 | D55 hung-base isolation and the resolve-not-landed quiet fence; D57/D59 createSpec, resolvedRefs; D66 `_duplicateGuard.rows` |
| N5 | 13:10 backup, docs | 4 | +1874 / −21 | `DECISIONS.md` D55–D72, `IPC_CONTRACT.md` §9, `WRITE_V2_CONTRACT.md`, `LOCAL_E2E_RUNBOOK.md` |

**N1 files**, all under `src/` or `tests/` except the docs:
- docs: `WRITE_V2_CONTRACT.md`, `WRITE_V2_DESIGN.md`, `WRITE_V2_IMPL_PLAN.md`, `WRITE_V2_LIVE_PLAN.md`
- `OneC.Cloud`: CloudClient, CloudEnvironment, CloudModels, DeviceId, LinkStore, SafeJsonFile (new)
- `OneC.Desktop.Core`: AibaTables (new), AutostartDefault (new), BaseStore, EdgeClient, LauncherBases,
  OneC.Desktop.Core.csproj, OneCUsers (new), RestartPolicy (new), RotatingLog (new), SupervisorProcess
- `OneC.Desktop`: App.xaml.cs, MainWindow.xaml(.cs), Controls/InfobaseCard, Services/Notifier, Views/AddInfobaseDialog,
  BaseSyncPage.xaml(.cs), ConnectDialog, InfobasesPage.xaml(.cs), SettingsPage.xaml(.cs), WritePathDialog (new)
- `OneC.Host`: CatalogReadService, CatalogSchema, CatalogWriter, DocumentReadService, DocumentWriter,
  ExternalConnectionScan (new), MetadataShapes, Operations, PipeServer, QueryKit, RefResolver, ServeMode, SlicePlanner,
  VersionReadService, WriteService, WriteWait (new)
- `OneC.Interop`: ErrorCategory, OneCException, PlatformCatalog
- `OneC.Ipc`: CommandEnvelope (new), CommandEvents (new), Envelope
- `OneC.Sessions`: HostPlan, SessionManager, SessionWorker
- `OneC.Supervisor`: AppSignals (new), CommandRunner, DeviceCommandRunner (new), EdgeServer, HostFatalPolicy (new),
  HostProcess, NextBackend, Program, Supervisor, SupervisorReader, SyncMode, TargetBinding
- `OneC.Sync.Targets.Rust`: RustSyncTarget
- `OneC.Sync`: Engine/BaseSyncAgent, Engine/HistoryWindow (new), Engine/SyncEngineHost, Snapshot/SnapshotRunner,
  Source/IOneCReader, Verify/Recovery, Verify/VerifyRunner
- `OneC.SyncState`: SyncTx
- tests: BankV2BodyTests (new), CatalogFilterCastTests (new), CloudTests, ConfigVersioningTests (new), DesktopCoreTests,
  DeviceLeaseRefusedTests (new), HistoryWindowTests (new), RustUnreachableRefreshTests (new), ShellLessonsTests (new),
  StaleSessionTests (new), SyncCommandRunnerTests, SyncEngineTests, SyncFakes, SyncReadTests, SyncTargetBindingTests,
  SyncVerifyTests, VerifyDeleteSafetyTests (new), WorkerDDiagnosticsTests (new), WorkerDWriteTests (new),
  WritePathNamesTests (new)

**N2 files:**
- docs: `IPC_CONTRACT.md`
- Host: Operations, QueryService (new), WriteMetadata
- Ipc: CommandEnvelope, CommandEvents, Envelope
- Supervisor: CommandRunner, DeviceCommandRunner, Doorbell (new), LogCommandEvents (new), SyncMode
- `OneC.Sync.Targets.Rust/RustSyncTarget`
- tests: AdapterReadTests (new), CommandContractTests (new), DoorbellTests (new), SyncCommandRunnerTests

**N3 files:**
- docs: `IPC_CONTRACT.md`, `LOCAL_E2E_RUNBOOK.md` (new), `WRITE_V2_CONTRACT.md`
- Host: CatalogWriter, DocumentSchema, DocumentWriter, LegacyValue, Operations, QueryService, RefResolver, WriteBody
- `Ipc/CommandEnvelope`, `Supervisor/CommandRunner`
- tests: CatalogOwnerTests (new), CommandContractTests, CrossVersionColumnTests (new), DocumentWriteTests,
  SyncCommandRunnerTests, WorkerDWriteTests

**N4 files, grouped by D-number:**
- D55, hung-base isolation:
  - Sessions: HostFaults (new), PoolLog (new), PoolOptions, SessionManager, SessionWorker, HostPlan
  - `Interop/ErrorCategory`
  - Host: ServeMode, WriteService
  - `Ipc/Envelope`
  - Supervisor: EdgeServer, HostProcess, Supervisor
  - tests: HungBaseTests (new), SupervisorIsolationTests (new), ShellLessonsTests
- D55, audited resolve-not-landed and its quiet-attestation fence (DECISIONS L1241–1318): Host WriteGates, WriteWait;
  tests WriteFenceTests (new)
- D57/D59, createSpec and resolvedRefs:
  - Host: RefResolver, CreatedRefSpots (new), Operations, CatalogWriter, WriteMetadata
  - tests: CreateSpecTests (new), CreatedRefsTests (new)
- D66, row-tuple guard:
  - Host: DocumentWriter, WriteBody
  - `Supervisor/CommandRunner` (capability `body.duplicateGuard.rows`)
  - tests: DuplicateGuardRowsTests (new), DocumentWriteTests, SyncCommandRunnerTests, CommandContractTests
- also: `Supervisor/DeviceCommandRunner`; tests SyncSnapshotTests, WorkerDWriteTests

**N5 files:** `DECISIONS.md`, `IPC_CONTRACT.md`, `LOCAL_E2E_RUNBOOK.md`, `WRITE_V2_CONTRACT.md`.

Notes:
- N1 is not write-v2, but it cannot be left out: N2 and later build on it. For example, the M3 doorbell rings the C2/B5
  device lease in `DeviceCommandRunner.cs`. Keep it as its own commit, so it can be reviewed or reverted on its own.
- `tests/OneC.Tests/ShellLessonsTests.cs` L365–402 hold the secret-scrubbing fixtures (`SecretsNeverReachALog`,
  support-bundle test). The backup's credential scan flagged this file. Confirm these values are fake before the
  first push.

### 1.3 onec module — `feat/write-v2` @ 5d3ff6708cf146c4a6a747b55e66dcf770e389a6

```bash
cd /c/aiba/aiba-next/modules/_wt-write-v2-onec        # then the common part
( set -e
base=5d3ff6708cf146c4a6a747b55e66dcf770e389a6; precheck $base; mkdir -p $X/m3 $X/z
tar -xf $B/20261126-m3-doorbell/onec-untracked.tar -C $X/m3
unzip -q $B/20261202-gpt-p0p1/20261202-p0p1.zip -d $X/z
t1=$(tree_from $base $B/20261126-onec-codex-safety.patch - '^$')
t2=$(tree_from $base $B/20261126-m3-doorbell/onec.diff $X/m3 '^$')
t3=$(tree_from $base $X/z/onec.diff $X/z/onec-untracked '^$')
t4=$(tree_from $base $S/onec-module/tracked.patch $S/onec-module/untracked '^$')
c1=$(commit $t1 $base 2026-11-26T01:57:00+05:00 "fix(writes): an expired write stays uncertain, a late result is accepted, no blind retry")
c2=$(commit $t2 $c1 2026-11-26T04:47:00+05:00 "feat(write-v2): v2 lease rows for command.v2 connectors, ack/progress, native adapter reads, wake socket (M1, M3)")
c3=$(commit $t3 $c2 2026-12-02T21:00:00+05:00 "feat(write-v2): Avtoprovodka on native bases, payment history on 3.0, contract owner padding, GPT round 2 P0/P1 (M7)")
c4=$(commit $t4 $c3 2026-12-09T13:10:00+05:00 "feat(write-v2): module builders: purchase receipt, corporate cheque, card advance, monthly report, retail day; row guard (D56-D72)")
land feat/write-v2 $base $c4          # expect:  M src/retail_day.rs   (D73, in flight)
)
```

| # | Source | Files | Lines | Files in the commit |
|---|---|---|---|---|
| O1 | Codex's patch (11-26 01:57). **Another agent's work**, its own commit | 3 | +201 / −74 | `src/store.rs`, `src/sync/commands.rs`, `src/sync/writes.rs` |
| O2 | M3 snapshot (11-26 04:47) | 7 | +1435 / −39 | `src/adapter_read.rs`, `src/store.rs`, `src/sync.rs`, `src/sync/command_v2.rs` (new), `src/sync/commands.rs`, `src/sync/wake.rs` (new), `src/sync/writes.rs` |
| O3 | 12-02 21:00 snapshot | 10 | +814 / −22 | `docs/PAYMENT-HISTORY.md` (new), `src/adapter_read.rs`, `src/entity.rs`, `src/payment_history.rs`, `src/retail/snapshot.rs`, `src/store.rs`, `src/sync/command_v2.rs`, `src/sync/commands.rs`, `src/sync/writes.rs`, `src/write.rs` |
| O4 | 13:10 backup | 14 | +7558 / −72 | See the D-number map below |

O4 by D-number:
- D56: `src/purchase_receipt.rs` (new), `docs/KIRIM-PURCHASE-BUILDER-MAP.md` (new)
- D61/D62: `src/corporate_cheque.rs` (new)
- D63/D64: `src/corporate_advance.rs` (new)
- D65/D67/D68: `src/corporate_monthly.rs` (new)
- D69–D72: `src/retail_day.rs` (new; the 13:10 version)
- D55 resolve-not-landed, D66 and the shared command path: `src/sync/writes.rs`, `src/sync/commands.rs`,
  `src/sync/command_v2.rs`
- wiring: `src/api.rs`, `src/main.rs`, `src/store.rs`, `src/adapter_read.rs`, `src/write.rs`

Notes:
- **`src/retail/snapshot.rs`.** Earlier reports called this another session's change (status file L702). Today it holds
  only `refs: None` ×2, which write-v2's new `AdapterReadIn.refs` needs to compile. It stays in O3.
- **Relay-path behaviour changes in O3.** Call them out in the MR, or move them to their own MR:
  - `payment_history.rs`: every БП 3.0 base, relay included, now gets the counterparty's past Статья ДДС. Spot-check
    2–3 real clients (status file L183).
  - contract-owner trailing-pad match in `entity.rs`, `write.rs` and `store.rs`: new index
    `onec_entity_contract_owner_rtrim_idx`. The old `onec_entity_contract_owner_idx` must be dropped by hand,
    `CONCURRENTLY`, per tenant (status file L219).

### 1.4 backend — `feat/write-v2` @ 211e4ee3d4107f8766dc8224ee22202d37b0cff1

```bash
cd /c/aiba/aiba-next/_wt-write-v2-be        # then the common part
( set -e
base=211e4ee3d4107f8766dc8224ee22202d37b0cff1; precheck $base; mkdir -p $X/z
unzip -q $B/20261202-gpt-p0p1/20261202-p0p1.zip -d $X/z
t1=$(tree_from $base $B/20261126-m3-doorbell/backend.diff - '^$')
t2=$(tree_from $base $X/z/backend.diff $X/z/backend-untracked '^$')
t3=$(tree_from $base $S/backend/tracked.patch $S/backend/untracked '^(err\.log|out\.log|pid)$')
c1=$(commit $t1 $base 2026-11-26T04:47:00+05:00 "feat(write-v2): v2 client, bank writes on native bases, connector socket proxy (M1, M3)")
c2=$(commit $t2 $c1 2026-12-02T21:00:00+05:00 "feat(write-v2): contract create, Sotuv and six-base fixes on the native path, GPT round 2 P0/P1 (M7)")
c3=$(commit $t3 $c2 2026-12-09T13:10:00+05:00 "feat(write-v2): unresponsive bases, duplicate override, created cards, offline Queue deferral, corporate/retail writes, send fences, post-landing verification (D55-D72)")
land feat/write-v2 $base $c3          # expect:  M …/fiscal_cheque_days.rs (D73), ?? err.log, ?? out.log, ?? pid
)
```

| # | Source | Files | Lines |
|---|---|---|---|
| B1 | M3 snapshot (11-26 04:47) | 3 | +138 / −15 |
| B2 | 12-02 21:00 snapshot | 9 | +865 / −156 |
| B3 | 13:10 backup, without `err.log`, `out.log`, `pid` | 47 | +13672 / −658 |

**B1 files:** `crates/accounting/src/modules/onec_proxy.rs`, `crates/bank-posting/src/modules/bank_posting_write.rs`,
`crates/platform/src/modules/onec_write_v2.rs`.

**B2 files:**
- accounting: `kansler_bank/contract_ref.rs`, `kansler_bank/kansler_bank_write.rs`, `kirim/sotuv.rs`, `sotuv.rs`
- bank-posting: `bank_posting_dogovor_create.rs`, `bank_posting_fx_write.rs`, `bank_posting_write.rs`
- platform: `onec_write_v2.rs`
- docs: `docs/onec-write-v2-sales.md` (new)

B2 note: `contract_ref.rs` («18-ТАМ» keeps its upper-case suffix) changes how relay bank rows match contracts too.
Name it in the MR.

**B3 files.** Put this D-number map in the commit body (paths under `crates/`): save it as `$X/b3.txt` before the
`c3=` line and add `$X/b3.txt` as the last argument of that `commit` call (`commit` alone writes the subject only):
- **D55**, unresponsive base answers and audited resolve-not-landed: `platform/src/modules/onec_write.rs`,
  `onec_write_v2.rs`, `accounting/src/modules/onec_writes.rs`, `sotuv.rs`,
  `bank-posting/src/modules/bank_posting_write.rs`, `bank_posting_dogovor_create.rs`.
- **D56**, single-use duplicate override:
  - `accounting/src/modules/onec_dup_override.rs` (new)
  - `api-core/src/authz/catalog.rs` (`avtoprovodka.dup_override`)
  - `avtoprovodka.rs`, `kirim/avtoprovodka.rs`
  - bank-posting: `bank_posting_onec_dup.rs`, `bank_posting_capital.rs`, `bank_posting_capital_tests.rs`,
    `bank_posting_fx_ready.rs`
- **D57 / F2**, created cards: `nomenclature.rs`, `edo_item_create.rs`, `kirim/prixod.rs`, `prixod.rs`,
  `avtoprovodka_native.rs` (new).
- **D58 / D60 / D62 / D64 / D67**, offline Queue deferral: `onec_deferred.rs` (new),
  `platform/src/modules/write_ledger.rs`, `platform/tests/write_ledger_db.rs`.
- **Live / Queue per section:**
  - `sotuv.rs`, `kirim/sotuv.rs`, `kansler_bank/kansler_bank_write.rs`
  - VED: `ved_dop_rasxod.rs`, `ved_imp_gtd.rs`, `ved_imp_receipt.rs`, `ved_realization.rs`, `ved_services.rs`,
    `ved_onec_schema.rs`
  - `avtoprovodka_bulk.rs`, `kirim/onec_write_retry.rs`
- **D61–D65**, corporate cheque, card advance, monthly: `corporate_chek.rs`, `corporate_chek_avans.rs`,
  `corporate_chek_avans_tests.rs`, `corporate_chek_monthly.rs` (new), `kansler_corp_receipt.rs`.
- **D66–D68**, `write_key` send fence and relink: `sotuv.rs`, `write_ledger.rs`, `bank_posting_write.rs`.
- **D69–D72**, retail day, reservations, exact legs, verification: `fiscal_cheque_days.rs` (13:10 version),
  `fiscal_reservation.rs` (new), `fiscal_retail_reconcile.rs` (new), `write_verification.rs` (new).
- **Shared:**
  - `accounting/src/modules/mod.rs`
  - `api/src/sql/tenant_bootstrap.sql`: new `km.onec_dup_override`, `km.onec_receipt_send`, `km.onec_deferred_send`,
    `km.fiscal_cheque_reservation`, `km.write_verification`; new columns `km.prixod_dispatch.write_key`,
    `relink_checked_at`, `km.prixod_batch.line_index`
- **Milestone 7, provodka truth:** `kansler_bank/kansler_bank.rs`, `bank-posting/src/modules/bank_posting.rs`
  (`provodka_source`, KREA-65 r4), `kansler_bank/kansler_bank_dogovor_overlay.rs` (`remember_written`).
- `docs/onec-write-v2-sales.md`.

### 1.5 frontend — `feat/onec-writes-page` @ 0a09529a21de8873f2fb3b4acd62b0b3e0b37e02

```bash
cd /c/aiba/aiba-next/_wt-write-v2-fe        # then the common part
( set -e
base=0a09529a21de8873f2fb3b4acd62b0b3e0b37e02; precheck $base
F2=(src/modules/{avtoprovodka,bank_posting,kansler_bank,kirim}/detail/provodka-panel.tsx src/modules/{bank_posting,kansler_bank}/api.ts src/shared/i18n/{en,ru,uz,uz_Cyrl}.ts)
t2=$(tree_from $base $S/frontend/tracked.patch $S/frontend/untracked '^(\.vite-e2e-cache/|vite\.e2e\.config\.ts$)')
t1=$(mix $t2 $base "${F2[@]}")        # F1 = everything except the F2 paths
c1=$(commit $t1 $base 2026-12-03T09:50:00+05:00 "feat(onec-writes): Live/Queue sends on native bases, live-stop notice, base-unresponsive, duplicate override, resolve-not-landed")
c2=$(commit $t2 $c1 2026-12-03T09:50:00+05:00 "feat(avtoprovodka): mark provodka lines not yet read back from 1C (provodka_source)")
land feat/onec-writes-page $base $c2  # expect: ?? .vite-e2e-cache/, ?? vite.e2e.config.ts
)
```

| # | Files | Lines | Files in the commit (under `src/`) |
|---|---|---|---|
| F1 | 63: 54 modified, 9 new | +3017 / −147 | See the list below |
| F2 | 10 | +48 / −4 | `modules/{avtoprovodka,bank_posting,kansler_bank,kirim}/detail/provodka-panel.tsx`, `modules/bank_posting/api.ts`, `modules/kansler_bank/api.ts`, `shared/i18n/{en,ru,uz,uz_Cyrl}.ts` |

**F1 files:**
- `modules/access/perm-label.test.ts`
- `modules/avtoprovodka`:
  - `api.ts`, `corporate-detail.tsx`, `detail-drawer.tsx`, `page.tsx`
  - docs: `docs/pages/005-edo-bulk.{en,ru,uz,uz_Cyrl}.md`, `docs/pages/045-needs-human.{en,ru,uz,uz_Cyrl}.md`
  - `writes/`, modified: `api.ts`, `delivery-track.tsx`, `section.tsx`, `view-helpers.test.ts`
  - `writes/`, new: `duplicate-override.ts`, `duplicate-override.test.ts`, `duplicate-override-panel.tsx`,
    `duplicate-override-panel.test.tsx`, `live-stop-notice.tsx`, `live-stop-notice.test.tsx`, `live-write.ts`,
    `live-write.test.ts`, `live-write-body.test.tsx`
- `modules/bank_posting`: `bank-send-api.ts`, `bank-send-api.test.ts`, `bank-send-dialog.tsx`, `bulk-bank.test.ts`,
  `detail-drawer.tsx`, `page-helpers.ts`, `page.tsx`, `write-route.tsx`, `sotuv/send-api.ts`, `sotuv/send-dialog.tsx`,
  `docs/pages/120-onec-writes.{en,ru,uz,uz_Cyrl}.md`
- `modules/kansler_bank`: `bank-send-api.ts`, `bank-send-dialog.tsx`, `detail-drawer.tsx`, `page.tsx`,
  `sotuv/send-api.ts`, `sotuv/send-dialog.tsx`
- `modules/kirim`: `api.ts`, `detail-drawer.tsx`, `page.tsx`, `sotuv/send-api.ts`, `sotuv/send-dialog.tsx`
- `modules/ved/cargo`: `dop-rasxod-api.ts`, `dop-rasxod-section.tsx`, `realization-api.ts`, `realization-sheet.tsx`,
  `services-api.ts`, `services-sheet.tsx`
- `modules/ved/import`: `api.ts`, `gtd-parts.tsx`, `parts-common.tsx`, `receipt-parts.tsx`
- `shared/i18n`: `fill-onec-writes.ts`, `fill-write-modes.ts`

**Why F1 comes first.** `avtoprovodka/api.ts` imports `duplicate-override` and `live-write`; `kirim/api.ts` imports
`duplicate-override`. They
also carry the one-line `provodka_source` type that the F2 panels read. The send modes, duplicate override and
«1C yozuvlari» resolve share `live-write.ts` and `writes/api.ts`, so they cannot be split by file.

### 1.6 Leave out, owned by others, or still in flight

| Item | Where | What to do |
|---|---|---|
| D73 multi-terminal retail day (in flight) | backend `fiscal_cheque_days.rs`, onec `src/retail_day.rs`; later `DECISIONS.md` D73 | 1b: after the session reports green, it commits these on top. Example: `git commit -m "feat(write-v2): multi-terminal native retail day (D73)" -- crates/accounting/src/modules/fiscal_cheque_days.rs`, and `git add`/`commit -- <path>` for any new file |
| VED native scoping doc | native `VED_NATIVE_PLAN.md` (a parallel session, 13:40) | Its owner decides. It is not in any commit above |
| This plan | native `INTEGRATION_PLAN.md` | Keep it untracked, or commit it with the docs if the owner wants it in the repo |
| Runtime junk | backend `err.log`, `out.log`, `pid` (October) | Never commit. Optional: add them to `.git/info/exclude` (local only) |
| E2E cache and config | frontend `.vite-e2e-cache/` (179 files, 44 MB), `vite.e2e.config.ts` (its header: «Local M1 E2E only (not for commit)») | Never commit, and never `git add -A` here. Optional: add them to `.git/info/exclude` |
| Unrelated local commit | frontend 32ab2fb07 «fix(ui): keep the two months of a date range picker visually separate» | Already committed. It rides along in the MR, or gets cherry-picked to `development` on its own |
| Stash | frontend stash f44f2a2dc, today `stash@{0}`, «wt-write-v2-fe package-lock churn…» (37 deleted lines of `package-lock.json`). The stash stack is shared by every frontend worktree, so name it by SHA | Not part of the work. Leave it, or drop it by its owner's decision |
| Pre-mission native work | N1 | Its own commit, as explained in §1.2 |
| Codex's onec safety fix | O1 | Its own commit |

## 2. Upstream overlap and conflict hotspots

**How this was measured.** Today's full state of each worktree (HEAD + backup patch + untracked) was merged with the
current `origin/development` in a scratch clone: `git merge-tree --write-tree --merge-base=<last common commit>`,
git 2.52. «HEAD only» means the conflict appears even without the uncommitted work.

| Repo | Upstream files changed since the last common commit | Our changed files also changed upstream | Textual conflicts |
|---|---|---|---|
| backend | 854 | 32 of 53, plus `crates/api/src/main.rs` and `crates/platform/src/modules/mod.rs` from local commits | **17 files** |
| onec | 26 | 7 of 20, plus `src/connector.rs` and `src/tickers.rs` from local commits | **6 files** |
| frontend | 1558 | 32 of 74, plus `CLAUDE.md` and `src/shared/i18n/fill.ts` from local commits | **21 files**, all small |
| native | 0 | — | none (0 behind) |

**Backend conflicts** (paths under `crates/`; hunks / conflict lines; the upstream commits behind each):

| File | Hunks / lines | Upstream |
|---|---|---|
| `platform/src/modules/write_ledger.rs` | 4 / 204 | 7a6f41d82 «write ledger, background DB lane, tenant scheduler and RC-03 consolidation» (124 files); a8a147d09, b1f240949 (KREA-104); 61b461b6d «a router refusal before sending is not an unknown outcome» |
| `accounting/src/modules/corporate_chek.rs` (also HEAD only) | 4 / 239 | 7ea7212d7 KANSL-144/154/158; 7a6f41d82 |
| `accounting/src/modules/kirim/prixod.rs` | 6 / 166 | 7a6f41d82 |
| `accounting/src/modules/kirim/sotuv.rs` | 6 / 94 | GRS-21/22/24 (4b01b7539, 79f2c15be, 3e1eb3575); KANSL-129 (5250f24a9, dca5008d8, c42f55c74) |
| `accounting/src/modules/edo_item_create.rs` | 1 / 89 | 7ea7212d7; 8933ccbef (KREA-107); 21569c5a0 (KREA-103) |
| `accounting/src/modules/kirim/avtoprovodka.rs` | 3 / 68 | b1f240949 (KREA-104); 63488aa4e (KREA-108); GRS-22 |
| `accounting/src/modules/prixod.rs` | 3 / 67 | 825e09a22, b1f240949 (KREA-104); 7a6f41d82 |
| `accounting/src/modules/kansler_bank/kansler_bank_write.rs` | 2 / 52 | 7ea7212d7; 89d5d27aa; 0798a3fd1 (KANSL-110); 6bc1f2d62 |
| `accounting/src/modules/avtoprovodka.rs` | 3 / 49 | 825e09a22, b1f240949 (KREA-104); c10fd051e; 63488aa4e (KREA-108); 7ea7212d7 |
| `bank-posting/src/modules/bank_posting_write.rs` (also HEAD only) | 1 / 49 | 4b01b7539 (GRS-21/24); 6013dbfba; c1ceef2ca, 19e4107cd (KREA-105); 6bc1f2d62; 7a6f41d82 |
| `accounting/src/modules/sotuv.rs` (also HEAD only) | 4 / 41 | GRS-21/22/24; KANSL-129 |
| `accounting/src/modules/fiscal_cheque_days.rs` | 3 / 30 | 05e009bb6 (KREA-106); 7a6f41d82. **D73 is editing this file now** |
| `accounting/src/modules/onec_proxy.rs` | 1 / 27 | 85b6d13d4 «perf(api): … tenant-safe upstream caches» |
| `bank-posting/src/modules/bank_posting_fx_write.rs` | 1 / 18 | 6013dbfba; 7a6f41d82 |
| `bank-posting/src/modules/bank_posting.rs` | 1 / 10 | KREA-104; 19f71f87a; 6013dbfba |
| `accounting/src/modules/avtoprovodka_bulk.rs` | 1 / 8 | KREA-104; KREA-108 |
| `platform/src/modules/mod.rs` (HEAD only) | 1 / 7 | the module list (03a93f456, 485787620, 594767eea, 7a6f41d82) |

**Backend auto-merged but changed on both sides.** These merge textually but still need a semantic check:
- `tenant_bootstrap.sql`: +3025 lines upstream, 205 commits;
- `nomenclature.rs`: +1256 / −144;
- `platform/src/modules/onec_write.rs`: +607;
- `platform/tests/write_ledger_db.rs`: +152;
- also accounting `mod.rs` (all 6 new modules kept), `contract_ref.rs` (our «18-ТАМ» fix kept),
  `kansler_bank.rs`, `kansler_bank_dogovor_overlay.rs`, `kansler_corp_receipt.rs`, `kirim/onec_write_retry.rs`,
  `ved_imp_receipt.rs`, `ved_realization.rs`, `ved_services.rs`, `api-core/src/authz/catalog.rs`, `api/src/main.rs`,
  `bank_posting_dogovor_create.rs`, `bank_posting_onec_dup.rs`.

**onec conflicts:**

| File | Hunks / lines | Upstream |
|---|---|---|
| `src/connector.rs` (commits 4ba7321, b2d95da; HEAD only) | 3 / 220 | 0d9e0e3 «typed exec path for avtoprovodka writes»; 9bd4bfe (KREA-90) |
| `src/sync/commands.rs` (also HEAD only) | 4 / 102 | 0d9e0e3 |
| `src/adapter_read.rs` | 3 / 81 | 0d9e0e3; b2ac73a «a background read tells the connector its deadline» |
| `src/retail/snapshot.rs` | 2 / 12 | b2ac73a adds a deadline field next to our `refs`. Keep both |
| `src/store.rs` | 1 / 7 | 0fdc82a (GTD link store); afc0d7d (KREA-104 match index); 0d9e0e3 |
| `src/main.rs` (also HEAD only) | 1 / 5 | the module list (59ab6ef GRS-22, 0fdc82a, 86340f7, 0d9e0e3) |

Auto-merged overlaps: `src/api.rs` (+135 upstream), `src/entity.rs` (+565 / −45), `src/tickers.rs`.

**Frontend conflicts** (hunks / lines):
- `src/shared/i18n/fill.ts`, 1 / 6. HEAD only: upstream KANSL-152, ALBIN-84 and others add registries.
- `modules/avtoprovodka`:
  - `api.ts` 1 / 12, `detail-drawer.tsx` 2 / 15
  - `docs/pages/005-edo-bulk.{en,ru,uz,uz_Cyrl}.md`, 1 / 32 each
- `modules/bank_posting`: `page.tsx` 3 / 28, `sotuv/send-api.ts` 2 / 18, `sotuv/send-dialog.tsx` 2 / 14
- `modules/kansler_bank`: `bank-send-api.ts` 1 / 5, `detail-drawer.tsx` 1 / 8, `page.tsx` 3 / 28,
  `sotuv/send-api.ts` 2 / 18, `sotuv/send-dialog.tsx` 2 / 14
- `modules/kirim`: `api.ts` 1 / 9, `detail-drawer.tsx` 2 / 30, `page.tsx` 3 / 28, `sotuv/send-api.ts` 2 / 18,
  `sotuv/send-dialog.tsx` 2 / 14
- `modules/ved/import/api.ts` 1 / 5

Auto-merged overlaps: the four locale files (≈+195 lines each upstream, 20 commits), `avtoprovodka/page.tsx`, two
`provodka-panel.tsx`, `bank_posting/{api,bank-send-api}.ts`, `bank_posting/detail-drawer.tsx`, `kansler_bank/api.ts`,
`ved/import/receipt-parts.tsx`. Upstream changed no `package.json` or `package-lock.json` since 6458f7dfb.

**Semantic hotspots.** These are worse than the line counts suggest:

1. **Two evolutions of one write ledger (backend).**
   - Upstream: 7a6f41d82 (RC-03 consolidation), the KREA-104 per-base write state (a8a147d09, b1f240949, 825e09a22)
     and 61b461b6d.
   - Ours: write-v2's D60–D72 fences (`mark_preparing`, `claim_reclaiming`, `write_key` link fence, deferral,
     verification).
   - They meet in `write_ledger.rs`, `prixod.rs`, `kirim/prixod.rs`, `sotuv.rs`, `bank_posting_write.rs` and
     `avtoprovodka.rs`.
   - `tenant_bootstrap.sql` merges cleanly, but the upstream `km.prixod_dispatch_guard` trigger passes unchecked only
     writers under `aiba.ledger = 'v2'`. Re-check that every new write-v2 `UPDATE km.prixod_dispatch` (write_key,
     links, preparing) runs there.
2. **Where accounts come from (backend).** Upstream GRS-21/24 (per-line 1C accounts, one VAT policy), GRS-22 (company
   contract resolver), KANSL-144/154/158 (Kanstik nomenclature-driven provodka) and KREA-108 (settlement accounts from
   the register) overlap the native builders' inputs. The files are `corporate_chek.rs`, `edo_item_create.rs`,
   `kirim/sotuv.rs` and `kansler_bank_write.rs`. D56 moved accounting choices into the module, so decide which side
   owns each choice.
3. **Two write execution paths in the module (onec).** Upstream 0d9e0e3 added `exec.rs`, `typed.rs` and
   `connector.rs` +905, a typed relay exec path. It sits next to write-v2's command ledger (`sync/commands.rs`,
   `command_v2.rs`). Route by `write_path` (relay vs native) and keep the `store::migrate()` order and boot time in
   check. onec's own CI has no health probe: a module deploy by the backend (`provision.rs`) waits up to 200 s for
   `/health` (40 × 5 s), and the backend's own `deploy:dev-next` probe gives up after about 80 s (40 × 2 s).
4. **Frontend:** the conflicts are mechanical. The same drawers gained KREA-109 «Bo'lim → Ombor» (80abd8567) and the
   GRS-25 Договор field (eb26ff8fc) upstream.

## 3. Strategy

### 3.1 Recommendation

1. **1a now:** snapshot commits (§1). No freeze, no push.
2. **Backup:**
   - re-run `pwsh -File C:\aiba\_e2e\backup-uncommitted.ps1`, then
     `pwsh -File C:\aiba\_e2e\backup-verify.ps1 -Backup D:\aiba_backups\<new stamp>`. The new HEADs are local-only, so
     the restore needs the bundles this writes.
   - Then copy that folder and `C:\aiba\_backups` off this PC.
   - Or, with an explicit push go, push backup branches, e.g.
     `git push origin feat/write-v2:refs/heads/backup/write-v2-20261209`. A non-`development`/`main` push runs no CI.
3. **1b, at the D73 green checkpoint:** commit the D73 files (§1.6).
4. **Merge `origin/development` into each feature branch** as its own authorized step:
   - `git fetch origin` first (the remote moved again after the 13:20 fetch), then redo the §2 trial merge on the new
     tip;
   - in place;
   - all write-v2 sessions paused, E2E stack stopped, nothing uncommitted but the §1.6 junk;
   - order onec → backend → frontend. Native needs no merge.
   - Do it at the next D boundary, not «when everything is done». Backend merge debt grows by about 95 commits a day
     (1326 in 14 days).
5. **Gates** (§3.4) on each merged branch, then an E2E re-proof on the local stack.
6. **Push** each branch only on its own explicit go. Then open **draft MRs** into `development`, plus a GitHub PR for
   native if wanted.
7. **Merge to `development`.** This is a dev-next deploy (§3.5), so it needs a separate go. Production stays closed
   (D52, D53).

### 3.2 Merge, not rebase — why

- The branches already integrate by merging `origin/development` (backend 99997545c, b498d87e6, 211e4ee3d; onec
  c363376, 5d3ff67; frontend 173526012, 4b71ea9f5, 0a09529a2). A rebase would have to flatten those merges.
- ee6648af2, 4ba7321 and 3ecd44944 (and the 10-15 merges) are already on the remote feature branches. A rebase
  rewrites them and needs a force push.
- One merge resolves each conflict once. A rebase replays every local commit across 1326 (backend) or 776 (frontend)
  upstream commits and can stop at each one.
- The snapshot commits stay exactly as built and tested, and the merge commit holds every resolution in one
  reviewable place.
- Undo is one step (§4).

### 3.3 Order across repos

| Stage | Order | Why |
|---|---|---|
| Local commits | native → onec → backend → frontend | The contract owners go first: `IPC_CONTRACT.md` §9 and `WRITE_V2_CONTRACT.md` live in native, and the module implements them |
| Merge with `development` | onec → backend → frontend | onec is the smallest gap (27) but decides the module API (typed exec path vs v2 ledger). The backend calls those routes, and the frontend calls the backend |
| Push / MR / merge to `development` | onec → backend → frontend; native release separately | The module stays compatible with old connectors (v2 rows go only to `command.v2` leases), so it can land first. The backend needs the module's new routes (`/api/internal/v2/writes`, corporate-cheque `kind`, retail day, `find_by_key`). The frontend needs the backend. Native is installed on the client PC (`tools/publish.ps1`), independent of CI |

### 3.4 Test gates

The commands below are the ones this project used (`LOCAL_E2E_RUNBOOK.md` L74–81, `.gitlab-ci.yml`, the logs in
`C:\aiba\_e2e`).

**Owner decision needed.** The standing rule is «no local cargo/vitest/tsc, push and let CI test». But CI runs no
tests on feature branches (§3.5), and `build:backend` dropped `cargo test` on 2026-11-26. So these local runs are the
only gate before `development`.

Rules for every run:
- Run one cargo build at a time. Another session may hold the build lock; wait, never kill it.
- C: has **14 GB free (98% used)** and backend `target\` is 16.6 GB (14:05). C: already filled once, on 12-02. Free space first,
  or set `CARGO_TARGET_DIR=D:\cargo-target\wv2-be` (a cold build takes about 15 min).

| Repo | Commands, run in the worktree | Last recorded result |
|---|---|---|
| native | Stop the native Supervisor first: the tests rebuild the Debug binaries it runs from (MSB3027). Then `dotnet build`; `dotnet test tests/OneC.Tests -v q --nologo` | 842/842 on 12-03 (status file L703), with live create-spec tests on the KAN and signum clones, rolled back. D66 tests were added later |
| onec | `ONEC_TEST_DATABASE_URL=postgres://aiba:aiba@127.0.0.1:25435/onec_wv2_test cargo test --bin aiba-onec`; then the CI form `cargo test -- --skip probe::tests::projection_version_matches_vectors --skip probe::tests::probe_hash_vectors --skip probe::tests::bucket_vectors` (CI: rust:1.88) | 894 passed, 1 ignored (12-09 12:11) |
| backend | `cargo test -p aiba-accounting --lib`; `cargo test -p aiba-bank-posting --lib`; `cargo test -p aiba-platform`; `LEDGER_TEST_DATABASE_URL=<throwaway DB with tenant_bootstrap.sql applied> cargo test -p aiba-platform --test write_ledger_db` (header example: `postgres://aiba:aiba@127.0.0.1:25432/aiba_avtoprov_test`); `cargo build -p aiba-api` (the E2E binary; the running E2E backend locks `target\debug\aiba-api.exe`, so keep it stopped until this build is done). Set `LEDGER_TEST_DATABASE_URL` for the whole accounting and platform runs, not only for `--test write_ledger_db`: today `onec_deferred`, `prixod`, `fiscal_cheque_days`, `avtoprovodka_events` and 6 more platform test targets read it, and the merge brings more (`write_ledger_boundary_db`, `write_crash`, `write_fault`, `write_mirror_dirty_db`, …). Without it they pass vacuously. Also set `MULTIBASE_TEST_DB` (the KREA-104 `multi_base_db` test in `prixod.rs`, run with `-- --ignored`) and `BANK_POSTING_TEST_DATABASE_URL` (3 bank-posting DB tests) | accounting lib 3707; bank-posting 1374; platform 240; ledger DB 25/25; D72 subset 140/140 (12-09 12:31) |
| frontend | `npm run typecheck` (= `tsc -b --noEmit`); `npm test` (= `vitest run`); `npm run lint` | writes 16/16, retry selector 54/54, avtoprovodka + kirim 773 pass. Baseline: 5 i18n «fill» tests also fail on clean HEAD (status file L648, L741–743) |

Frontend: `node_modules` is a junction to `C:\aiba\aiba-next\_wt-avtoprov-fe\node_modules`. Do not run `npm ci` here,
because it would rewrite the other worktree's packages. No install is needed: the lockfile is unchanged upstream.

**E2E re-proof after the merge.** Use `LOCAL_E2E_RUNBOOK.md` and the scripts in `C:\aiba\_e2e`, on clones and copies
only:

| Case | Script | Base |
|---|---|---|
| bank out/in, Live and Queue | — | eco copy, conn 3 |
| Kirim receipt, Queue and offline | `kirim\kan-purchase.ps1`, `crash-deferred.ps1` | KAN, conn 4 |
| corporate per-cheque | `corp-cheque.ps1`, `corp-queue.ps1` | Kanstik |
| card advance and monthly | `corp-card.ps1`, `corp-monthly-cases.ps1` | eco |
| retail day | `retail-day-live.ps1`, `retail-offline.ps1`, `retail-d72.ps1` | eco |
| duplicate guards | `guard\guard-live.ps1`, `guard-rows-live.ps1` | — |
| hung base | `hung-base.ps1` | — |

Then check resolve-not-landed and the duplicate override in the UI.

### 3.5 What CI actually does

From `origin/development` `.gitlab-ci.yml`:

| Repo | Push of a feature branch | MR into `development` | Merge into `development` |
|---|---|---|---|
| backend | no job | `test:backend-db`: manual, allow_failure (press play). It runs only the pos, warehouse and erp DB suites (`scripts/ci/run_db_tests.sh`), no write-v2 crate | `build:dev-next` + `deploy:dev-next` = **dev-next deploy**; `test:backend-db` also runs from a `development` schedule, if one is set up |
| onec | no job | no job | `test:cargo`, then `publish:registry` `:development` (dev fleet) |
| frontend | no job | no job | `deploy:dev-next` = **dev-next deploy**. Types and vitest are the developer's pre-push check |
| native | GitHub; no CI in the repo | — | — |

## 4. Steps — risks — rollback

| Step | Risks | Rollback |
|---|---|---|
| 1a. Snapshot commits (no push) | (1) A concurrent session moves HEAD or stages files: `precheck` stops and `update-ref <new> <old>` refuses. (2) Active sessions see HEAD move: their files are untouched, so tell them first. (3) Wrong content: `git status --short` after `land` must show only the expected lines, and the file counts must match §1 | `git update-ref refs/heads/<branch> <base> <new>`, then `git reset -q` (index only). The working tree was never touched. Old HEADs: backend 211e4ee3d, onec 5d3ff6708, native d8653ddcf, frontend 0a09529a2. Everything stays in `git reflog show <branch>` |
| 2. Backup and bundles, off-machine copy | Today every copy sits on this PC (C: and D:). Without bundles, a patch against a local-only HEAD cannot be restored. Do not copy `C:\aiba\_e2e` secrets; the scripts already exclude them. Never copy `D:\aiba_backups` as a whole: the incomplete `20261209-1310` still holds the pre-fix `e2e\backend.env` (§0.3) | Read-only. Restore recipe: `backup-uncommitted.ps1` header, plus `git fetch <bundle>` for local commits. A drill folder is in `D:\aiba_restore_check\` |
| 1b. D73 commit | Committing a half-done D73: commit only at the session's green checkpoint, by explicit paths (`git commit -- <paths>`) | `git reset --soft HEAD~1`; the files stay as they are |
| 3. Merge `origin/development` (per repo) | Semantic hotspots (§2), not only the textual ones. The backend merge pulls 854 changed files under the running E2E stack, so stop it first. Upstream `Cargo.toml`/`Cargo.lock` changed (+29 lines) and added a workspace crate (`crates/budget-core`): the next build fetches crates. The backend repo has an extra remote `glab-base` → `next/frontend.git`, so always name `origin` | Before the merge commit: `git merge --abort`. After it: `git reset --hard <pre-merge sha>` — safe only while `git status` shows nothing but the §1.6 untracked junk, because `reset --hard` leaves untracked files alone |
| 4. Gates + E2E re-proof | C: fills (14 GB free); the native Supervisor must be stopped; DB tests skip silently without their URLs; live tests write to the KAN, Kanstik and signum clones (allowed) and the eco copy only | Build output only. Delete the D: target dir. E2E residue is listed in STATUS-REPORT «Test residue» |
| 5. Push (each one authorized) | Wrong remote (`glab-base`). Secrets: check `git ls-tree -r HEAD --name-only` shows no `*.local.json` or `.env`, and the `ShellLessonsTests.cs` fixtures are fake. A pushed branch can only be rewritten by force push | A feature branch push changes nothing in CI. To withdraw it: delete the remote branch (`git push origin --delete <branch>`, needs its own go). Never force-push |
| 6. Draft MR + CI | Backend `test:backend-db` is manual and allow_failure, so a red result does not block. Read it, but it runs only the pos, warehouse and erp DB suites: green says nothing about write-v2 | Close the MR |
| 7. Merge to `development` (separate go) | It deploys dev-next. Boot migrations in the module (`store::migrate`, new index) and the backend (`tenant_bootstrap.sql`, idempotent `CREATE`/`ADD COLUMN IF NOT EXISTS`). Relay tenants see the relay-path changes (§1.3, §1.4) | `git revert -m 1 <merge>` on `development` and redeploy. The new `km.*` tables and columns stay; they are harmless and forward-only. Re-create the old onec index only if it was dropped |

## 5. Owner decisions

1. **Go for 1a + the backup now?** It touches no files and stops no session.
2. **Local test gates:** allow them this time (recommended; CI does not test feature branches), or accept that the
   dev-next deploy is the first test of write-v2: the MR's manual DB job runs only the pos, warehouse and erp suites.
3. **Merge timing:** in place, at the next D boundary after D73 (recommended). The alternative is a separate integration
   worktree while D73 continues. That needs your OK under the worktree rule, and the integration branch goes stale
   with each new D.
4. **Relay-path changes:** ship `contract_ref.rs`, payment history (Статья ДДС) and the contract-owner index with
   write-v2, or in their own MR first?
5. **Off-machine backup:** name a target, or allow the `backup/write-v2-20261209` branch pushes.
