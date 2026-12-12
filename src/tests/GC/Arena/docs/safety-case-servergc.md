# Arena scopes under server GC: third red team

> Stripped on `t3/arena-min`: the case matrix (section 2) went; the full record is in tag `arena-save-2026-12-10/candidate`. The three switches written U X S here are now one, `DOTNET_GCArenaScopes=1`; the site frame cache, size hints and the red-team programs are not on this branch.

The third red team reviewed arena scopes under **server GC** (stage 1: `DOTNET_gcServer=1 DOTNET_gcConcurrent=0`), at `95913585a25` and its successors on `t3/arena-integration-2` and `-3`. The first two red teams (`redteam/`, `redteam2/`, `safety-case.md`, `safety-case-2.md`) worked under workstation GC. This one attacks what is new with several heaps:
- per-heap arena state;
- cross-heap references;
- GC threads marking and relocating in parallel;
- heap count changes;
- threads moving between heaps;
- the oracle seeing every heap.

It also covers the context cap added in `364d1c21604`.

The cases live in `redteam-sv/`; the runner is `redteam-sv/run.sh`. Each case is one process (`Rsv.dll --only <case>`), judged by:
- **Content.** Every object a case keeps is re-read and compared field by field with what was written.
- **Survival.** The process must finish.
- **Time.** The case must finish before its watchdog, and before the script's `timeout`, which catches a hang with the EE suspended.

The oracle, poison mode and `HeapVerify` come from the environment. They abort the process on what they find, and the run script records the exit.

Shorthand:
- **U X S**: the scope switches `DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1`.
- **SV**: server GC. **W**: workstation GC.
- **R2, R12, K2, K12**: Release or Checked, with 2 or 12 heaps.
- **plain, oracle, poison, hv**: U X S alone, then with `GCArenaVerifyClose=1`, with `GCArenaPoisonReset=2`, or with `HeapVerify=1` (Checked only).

Configuration values are hexadecimal, so 12 heaps is `DOTNET_GCHeapCount=c`.

The heap count cases (`hc-*`) need DATAS, which a fixed `GCHeapCount` turns off. They run with `DOTNET_GCMaxHeapCount=<2|c>` as DATAS's upper bound, and with `DOTNET_GCDTargetTCP=28` (40%). With that target, the low phases of the case's pump shrink the heap count.

Line numbers below are at `364d1c21604` unless stated.

## 1. Mechanisms attacked

| Mechanism | Where | Cases |
|---|---|---|
| Re-homing on a heap count change: every state on a retiring heap moves, with its open and cached regions, to `heap_number % new_n_heaps`; the quarantine moves too | `gc/allocation.cpp` `arena_rehome` (6369 at `95913585a25`), called from `gc/dynamic_heap_count.cpp:1178` | `hc-pump`, `hc-pump-dense`, `hc-blocked`, `hc-detach`, `hc-poison-evict`, `hc-loh-hints` |
| Lock retry when the state was re-homed while waiting (`arena_lock_heap`); the slow path's `a_state_retry_allocate` | `allocation.cpp` `arena_lock_heap` (6307), `try_allocate_more_space` (3983-3991) | `hc-blocked`, `hc-lock-soup` |
| An active scope's slow path goes to `arena->heap`, never through `balance_heaps` | `allocate_more_space` (4522-4531) | `mig-affinity`, `mig-affmask`, `mig-noaffinitize`, `hc-noaffinitize` |
| The alloc heap moves into the state (tagged `gc_reserved_1`); `balance_heaps` during a diverted finalizable allocation writes it through | `gc/gc.h:231-250`, `arena_enter` (6641-6647), `arena_begin_divert` | `mig-divert`, `mig-affinity` |
| Per-heap mark and relocate walk (`arena->heap == this`), Checked `ARENA WALK TWICE` | `arena_walk_objects` (8145) | `par-mesh`, `par-mesh-wide`, `mig-divert` |
| Cross-heap escapes and the global escape table | barrier `vm/amd64/jithelpers_fastwritebarriers.S:383`, `arena_on_gc_start` (8058) | `xheap-old`, `xheap-escape-race`, `xheap-arena-to-arena` |
| The oracle under SV: no allocation lock across the suspension; `arena_check_strict` scans every heap number; `arena_check_contract` walks every heap | `arena_exit` (7041-7064), `arena_try_allocate` (7877), `arena_check_strict` (8706), `arena_check_contract` (8331) | `oracle-*`, `hc-oracle-ux-cap`, every case in oracle mode |
| Poison quarantine: a global ring under its own spin lock; eviction moves the region to the evicting heap | `arena_quarantine_region` (6087), `arena_quarantine_evict_oldest` (6045), `arena_cache_fresh_region` (6169) | `hc-poison-evict`, `lock-multiregion`, every case in poison mode |
| Pacing without an allocation lock (`GarbageCollectGeneration` directly), and the reset budget | `arena_trigger_gen0` (8834), `arena_pace_reset_budget`, `arena_exit` lock-free reset (7009-7016) | `hc-reset-pacing`, `lock-soup` |
| Thread detach: the parked gen0 quantum is retired under its own heap's lock before the arena heap's lock is taken | `arena_thread_detach` (7399) | `hc-detach`, `life-exit`, `life-threadpool-retire` |
| `GetTotalBytesInUse`: `arena_list_lock` then `gc_lock`; `arena_open_used_bytes` walks chains without the heap lock | `gc/interface.cpp:2014`, `arena_open_used_bytes` (8914) | `lock-soup`, `lock-multiregion` |
| `364d1c21604`: no arena context exposes `loh_size_threshold` bytes; a larger hint is committed whole and handed out through `hint_left` | `arena_context_cap`, `arena_block_size` (6790-6848), `arena_try_allocate` (7836-7880) | `loh-hints`, `hc-loh-hints`, `loh-accounting` |

## 3. Known performance findings A and B (no safety break)

Neither finding gives a wrong result, because a fold is always safe. Both make scopes stop resetting, which silently loses the feature's benefit. The driver keeps both as cases (`perf-site-tier0`, `fold-region-exhaust`). Each case prints `KNOWN PERF FINDING A` or `B` when it reproduces the finding, and still exits 100. Runtime fixes are left to the runtime's owners. Measured on `364d1c21604`; neither mechanism changed in `e4e9cd2a3a8`.

### A. A call site at Tier0 never resets, and the close check's back-off hides it

**Symptom.** `ArenaCloseCheck`'s `site-tier` test on Checked server GC, under other jobs' load, failed with `FAIL: site-tier: no clean close reset; reset=0 folds=~6500 ... skipped=~6500`, and passed when run alone.

**Mechanism.**
1. **Tier0 folds every close.** While the opener (`TierOpener`, `ArenaCloseCheck.cs:1022`) runs Tier0 code, its locals are untracked and reported live for the whole method. The scope's object is therefore a root at the exit call, and the close check folds every close (the precise walk, `vm/arenaclosecheck.cpp`). This is correct.
2. **The back-off engages.** After `ARENA_BACKOFF_FOLDS` = 3 folds in a row (`arenaclosecheck.cpp:133`), the site's back-off (`arenaclosecheck.cpp:962-1060`) skips the check and folds directly. It retries after 2, 4 … 2^8 closes (`ARENA_BACKOFF_MAX_SHIFT` = 8, line 134), and every retry at Tier0 folds again. The site key is the P/Invoke caller's return address, the stack depth and the enter site (`arenaclosecheck.cpp:962-964`).
3. **Recovery comes with Tier1.** Tier1 code has a different frame, so the depth changes, the key changes and the site starts fresh. In `site-tier-recovery` (a GC every 1,000 closes, Checked SV 12 heaps), resets resumed within one 500 ms bucket of the tier-up.
4. **Why the test failed.** It gives the opener 1.5 s (`ArenaCloseCheck.cs:1044`). The Checked JIT's background Tier1 compile can take longer than that when the machine is loaded.

**What it is not.**
- Not server GC: it reproduces identically under workstation GC, and on Release.
- Not `HeapVerify`, which was off in every repro.
- Not a GC landing mid-scope: a scope spilled or folded by a GC has no ranges, `CheckAndExit` returns before touching the site (`arenaclosecheck.cpp:941-945`), and such closes never count toward the back-off.
- My own CPU load (12 busy loops) did not reproduce it: Tier1 still arrived in time.

**Repro, load-free.** It holds Tier1 back for 10 s (hexadecimal setting) and fails every time on every configuration tried:
```
DOTNET_gcServer=1 DOTNET_GCHeapCount=c DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 \
DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 DOTNET_TC_CallCountingDelayMs=2710 \
  <Core_Root_Checked>/corerun ArenaCloseCheck.dll --only site-tier
#  -> FAIL: site-tier: no clean close reset; reset=0 folds=13622 ... skipped=13551
```
The same happened with `DOTNET_gcServer=0`, and on Release with either GC (`reset=0` each time). The driver's own repro is `Rsv.dll --only perf-site-tier0`: a child with the same delay made 92,000 closes, 0 of them reset and 91,273 skipped by the back-off.

**Default configuration.** Yes, without the delay setting:
- At start-up under load, every scope closed by a method still at Tier0 folds until that method tiers up.
- A method called fewer than 30 times (the call-count threshold) never tiers up, so its scopes always fold.
- Combined with finding B, the folds of a long Tier0 phase can use up the free regions, after which nothing resets even once Tier1 arrives, until something else causes a GC.

**Proposed fixes.**
- **Test.** Loop until the opener has tiered up, or until a clean close has reset, with a cap of about 30 s, instead of a fixed 1.5 s window. Alternatively, mark the opener `AggressiveOptimization` and test the back-off separately.
- **Runtime.** Do not count a fold toward the site's back-off when the frame that calls the exit is Tier0 code, which `EECodeInfo` can tell, since that fold is expected to disappear at the tier-up. This removes the skips at start-up but not the folds.

### B. Folds use up the free regions without starting a GC

**Mechanism.**
1. **The charge.** A fold threads every region of the scope onto the owning heap's gen0 list, a whole 4 MB basic region each. It charges the gen0 budget only the bytes used: `folded_bytes` (`gc/allocation.cpp:8023`), subtracted from `dd_new_allocation` (`8047`).
2. **No GC follows.** A scope that keeps one small object therefore consumes a region and charges about 100 bytes. Pacing (`arena_pace_gen0`, 8805) starts a GC only when that budget is used up.
3. **Server GC is hit first.** The budget is large under server GC, and a fold charges only its own heap's share, so no GC comes.
4. **The regions run out.** `get_free_region` eventually fails, and `arena_get_new_region` returns null (`allocation.cpp:7784`). The enter still succeeds but gets no region, and the slow path spills at once (`allocation.cpp:7903-7906`). Every later scope then runs in gen0 and its close is empty: no reset, no fold, nothing counted.
5. **Recovery waits for a GC.** Ordinary allocation is unaffected: 256 MB allocated afterwards without error. The next GC gives the regions back, and then 1,760 of 2,000 clean closes reset.

**Folds before exhaustion.** One thread folds every close (`Rsv.dll --only fold-region-exhaust`, Release, `364d1c21604`); nothing else allocates.

| Configuration | Folds before every later scope got no region | GCs during them | Closes without a region, of 200,000 |
|---|--:|--:|--:|
| SV, 12 heaps | 18,463 | 0 | 181,537 |
| SV, 2 heaps | 55,959 | 2 | 144,041 |
| W | 93,360 | 4 | 106,640 |

**Repro.**
```
DOTNET_gcServer=1 DOTNET_GCHeapCount=c DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 \
DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 RSV_MS=8000 \
  <Core_Root_Release>/corerun Rsv.dll --only fold-region-exhaust
#  -> KNOWN PERF FINDING B reproduced: 181537 closes got no region after 18463 folds
```

**Default configuration.** Yes. A 12-heap server whose scopes each keep a small object (and so fold) at a low ordinary allocation rate runs out of regions after about 18,000 such scopes, with no GC in sight. From then on the feature is off.

**Proposed fixes.**
- **Charge the region.** Charge a fold at least the committed size of each region it threads onto gen0 (or the region size), so that pacing starts a GC before the regions run out.
- **Pace instead of spilling.** When `arena_get_new_region` fails at enter or in the slow path, pace a gen0 GC (under server GC without any allocation lock, as `arena_trigger_gen0` already does), as an ordinary gen0 allocation that finds no region would, rather than spilling silently.

## 4. Not exercised, and what to attack next

NEXT
