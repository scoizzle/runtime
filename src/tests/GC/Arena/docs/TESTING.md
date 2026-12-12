# Arena scopes: test and measurement record

This is the record of every test, suite and measurement run against the arena scope prototype, kept so it can be quoted in an issue and a pull request. It is updated each time a result lands.

**Status of each entry**

- **Verified**: the integrator rebuilt the reported commit from clean and re-ran the commands. Only these should be quoted as results.
- **Reported**: a worker's own run, not yet re-run. Quote as preliminary.
- **Running**: started, no result yet.

Raw logs for every verified run are under `artifacts/arena/evidence/<date>-<what>-<commit>/` in the integrator's checkout (git-ignored; each folder holds the script that ran and its output).

## 1. Environment

| | |
|---|---|
| Base | `dotnet/runtime` `6d574553e55` (2026-12-03) |
| Branch | `arena-spike`, currently `80d3d5383c1`, not pushed |
| Machine | AMD Ryzen 5 2600X, 6 cores / 12 threads, 23 GB, WSL2 (Linux 6.6.87.2) |
| SDK | 12.0.100-alpha.1.26557.102 |
| Builds | `./build.sh clr.runtime+clr.corelib -c Release\|Checked -arch x64 -ninja`; first full `clr` build 716 s, `libs` 368 s |
| GC mode | Workstation, non-concurrent, regions. Reuse mode is inert under concurrent GC and unsupported under server GC |
| Timing rule | One timed run on the machine at a time (`artifacts/arena/with-build-lock.sh`); builds may overlap each other but never a timed run |
| Size of change | `src/coreclr`: 37 files, +5,406 / −9. `src/tests`: 29 files, +16,105 |

"12 threads" in every table means 12 threads on 6 physical cores.

The test sessions run inside a control group whose memory limit is 20,905,664,512 bytes (19,937 MB) on a machine with 24 GB. The runtime therefore treats memory as restricted and sets a heap hard limit of 75 percent of it, 15,679,248,384 bytes, in every run of every table unless a run says otherwise. The limit was read on 9 December 2026; runs before that date are assumed, not shown, to have had the same one.

## 2. Switches

All are off by default. With none set, no arena code path is taken.

| `DOTNET_` switch | Meaning |
|---|---|
| `GCArenaUnsafeNoBarrier=1` | Enables scopes: allocation routed to private regions, folded into gen0 at close |
| `GCArenaReuseAtClose=1` | Reuse mode: a closing scope's region is reset and reused (unsafe on its own) |
| `GCArenaSafeReset=1` | Safe reset: reset only when no escape was detected, fold otherwise |
| `GCArenaCheckSiteCache` (default 1) | Per-call-site cache in the close check |
| `GCArenaVerifyClose=1\|2\|3` | Oracle at close: 1 abort on a violation, 2 count it, 3 count and print what refers into the scope |
| `GCArenaEscapeTrace=1\|2\|4` | Print or count escaping stores |
| `GCArenaForceGen0=1` | Every scope inert (all allocation stays in gen0) |
| `GCArenaMaxSize`, `GCArenaQuantum`, `GCArenaPaceAtClose` | Cap, allocation quantum, gen0 pacing at close |
| `GCArenaAutoScope=N` | Stress mode (needs U X S): every thread allocates inside scopes closed with the safe-reset decision every N slow-path allocations and at thread exit; `GCArenaAutoScopeLog=<path>` appends counters 60–63 per process. See `repo-suites-results.md` |
| `GCArenaPoisonReset=1\|2`, `GCArenaPoisonQuarantine` | Detector for use after reset: the regions of a reset scope are poisoned (1) or also decommitted (2) and held in a quarantine of `GCArenaPoisonQuarantine` regions (default 4096) before reuse; a use reports `ARENA USE AFTER RESET` and aborts. Counters 64–65. See `stress-results.md` |
| `GCArenaResetGCBudget` (default 1 GiB) | Reuse mode: once the bytes reset at close since the last GC reach this, the closing thread starts a gen0 GC (counter 66); 0 = reset bytes never start a GC. See `repo-suites-results.md` (F2) |

Shorthand used below: **U X** = `GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1` (unsafe reuse); **U X S** adds `GCArenaSafeReset=1` (safe reset); **V1/V2/V3** = `GCArenaVerifyClose`.

## 3. Test programs

All live in `src/tests/GC/Arena/`, are run with `corerun`, and exit 100 on success.

| Program | What it checks | Sub-tests |
|---|---|---|
| `ArenaPlumbing` | The enter/exit entry points exist and are inert with switches off | 1 |
| `ArenaRouting` | Scope allocation goes to arena regions; objects survive the fold; accounting; GCs inside a scope; cap; nesting; exceptions; thread death; pacing | 11: `alive-after-exit accounting gc-in-scope-gen2 handles finalizable-and-large cap nesting-and-exceptions thread-death gc-in-scope-ephemeral stress pacing` |
| `ArenaReuse` | Size hint and reuse at close; memory is zeroed on reuse; spills; idle release; counting oracle | 12: `sized-fastpath overflow reuse zeroed gc-mid-scope threads spill zeroed-multi accounting enter-clear idle-release count-mode` |
| `ArenaReuse --violate <kind>` | A deliberate escape of each kind. Under U X V1 it must abort (exit 134) naming the reference; under U X S it must fold and keep the object intact | 9 kinds: `stack handle static syncblock threadstatic cctor lock exception arraypool` (plus `older`, `cap` under the fold contract) |
| `ArenaEscape` | Barrier half of safe reset: each store path folds the scope and the escaped object stays intact | 13: `static gen0-object same-scope array-copy interlocked list-growth gchandle-normal gchandle-weak weakreference cwt lock threads` and a clean scope |
| `ArenaCloseCheck` | Close-check half: the closing thread's own roots | 12: `clean keepalive out-param threadstatic exception opener-noopt opener-aggopt backoff threads site-cache site-threads site-tier` |
| `ArenaMisuse` | Misuse of the API (exit without enter, nesting, exceptions and thread ends that skip the exit, wrong-thread exit, enters in finalizers, cctors, locks) and runtime features inside scopes; every kept object re-read after the close, 1,000 more scopes and a GC | 33 cases (`--list`) |
| `ArenaRegex` | Regex inside reuse-mode scopes (its runner is created in the scope, not cached): results identical inside and outside scopes for every engine, threads mixing both, a kept `Match` folds its scope, match-only scopes reset | 4: `results threads kept reset` |

Every test above also runs with scopes inactive, where only its data checks apply. Each is also a repo test: `<Name>.csproj` sets its arena switches (`CLRTestEnvironmentVariable`), so `src/tests/build.sh -tree:GC` builds it and `src/tests/run.sh` runs it like any other GC test.

## 4. Detectors

| Detector | How it works | What it cannot see |
|---|---|---|
| Oracle, `GCArenaVerifyClose` | At each close, suspends the runtime and looks for references into the scope in the heap, stacks, handles and sync blocks | Anything the GC would not report; anything after the close; code that was not run |
| Data checks in tests | Escaped objects carry known contents, re-read after later scopes and GCs | Corruption of objects the test does not re-read |
| `DOTNET_HeapVerify=1` (Checked) | The GC's own heap verification | A stale reference that lands on a valid object |
| Benchmark checksum | Every measured iteration's result is checked against a scopes-off run | — |
| Poison and quarantine mode | **Running** (section 8) | |
| Generative fuzzer with a shadow model | **Running** (section 8) | |

Evidence that the oracle catches real misses: it aborted on a build with the thread-static check deliberately removed (worker's report), and it counted 173 misses on the rejected slot-log design (section 7).

## 5. Measurement harnesses

| Harness | What it measures |
|---|---|
| `ArenaBench` + `run-bench.sh` | Synthetic loop, 100 KB allocated per iteration. Shapes: 1 thread, 12 threads, 256 threads with 10 ms think time. GC counts, promoted bytes, pauses, peak memory, arena counters |
| `ArenaWork` + `run-work.sh` | Bodies `alloc json text compute framework leaky` (about 100 KB per iteration), optional background allocating threads, GC baselines (workstation, server, concurrent, 256 MB gen0). Throughput, p99/p99.9, share of iterations with a GC inside. `--fw-parts` runs parts of the framework body; `--cold --fresh-seeds` puts first use inside scopes |
| `run-escape-survey.sh` | Share of scopes that escape, by phase (iteration 1, 2–10, 11–100, 101–1,000, 1,000+) and by holder, using V3 |
| `aspnet/` (`run_matrix.py`) | A real Kestrel app on the arena runtime. Server pinned to 8 threads, client to 4. Requests/s, client latency, share of requests with a gen0 GC inside, pause share, peak RSS, reset/fold counts, close cost. `--safety` runs with V2 |
| Repo GC tests (`artifacts/arena/smoke/run-smoke.sh`) | The `src/tests/GC` tree, priority 0, 112 tests |

## 6. Verified results

### 6.1 Correctness, by commit

| Commit | What | Commands | Result |
|---|---|---:|---|
| early routing build (`Core_Root_f`; commit not recorded) | Repo GC tests: unmodified base ×3, arena build switch off, arena build with `GCArenaUnsafeNoBarrier=1` | 6 suite runs | 112 of 112 pass in every run, no differences from base. **Not yet repeated on the safe-reset tree** |
| `73194a54fa5` | Integration of routing, pacing, size hint, reuse, counting oracle | 50 | All pass. All 12 deliberate violations abort with exit 134 naming the right kind of reference |
| `124dce2688c` | Attribution oracle and escape survey | 20 | All as expected. Unsafe reuse crashes the framework body (`Destination is too short` in Regex) |
| `cb763c02c6e` | Barrier half alone | 44 | Passes. Folds heap, static, handle, sync-block, lock, ArrayPool escapes; stack, thread-static and exception escapes are left to the other half, as designed |
| `092c161e8e0` | Close-check half alone | 44 | Passes. Folds stack, thread-static and exception escapes; the rest is left to the barrier half, as designed |
| `6b2c339f089` | Both halves merged | about 90 | All pass. Nine escape kinds fold; V2 finds 0 misses on six bodies (4 threads × 2,000) and on json/framework/leaky cold at 12 threads × 1,000; unsafe reuse still crashes the framework body, safe reset runs it 10 of 10 |
| `a08b02334ba` | Close-check false-fold fix | 115 | All pass. `ArenaReuse` 30 of 30 with 0 check folds (23 of 30 before the fix); `enter-clear` and `idle-release` 20 of 20 each with original expectations; `HeapVerify=1` clean on Checked |
| `4a24fffe327` | Fold diagnosis (`--fw-parts`, escape trace) | 26 | All pass; part table reproduces exactly |
| `6b9ea4e7add` | Merge of the two above | 35 | All pass |
| `80d3d5383c1` | Per-site close-check cache | 47 + ASP.NET matrix | All pass, cache on and off. V2: 0 misses on six bodies and framework cold at 12 threads. ASP.NET safety run: 0 misses, 0 folds |
| `775bd60d882` (code identical to `30a0c24f823`) | Integrated branch: Regex change, auto-scope and poison modes, reset budget, allocated-bytes fixes, arena tests as repository tests | 185, from a clean checkout | All as expected. Seven suites on Release, Checked and with `HeapVerify` (29 of 29); oracle on five suites, nine escape kinds, six workloads warm and three cold (28 of 28, 0 misses); poison mode: nine escapes fault under the unchecked design on Release and Checked (18 of 18, one report each) and fold under safe reset (19 of 19 clean); red team 1: 72 held and the same 6 broken, all six caught by poison mode; red team 2: none broken, also under the oracle and poison mode; stress sample 30 of 30 clean; `libcoreclr.so` 5,108,824 bytes (+63,408). Reset budget on against off, 12 threads: alloc 260,071 against 263,372 iterations/s, json 35,321 against 36,085, framework 24,225 against 23,607 (short runs of 4,000 iterations per thread). Repository trees, run by the integrator on that Checked runtime after rebuilding the `GC` test tree from scratch with no exclusion file (exit 0): `GC` 119 of 119 with no setting, with U X S, and with U X S plus auto-scope plus the oracle; `JIT` 3,751 pass and 156 skipped under U X S plus auto-scope plus the oracle. Compared test by test with the integrator's run of the base `6d574553e55`: no test that passes on the base fails here (112 `GC` and 3,907 `JIT` tests in common; the 7 others are the arena tests, all passing). No `ARENA SAFE RESET MISS`, `ARENA CONTRACT VIOLATION`, `ARENA USE AFTER RESET` or assert in any log |

### 6.2 Performance

Median of 3 unless stated. Workstation non-concurrent GC.

**Synthetic loop (`ArenaBench`), `6b2c339f089`**

| Shape | No scopes | Unsafe reuse | Safe reset |
|---|--:|--:|--:|
| 1 thread, iterations/s | 58,086 | 99,184 | 93,639 |
| 12 threads | 59,281 | 787,120 | 660,903 |
| 256 threads, 10 ms think | 11,174 | 25,150 | 25,145 |
| GCs in the 12-thread run | 123 gen0, 8,776 gen1, 70 gen2 | 0 | 0 |

**Realistic bodies, 12 threads, unsafe reuse against GC configurations, `e0602ae9345`** (iterations/s; peak memory)

| Body | Workstation | Server GC | 256 MB gen0 | Reuse at close |
|---|--:|--:|--:|--:|
| JSON | 20,876; 69 MB | 35,347; 92 MB | 43,235; 318 MB | 49,469; 70 MB |
| Text | 28,986; 68 MB | 49,753; 92 MB | 67,986; 321 MB | 81,626; 69 MB |
| Compute | 30,943; 70 MB | 43,978; 91 MB | 59,263; 315 MB | 70,298; 79 MB |

Mixed load (12 scoped threads plus ordinary allocating threads): the share of scoped iterations with a GC inside fell from 12.0% to 0.00% (alloc) and 18.3% to 0.02% (JSON) at 100 MB/s of background allocation.

**Cost of safety, 12 threads**

| Measurement | Result |
|---|---|
| Barrier half against unsafe reuse | −10.5% (733,948 → 656,900 iterations/s) |
| Close-check half against unsafe reuse | −11% (628,895 → 559,892) |
| Both, synthetic loop | −16% |
| Both, alloc body | −15% (647,699 → 550,849) |
| Close check per close, `ArenaWork` (`80d3d5383c1`), cache off → on | alloc 1,128 → 494 ns; json 684 → 697 ns |

**Framework body (Regex, LINQ, reflection, caches), 12 threads**

| | No scopes | Safe reset | Scopes reset |
|---|--:|--:|--:|
| Whole body (`6b2c339f089`, 1 run) | 16,576 | 16,986 | 0% |
| Without the two Regex parts (`4a24fffe327`, 1 run) | 33,977 | 55,415 | 99% |

Fold share by part, 1 thread, 4,000 closes: all parts 4,000; Regex parts alone 4,000 each; without Regex 42; no parts 0.

**Regex creating its runner inside the scope (`4e3822e76a3`, verified; 83 commands, the one failure being the intended control)**, 12 threads, median of 3, iterations/s:

| Body | No scopes | Safe reset, stock Regex | Safe reset, changed Regex | Scopes reset |
|---|--:|--:|--:|--:|
| Whole framework body | 14,654 | 14,007 | 23,481 (1.60x) | 0% → 98.9% |
| Instance Regex part only | 28,047 | 26,153 | 73,761 (2.6x) | 0% → 100% |
| Static Regex part only | 91,128 | 33,436 | 102,439 (1.12x) | 0% → 100% |

With the stock Regex the static part ran at 37% of the no-scopes speed, every scope paying for the checks and then folding. Share of iterations with a GC inside on the whole body: 35% without scopes, 0.47% with the change. `ArenaRegex` (10,000 inputs, three engines, instance and static, seven operations) gives identical results inside and outside scopes, also under the oracle, on Release and Checked; with the stock Regex its reset sub-test fails (0 of 600 closes reset), which is the control. Fold share at 1 thread, 4,000 closes: 43 for the whole body, 1 for each Regex part.

**Escape survey (`124dce2688c`), share of scopes that escape with first use inside scopes**

| Body | 1 thread | 12 threads |
|---|--:|--:|
| alloc, text, compute | 0% | 0% |
| json | 2.1% | 1.1% |
| framework | 0.2% | 14.7% |
| leaky (escapes every 10th iteration by design) | 11.9% | 11.0% |

**Real ASP.NET requests, light (5–6 KB per request), 256 in flight**

Runtime `6b9ea4e7add`, app `1e690ead30b`:

| | Requests/s | p99 | p99.9 | Pause share | gen0 GCs | Peak RSS |
|---|--:|--:|--:|--:|--:|--:|
| Stock runtime, workstation | 72,239 | 7.26 ms | 10.41 ms | 16.8% | 1,848 | 185 MB |
| Arena runtime, switches off | 73,184 | 7.37 ms | 9.84 ms | 17.0% | 1,873 | 189 MB |
| Arena, safe reset | 74,278 | 6.83 ms | 10.00 ms | 3.9% | 444 | 187 MB |
| Stock runtime, server GC | 72,515 | 7.40 ms | 11.20 ms | 5.5% | 513 | 178 MB |

Runtime `80d3d5383c1` (close-check cache), safe reset against switches off:

| Endpoint, in flight | Requests/s | p99 | Close cost |
|---|--:|--:|--:|
| `/json`, 64 | 69,124 vs 66,038 (+4.7%) | 2.49 vs 2.69 ms | 865 ns |
| `/json`, 256 | 76,048 vs 72,854 (+4.4%) | 6.52 vs 7.26 ms | 915 ns |
| `/sync`, 64 | 63,031 vs 59,042 (+6.8%) | 2.75 vs 3.04 ms | 953 ns |
| `/sync`, 256 | 68,343 vs 67,032 (+2.0%) | 7.44 vs 8.04 ms | 953 ns |

100% of scopes reset in every safe-reset cell. Before the cache the close cost was 3.9–4.3 µs. The server was not saturated in this setup (client and server share one machine), so throughput differences are understated or masked. Unsafe reuse crashed in all 24 runs of the worker's matrix.

**Real ASP.NET requests, heavy synchronous (145 KB per request)**

Runtime `80d3d5383c1`, app `17cdd7e66cb`, integrator's run, median of 3 (range for requests/s):

| In flight | Configuration | Requests/s | p99 | p99.9 | Pause share | gen0 / gen1 GCs | Peak RSS |
|---|---|--:|--:|--:|--:|--:|--:|
| 64 | Workstation GC | 15,957 (15,902–16,000) | 12.3 ms | 19.1 ms | 39.9% | 1,263 / 4,359 | 204 MB |
| 64 | Server GC | 25,699 (25,168–25,841) | 7.9 ms | 13.2 ms | 21.1% | 1,472 / 1,066 | 194 MB |
| 64 | Workstation GC, 256 MB gen0 | 30,234 (29,273–30,585) | 6.8 ms | 11.1 ms | 2.6% | 51 / 301 | 417 MB |
| 64 | Arena, safe reset | 34,795 (32,479–35,118) | 5.8 ms | 9.5 ms | 1.6% | 239 / 0 | 163 MB |
| 256 | Workstation GC | 16,148 (15,812–16,376) | 41.1 ms | 68.2 ms | 42.2% | 1,197 / 4,066 | 220 MB |
| 256 | Server GC | 23,569 (22,387–25,026) | 29.1 ms | 92.9 ms | 23.2% | 1,106 / 852 | 237 MB |
| 256 | Workstation GC, 256 MB gen0 | 31,650 (28,647–31,762) | 17.3 ms | 25.2 ms | 4.6% | 369 / 0 | 431 MB |
| 256 | Arena, safe reset | 38,231 (37,061–38,457) | 14.5 ms | 22.7 ms | 2.6% | 263 / 0 | 192 MB |

100% of scopes reset; close cost 926–946 ns. Against server GC the arena is +35% at 64 in flight and +62% at 256, at lower peak memory. The worker's run of the same cells on the earlier runtime gave +43% and +56%.

**Heavy JSON (147 KB per request) and the awaiting endpoint**, same run:

| Endpoint, in flight | Configuration | Requests/s | p99 | Pause share | Peak RSS |
|---|---|--:|--:|--:|--:|
| Heavy JSON, 64 | Server GC | 9,342 | 25.1 ms | 10.4% | 211 MB |
| Heavy JSON, 64 | Workstation GC, 256 MB gen0 | 9,611 | 46.1 ms | 1.1% | 430 MB |
| Heavy JSON, 64 | Arena, safe reset | 10,283 | 24.4 ms | 1.3% | 184 MB |
| Heavy JSON, 256 | Server GC | 9,560 | 64.2 ms | 11.7% | 279 MB |
| Heavy JSON, 256 | Workstation GC, 256 MB gen0 | 10,538 | 54.2 ms | 2.0% | 469 MB |
| Heavy JSON, 256 | Arena, safe reset | 10,465 | 55.4 ms | 2.1% | 234 MB |
| Awaiting (146 KB across a 5 ms await), 256 | Workstation GC | 14,719 | 56.5 ms | 43.8% | 397 MB |
| Awaiting, 256 | Server GC | 11,623 | 40.8 ms | 53.4% | 363 MB |

Heavy JSON: 100% of scopes reset, close cost 1.5 µs (6.8–7.3 µs on the runtime without the per-site cache). The awaiting endpoint has no arena configuration. Under server GC it promotes and then loses 76% of what it allocates (the worker measured 77%); that figure uses the harness's sentinel method, which scales for collections the sentinel missed, and the scaling has not been reviewed. The safety run under the oracle (`GCArenaVerifyClose=2`, 64 in flight) found 0 misses on all four scoped endpoints.

## 7. Negative results and things not merged

| What | Result | Status |
|---|---|---|
| Unsafe reuse on framework code | Crashes: Regex (`Destination is too short`), and segfaults or stack overflows on plain ASP.NET JSON requests | Verified. Unsafe reuse is a measurement baseline only |
| Safe reset on the Regex-heavy framework body | Every scope folds; throughput level with no scopes; p99 10–30% worse | Verified |
| Slot log (re-check escaping slots at close), `t3/arena-escape-slot-log` `1cedc4f24be` | Only sound with a stop-the-world confirm at close. Framework body at 12 threads: 15,878 iterations/s with a 2% confirm budget (0.6% reset), 2,370 with no budget (81% reset), against 17,350 without the log. 173 misses before the confirm was added | Reported. **Not merged** |
| Request-wide arena across `await` | Design study verdict: no-go on cost. Study in `t3/arena-flow-aspnet-study` `1e690ead30b`, `docs/flow-arena-design.md` | Reported |
| Counting oracle on the 256-thread shape | Exceeded 900 s per run (a heap walk at each of 179,200 closes) | Cell dropped; the oracle is a diagnostic, not a timed configuration |
| Light ASP.NET requests before the close-check cache | Pause share fell 4x but throughput and p99 were level | Verified; superseded by the cache numbers above |

### 7.1 Red team findings (`ab3d9b45147`, verified)

A fresh-context reviewer attacked every claim the reset decision rests on: 68 attack programs in `src/tests/GC/Arena/redteam/`, claims and evidence in `docs/safety-case.md`. The integrator recompiled the suite and re-ran it on the verified `80d3d5383c1` runtimes: 66 held, 2 broke. No attack written in safe code succeeded. Both breaks use unsafe code, reproduce 10 of 10 on Release and 3 of 3 on Checked, and are caught by the oracle (exit 134).

| Attack | What it does | Why safe reset misses it | State |
|---|---|---|---|
| `store-cpblk-gen0` | `Unsafe.CopyBlockUnaligned` copies a reference into a gen0 object outside the scope | No write barrier runs, so no escape is recorded. Today's GC tolerates this only when the destination is in gen0 | **Open.** Not closable by fixing the instance |
| `xthread-stack-read` | A second thread copies a scope reference out of the owner's stack slot through a pointer | The close check scans only the closing thread's roots | **Open.** Not closable without scanning every thread at close |

A second team on a different model family (DeepSeek, `7e742d731e1`, `redteam2/`, `docs/safety-case-2.md`) derived its own claims list before reading the first team's, then wrote 15 further attacks, 12 of them in safe code: static constructors, thread-static growth, large-object and pinned-heap destinations, a native thread opening a scope, a dynamic method holding the exit, a thread dying with a scope open, struct returns and pending arguments at the exit. The integrator recompiled and re-ran them on Release, Checked and Release with the oracle: none broke safe reset. The small-cap case ran only in the worker's own configurations.

Close-check shortcuts: scan start at the exit call's frame, proven from the JIT sources; per-site cache, proven for today's code (it would need re-proving if `_ExitArenaScope` were ever inlined); ignoring words above the outermost managed frame, **plausible but not proven and not attacked**.

Not attacked: native threads and reverse P/Invoke opening a scope, explicit tail calls, collectible load contexts, GC and JIT stress, precompiled CoreLib, a small cap, a thread dying with a scope open, debugger and profiler.

### 7.2 Audit of unbarriered reference stores (`c973b274c58`)

A code audit of the runtime and libraries for stores that carry a reference into the GC heap without a hooked barrier, and for code that hands a stack reference to another thread; full tables in `docs/unsafe-code-audit.md`. The integrator re-ran the extended attack suite on the Release runtime (78 attacks: 72 held, 6 broken, the same six as reported) and re-counted one library figure (11 block-copy call sites, as reported). The Checked run and the remaining counts are the worker's.

- **No break reachable from safe code.** Six safe-code attacks on destinations that live outside the arena during a scope (large-object arrays through `Array.Copy` and `Array.Resize`, boxing an 88 KB struct, a pinned-heap array, a finalizable holder, an object in another thread's open scope) all folded through a recorded escape.
- **Runtime:** 8 unhooked store sites or groups. One can reach a destination outside the arena, and only from unsafe code: raw block copies (`cpblk`, `Unsafe.CopyBlock*`, `Buffer.MemoryCopy`, `NativeMemory.Copy`). Four more variants of that break were added (finalizable, pinned, other thread's object, large-object array); the large-object one is already incorrect under today's GC.
- **Libraries:** 1,804 call sites of raw-copy and reinterpreting APIs. 1,303 cannot carry a reference, 501 can and go through a barrier, 0 can and do not. The classification is a script plus hand review of 167 sites.
- **Stack references handed to another thread:** none found in the runtime or libraries.
- Not covered: the interpreter, precompiled CoreLib, Windows-only code (COM interop, thread pool, varargs), source-generated code, native shims, debugger and profiler callbacks.

## 8. Running or reported, not yet verified

| Work | Branch | State |
|---|---|---|
| Heavy requests (145 KB held per request) against workstation, concurrent, server GC, 256 MB gen0 and the arena; size sweep at 10, 35 and 68 KB | `t3/arena-heavy-premise` `17cdd7e66cb`, merged into `arena-spike` | Reported, 360 of 360 runs clean; integrator's re-run of the 64 and 256 in-flight cells in progress. At 256 in flight, `/heavy-sync`: server GC 25,171 requests/s, 21% paused, 236 MB; 256 MB gen0 31,590, 4.7%, 428 MB; arena 39,166, 2.5%, 193 MB. Awaiting endpoint under server GC: 77% of allocation promoted and then dead, 53% paused. Full tables in `aspnet/results/heavy-matrix.md` |
| Back off at enter for sites that keep folding | `t3/arena-enter-backoff` | Running. Preliminary: an inert scope matches no scopes (17,918 vs 17,958 iterations/s) |
| Regex creates its runner in the scope | `t3/arena-regex-scope-runner` `4e3822e76a3` | Reported; merged into the integration branch (section 8b) |
| Poison and quarantine mode; GC stress, JIT stress and tiering matrix; misuse tests; repo GC tests on the current tree | `t3/arena-poison-stress` `1a03c373b82` | Reported: `stress-results.md`; merged into the integration branch (section 8b) |
| Generative fuzzer with a shadow model, `ArenaFuzz.cs` | `t3/arena-fuzz` `e25f91b232f` | Campaign reported; checked by the integrator on the integrated runtime with seeds not used in the reported campaign: 300 seeds at 1 thread (10,710 scopes, 6,496 reset) and 60 seeds at 8 threads (16,978 scopes, 9,705 reset) on Release, 40 seeds on Checked with the oracle (1,402 scopes, 847 reset), all passing; the same 300 seeds with scopes off give the same digests; under U X the first seed fails with a wrong-type object; the F1 replay aborts 3 of 3 on Checked and passes with scopes off. The earlier campaign under U X S: Release 2,000 seeds at 1 thread and 500 at 8 threads, 200 each with tiering off, MinOpts and PGO off, and Checked with the oracle 300 and 100 seeds: no reachable object freed or reused, no oracle report; 54–62% of scopes reset. Under U X (unchecked) all 19 kinds of outside place are detected at the first seed. **Found F1:** with a size hint above the large-object threshold a large array is bump-allocated into the scope's region (Checked assert in `Object::ValidateInner`; 57 Checked seeds). Fixed on the candidate (`e4e9cd2a3a8`), verified there (section 8d); a Checked-build assert at exactly the threshold boundary is open (see the candidate's known problems) |
| Repo GC and JIT suites (priority 0) on base, switches off, U X S, and under the auto-scope stress mode with and without the oracle | `t3/arena-repo-suites` | Reported: `repo-suites-results.md` (no difference from base with scopes unused; under auto-scope one design finding, one accounting bug fixed, one oracle-only accounting gap open, no miss) |
| Server GC support, stage 1 (background GC off), `docs/server-gc-stage1-results.md` on its branch | `t3/arena-server-gc-stage1` `52f32a590b7` (+631 / −90 in `src/coreclr/gc`) | Verified on the candidate (`e4e9cd2a3a8`) except one stage (section 8d). The reported details: arena suites pass under server GC at 1, 2 and 12 heaps with DATAS on and off (60 of 60, and 24 of 24 with `HeapVerify`); oracle clean; red-team verdicts identical to workstation; repo GC tests identical to base under server GC. `/heavy-sync` at 256 in flight: stock server GC 25,188 requests/s, 20.8% paused, 234 MB; scopes on server GC 38,503 (+53%), 1.2% paused, 195 MB |
| Integrated branch: Regex change, auto-scope and poison modes, and fixes for the repo-suite findings (test-tree build, reset budget, allocated-bytes counter) | `t3/arena-integration` `763e0c367a4` | Reported: all acceptance steps pass; repo GC tree 119 of 119 in four arena configurations and JIT tree identical to base under auto-scope with the oracle. Verified (`775bd60d882`, section 6.1) |
| Plan for arm64 and other architectures and operating systems, `docs/arch-support-plan.md` | `t3/arena-arch-plan` `9bcb35d2479` | Reported; five code citations spot-checked. Recommends an escape-check stub in front of the unchanged barrier (an estimated 40–60 lines of assembly per assembler syntax, no per-architecture C++), with eight x64 experiments to run before any port. Raises one open safety question: an interpreted caller's operand stack is not seen by the close check |
| Design study: what server GC and background GC support would take (code reading only), `docs/server-gc-design.md` | `t3/arena-server-gc-study` `bb4016b8a01` | Reported; six of its code citations spot-checked by the integrator. Verdict: no fundamental obstacle; resetting a scope while a background GC is marking is the hardest part. It also found that the oracle scans only threads homed on heap 0, so it would under-report under server GC until fixed |

## 8b. Integration branch `t3/arena-integration` (Reported)

From `44f7417d967`, with `--no-ff` merges of `t3/arena-regex-scope-runner` (`4e3822e76a3`), `t3/arena-repo-suites` (`e0a5feb5369`) and `t3/arena-poison-stress` (`1a03c373b82`), then the three fixes the repo suites pointed out (`repo-suites-results.md` F0, F2, F4) and the clean-up for publishing. A worker's own runs; not yet re-run by the integrator.

**Ids made unique.** Arena counters: 60–63 auto-scope (opened, reset, folded, empty), 64–65 poison (quarantined, released; were 60–61 on their branch), 66 GCs started by the reset budget; `arena_cnt_count` 67. `GetArenaCounter` ids that are not counters: −1 uncharged hinted-block bytes, −2 safe reset in effect, −3 a parked quantum's unused bytes, −4 reuse mode in effect (was −3 on the Regex branch; read by `GC._InArenaScope`). Close flags: 0x1 fold, 0x2 stack hit, 0x4 stack cleared, 0x8 root hit, 0x10 back-off skip, 0x20 site cache hit, 0x40 site cache fill, 0x80 auto scope.

**The exit frame after the Regex branch.** `GC._ExitArenaScope` is now a managed wrapper around the QCall stub `_ExitArenaScopeCore`. `GCArenaCheckLog=4` shows the `InlinedCallFrame` in `_ExitArenaScopeCore` (18 words, no frame register) and, once the wrapper is rejitted with the stub inlined, in `_ExitArenaScope` itself (16 words). Each is a non-dynamic, non-collectible CoreLib method that holds an inlined P/Invoke, so the three shortcuts keep their argument: the scan still starts at that frame's call-site SP (the method saves all callee-saved registers and LSRA keeps no GC reference in one across the call; the wrapper, when not inlined, is an ordinary managed frame above the scan start); the site cache keys on the return address inside whichever method holds the frame, and each code version is its own key; the auto-scope close uses no conservative scan and no cache, only a precise walk from the top Frame, which is the same whatever method holds it.

**F0** (test tree): the seven test programs are repo tests (section 3); `ArenaBench.csproj` is gone (the benchmark is compiled with `csc` as before); the `aspnet/` projects are left out of the GC tree by one line in `src/tests/Common/dirs.proj` and one in `src/tests/GC/GC.csproj`. **F2** (no GC while scopes reset): `GCArenaResetGCBudget`, default 1 GiB. **F4** (`GetTotalAllocatedBytes(precise)` going backwards): a dying thread's context was subtracted twice while its arena state waited for the allocation lock; it is now retired before the wait. Details and numbers: `repo-suites-results.md`.

Measurements on the integration branch (Release, 12 threads, `--warmup 200 --scope-size 131072`, median of 3, iterations/s; GCs per run):

| Body | No scopes | Safe reset, budget off | Safe reset, budget 1 GiB (default) | Scopes reset | GCs started by the budget |
|---|--:|--:|--:|--:|--:|
| alloc | 59,685 (9,044 gen0, 8,943 gen1) | 640,222 (0 GCs) | 605,634 (78 gen0) | 100% | 78 |
| json | 20,381 (4,999 / 2,917) | 46,121 (0) | 45,673 (23) | 100% | 23 |
| framework | 18,166 (7,780 / 146) | 43,285 (99, paced folds) | 43,448 (99) | 98.9% | 0 |

The framework body now resets 98.9% of its scopes (0% before Regex created its runner in the scope). The budget's cost is within the spread of the budget-off runs for alloc (587,124–668,479) and about 1% for json; p99.9 for alloc rises from 192 to 572 µs (one budget GC pause). With no switch set, this build against `6d574553e55`: alloc 59,685 vs 58,588, json 20,381 vs 19,758 iterations/s (within run-to-run spread). `libcoreclr.so` Release: 5,108,952 bytes against 5,045,416 (+63,536, +1.3%).

## 8c. World-simulation workload (separate project, stock runtime first)

A game-server-like workload was built as its own project, off this repository, so that it is proven on a stock runtime before it is used against the prototype: a long-lived mutated world (zones, entities, inventories, logs), 13 command types over Kestrel with different allocation sizes and different things outliving the handler, a 120 Hz tick, up to 2,000 seeded pseudo-random clients, three handler modes (no scope calls, a scope around the whole handler, a scope around the compute part only), whole-world invariants, a deterministic replay, fault injection, and a terminal viewer. It binds the scope entry points by reflection and uses inert stubs when they are absent.

Reported on a stock .NET 11 runtime (Apple M3 Pro, macOS arm64), not yet run on the prototype: build clean; smoke in three modes with every response verified; replay digests identical across three seeds, three repeats and three modes; all seven injected faults detected and named; a 20-minute soak with 1,000 clients (89,242,102 responses, 41 invariant checks, no error) and a 5-minute large-world soak; baseline GC pause share at 1,000 clients 39% (workstation) and 7% (server). A sample was re-run independently by a second agent on the same machine and matched: build, smoke in the three modes (about 79,000 responses each, all verified, 5 of 5 invariant checks), the seed-1 replay digests identical across modes and equal to the reported ones, two injected faults detected and named, the same run clean without injection, and the viewer. (Its "clean" build finished in under a second, so it was probably incremental.) Next: run it on the prototype once the large-size-hint fix is in, because its path-finding command allocates large objects inside scopes (scopes off, safe reset, oracle, poison mode; workstation and server GC).

## 8d. Third integration (`t3/arena-integration-3`, `e4e9cd2a3a8`): the integrator's verification, 9 December 2026

The candidate is commit `e4e9cd2a3a8` on `t3/arena-integration-3`, not in this branch yet. It is the integrated branch of these documents, plus:

- arena scopes under server GC with background GC off;
- a back-off for call sites whose scopes keep folding;
- the generative fuzzer;
- a fix for the large-size-hint bug: no thread's allocation block may expose a large-object-sized space; the cost is one extra slow-path allocation per scope at a 128 KB hint, none up to about 83 KB;
- scopes made inert under conservative stack scanning (`DOTNET_gcConservative=1`);
- the close check folds when an interpreter frame is on the closing thread's stack;
- a fix so that GC stress's own long-lived string is not allocated in a scope;
- a poison-mode fix: the fresh cached region is committed as far as the size hint reached;
- the corrected `ArenaCloseCheck` test;
- `ArenaHeapCount` reworked so that it forces heap-count changes in both directions.

The checked record is `docs/int3-verification.md`, produced by `docs/tools/int3-record.py` from the run logs; the script exits non-zero when a result is not as required, and was shown to do so on altered inputs by an independent re-run.

### Verification stages

About 380 correctness runs under workstation and server GC pass or behave as their class requires.

| Stage | Result |
|---|---|
| Builds: Release, Checked, Regex library | Pass |
| Six suites on Release, Checked and with heap verification | Pass or behave as their class requires |
| Oracle | Pass |
| Poison mode | Pass |
| Both earlier attack suites | 78 attacks; the same 6 known unsafe-code breaks, identical under both GC modes |
| With the safety check off | The oracle reports all 9 deliberate escapes and poison mode faults on all 9, under workstation GC and under server GC with 2 and 12 heaps; the 6 known unsafe-code breaks are caught by poison mode |
| Fuzzer: 300 fresh seeds under each GC mode | Digests identical to the scopes-off run (0 differing of 300); the replay of the case that found the large-size-hint bug passes (it failed 3 of 3 before the fix) |
| Third review's native-code attacks: under conservative scanning | All 28 rows are inert with correct contents (6 read reused memory before the fix) |
| Third review's interpreter case | Folds with correct contents |
| Third review's six raw-pointer attacks | Still reset and read wrong under the precise GC, as documented (the stock GC invalidates the same pointers; poison mode catches each) |
| Heap-count changes under server GC | 6 of 6 runs pass, with arena state re-homed between 8 and 65 times per run and no oracle miss |
| Repository `GC` tree, workstation GC: scopes off, scopes on, and automatic scopes with the oracle | 122 of 122 each |
| Repository `JIT` tree, automatic scopes with the oracle | 3,751 pass, 156 skipped; no test that passes on the base fails |
| Repository `GC` tree, server GC: scopes off and scopes on | 121 of 122; the failure, `GC/API/GC/GetConfigurationVariables`, is an assert of the base commit (`dynamic_heap_count_data.new_n_heaps != old_n_heaps`, `gc/dynamic_heap_count.cpp:1029`) reproduced on the unmodified base runtime in 6 of 6 runs |
| Repository `GC` tree, server GC: automatic scopes with the oracle | Stopped after 38 of 122 tests: `GC/Scenarios/BinTree/thdtreegrowingobj` ended with `System.OutOfMemoryException`, and two test-runner processes crashed (exit codes 1 and 137). The stage still fails on the candidate. The explanation is the cause in problem (i): the oracle marks itself as a GC at each close, and with the heap hard limit a large-object allocation that meets those retries fails. The same configuration passes under workstation GC |

`ArenaHeapCount` needs a quiet machine: it failed twice with 'the heap count grew N and shrank 0 times' while builds and other tests were running, and passed 6 of 6 alone with 60 s per run; its 30 s variant is too short on this machine. This is a property of the test (it relies on the GC's own decision to change the heap count), not a wrong result of the runtime.

### Measurements on the candidate, verified

Machine: Ryzen 5 2600X, 6 cores / 12 threads; three repeats, medians; background GC off. The sessions ran inside a control group with a memory limit of 20,905,664,512 bytes (19,937 MB) on a machine with 24 GB. The runtime therefore sets a heap hard limit of 15,679,248,384 bytes (75 percent) in every run unless a run says otherwise. The limit was read on 9 December 2026; runs before that date are assumed, not shown, to have had the same one.

ASP.NET Core on Kestrel, heavy synchronous request (about 145 KB allocated), server GC, requests per second:

| In flight | Stock | Candidate, scopes off | Candidate, scopes on |
|---|--:|--:|--:|
| 64 | 25,930 | 25,553 | 36,290 |
| 256 | 25,489 | 25,478 | 39,678 |

At 256 in flight, stock against scopes on: p99 latency 23.4 ms against 12.9 ms; time paused in GC 20.3% against 2.4%; gen1 collections in 20 s 925 against 0; peak memory 237 MB against 171 MB.

Heavy JSON request, requests per second:

| In flight | Stock | Candidate, scopes off | Candidate, scopes on |
|---|--:|--:|--:|
| 64 | 8,961 | 9,397 | 10,532 |
| 256 | 9,336 | 9,310 | 10,659 |

Scopes were reset in all but at most 5 of the 200,000 to 800,000 opened per run; the close check cost 845 to 1,463 ns per close.

Synthetic workloads, 12 threads, iterations per second:

| Workload | Workstation, no scopes | Workstation, scopes | Server, no scopes | Server, scopes |
|---|--:|--:|--:|--:|
| Allocation loop | 59,274 | 580,339 | 76,322 | 591,635 |
| JSON | 20,469 | 45,763 | 34,391 | 41,425 |
| Framework mix | 18,159 | 42,254 | 29,097 | 41,288 |

Time paused in GC with scopes: 0.25% to 4.3%, against 21% to 50% without. Peak memory with scopes is at or below the same GC mode without them.

With scopes off, the candidate is within about 1% of the base runtime on the allocation loop and JSON (59,809 against 59,274 and 20,231 against 20,469 iterations per second; pause share 48.9% against 48.2% and 40.3% against 41.0%; median pause per collection equal). The framework-mix comparison is not like for like (the base uses the SDK's precompiled Regex library, the candidate a rebuilt one). An 80 KB size hint against a 128 KB one differs by at most 1% on all three workloads.

### Known problems of the candidate

Found by the server GC review and by the integrator's run. The first needs the oracle diagnostic to be on to make a correct program fail; none has produced wrong contents.

(i) **With the oracle on, under server GC with a heap hard limit, a large-object allocation can fail with `OutOfMemoryException`.** The cause is reported by the fix in progress (`t3/arena-fold-pacing`, from a diagnostic build): under server GC with a heap hard limit, the stock allocator gives up on a large-object allocation after two 'retry' results and returns null (`allocate_more_space`, large-object branch, `UOH_ALLOCATION_RETRY_MAX_COUNT` = 2), which surfaces as `OutOfMemoryException`. 'Retry' is returned whenever a GC is marked as started. The oracle (`GCArenaVerifyClose`) suspends the runtime at every scope close and marks itself as a GC while it does (about 100 times a second with 24 threads), so a large allocation that meets three of those in a row fails with almost nothing allocated (at the failure: 40 MB committed, 261 regions in use of a 74,764 MB reserved range, no commit failure). Neither the large-size-hint fix nor fold charging is involved.

Independent re-run on the unmodified candidate build (`e4e9cd2a3a8`, Release, server GC, 12 heaps, the review's `loh-hints` case, 10 runs of about 4 s each per configuration), verified:

| Configuration | Runs failing with `OutOfMemoryException` |
|---|---|
| Memory-limited control group (heap hard limit set by the runtime), oracle on | 2 of 10 |
| Memory-limited control group, oracle off | 0 of 10 |
| No memory limit, oracle on | 0 of 10 |
| No memory limit from the system, `DOTNET_GCHeapHardLimit=0x3a68e5800` set explicitly, oracle on | 2 of 10 |

Reported by the fix in progress, not re-run: 8 of 18 failing with the oracle and the limit on its diagnostic build; 0 of 40 without the oracle; 0 of 10 with the oracle and no limit. The server GC review's single failure in 4 runs without the oracle has not been reproduced in 50 runs (40 reported, 10 verified); it stays recorded as unconfirmed, not as disproved. So the failure needs two things together: the oracle diagnostic and a heap hard limit (which the runtime sets by itself in a memory-limited container or control group). Until the fix lands, do not run the oracle (`GCArenaVerifyClose`) under server GC with a heap hard limit in a program that allocates large objects; without the oracle the failure has not been reproduced. The fix is in progress on `t3/arena-fold-pacing`.

(ii) **Folds are not charged to the GC's budget.** A fold puts a whole 4 MB region on gen0's list but charges the GC's budget only for the bytes used, so folds do not start the collection that would free those regions. The review measured 18,463 folds with 12 heaps (no collection in that time), 55,959 with 2 heaps and 93,360 under workstation GC before scopes stopped getting regions; after that every scope runs as ordinary gen0 allocation until a collection happens. No failure of a program has been tied to this. Scopes under server GC should not be used where scopes fold often until the fix in progress (`t3/arena-fold-pacing`) lands.

(iii) **A slow warm-up makes a call site fold.** While the method that opens a scope still runs unoptimised (tier 0) code, its locals are reported live for the whole method, so every close folds (correctly), and after three folds in a row the close check backs that site off. The site recovers within about half a second of the optimised code arriving. A method called fewer than 30 times is never optimised, so its scopes never reset. A load-free reproduction exists (delaying tier-up); the proposed change is not to count folds from unoptimised code towards the back-off. Not started.

(iv) **A Checked-build assert at the large-object threshold boundary.** In Checked builds the assert the large-size-hint fix added, `(limit - pad) < loh_size_threshold` (`gc/allocation.cpp`, in `arena_try_allocate`), fires when an object of 84,993 to 84,999 bytes (aligned size exactly 85,000) is allocated inside a scope, in safe code, under both GC modes (reported by the server GC review: all 16 of its Checked runs of the two cases that allocate at that boundary). In Release builds no large object was placed in a scope region over 1,600 such boundary scopes, so it is either the assert that is one alignment unit too strict or an off-by-one in the cap; being settled on `t3/arena-fold-pacing`.

### Store catalogue: every kind of reference store (verified)

Test `ArenaStores` (commit `19b88f8979c`, branch `t3/arena-store-cases`, on top of the candidate; not in this branch): 123 named kinds of reference store in ten groups (field 10, array 11, references to slots 17, whole-value copies 8, bulk 23, freshly filled objects 24, atomics 6, reflection and dynamic code 11, runtime-mediated 9, raw memory 4), each run in up to two directions: a young ordinary object stored into an object of an open scope (a GC with the scope open must keep it and the read back through the scope object must be right), and a scope object stored outside its scope in up to four kinds of destination (promoted object, young object, static, another thread's object; the scope must fold at close and the holder must read the right contents after 1,000 further scopes). 465 case-and-direction lines per run.

Author's runs and an independent re-run from a clean checkout agree in every configuration:

| Configuration | Result |
|---|---|
| Scopes off (control) | 465 of 465, all report 'not in an arena' |
| Scopes on, workstation GC, Release | exit 100 |
| Scopes on, workstation GC, Checked | exit 100 |
| Scopes on, server GC, Release | exit 100 |
| Scopes on, server GC, Checked | exit 100 |
| Oracle, workstation GC | exit 100 |
| Oracle, server GC | exit 100 |
| Poison mode | exit 100 |
| `TieredCompilation=0` | exit 100 |
| `TieredPGO=0` | exit 100 |
| `ReadyToRun=0` | exit 100 |
| `JitStress=2` (Checked) | exit 100 |
| `HeapVerify=1` (Checked) | exit 100 |

Under workstation GC all 100 young-direction lines saw a GC walk the open scope (99 of 100 under server GC); of 365 outside-direction lines 353 fold and 12 reset, the 12 being three controls that store no reference (`default` assignment, `string.Concat(object)`, `StringBuilder.Append(object)`). The raw-memory group runs alone: `Unsafe.CopyBlock`, `Buffer.MemoryCopy` and `NativeMemory.Copy` over an array of references end with `AccessViolationException` after the scope resets (exit 134, Release and Checked); writing a reference's bits through a pinned pointer folds and reads correctly. These three calls are what the unsafe-code rule excludes; this is its reproducible demonstration. Not expressible as cases: `dynamic` member assignment (assembly not referenced by the test's compile), `TypedReference.SetTypedReference` (throws `NotSupportedException`), and three operations that take a GC handle to the object they fill. **What it does not show:** with today's full walk the young direction passes however the store was made; the catalogue is the input for the card verifier (not built), which must show each path sets its card before a card-driven scan is used.

### Server GC review: final table (verified)

Independent re-run on the candidate with the review's newest driver (51 cases), verified: 714 rows, 677 held, 9 skipped, 28 not held: 24 are the Checked-build assert at the large-object boundary (every Checked row of the three cases that allocate there); 2 are `OutOfMemoryException` with the oracle under the heap hard limit (the established cause); 1 is a Checked-build assert inside the runtime's event tracing (`EP_BUFFER_STATE_WRITABLE`) with the oracle on in a case that listens to GC events, cause not yet known (oracle suspension against an upstream fault: being separated by running it with scopes off); 1 is the first review's driver ending with a segmentation fault under server GC with heap verification after the known unsafe-code breaks. The review's own run had 700 rows with an earlier driver. Heap count changes: arena state was re-homed 77, 114 and 81 times in three 100-second runs with the count both growing and shrinking.

### Collectible types in an open scope (checked, no defect)

Test `ArenaCollectible` (commit `8074d8c7ed9` on branch `t3/arena-collectible`, on top of the candidate; not in this branch) asks whether an object of a collectible type (from an unloadable assembly) in an open scope keeps its type's loader alive across a GC, as on the stock runtime. Answer: yes. Six cases (instance, array, generic list, boxed struct, delegate, 2,000 instances); in each the type stays alive through three rounds of gen0 and gen1 collections with the scope open, the object works, and the type is unloaded at the end once nothing refers to it.

Verified by an independent re-run from a clean checkout: 8 runs, all exit 100: a scopes-off control, then scopes on under workstation GC Release and Checked, server GC Release and Checked, with the oracle, with heap verification (Checked), and with tiered compilation off.

The reason, from the code: the walk of open scopes reports the loader of each object of a collectible type before the object's fields (`gc/allocation.cpp`, `arena_walk_objects`, the `COLLECTIBLE_CLASS` block), as the normal mark code does.

### First verification of the fix (`b28c3902c65`): incomplete

Integration commit `b28c3902c65` is the fix merged with the two new tests and the review's driver. What the integrator's run established before it was stopped (verified, checked by the record script `cand-record.py`): builds pass; workstation lane 173 runs and server GC lane 166 runs, every run as its class requires except those listed next; fuzzer digests 0 differing lines of 300 against scopes off under both GC modes; the store catalogue and fold-pressure lane 16 of 16; the server GC review's matrix 714 rows: 705 held, 8 skipped, 1 broken, 0 crashed (the one broken row is the first review's driver on the known unsafe-code breaks; on the unfixed candidate the same matrix had 24 crashed and 4 broken), so the boundary assert and the out-of-memory rows are gone; the heap-count stage 6 of 6; no log of any lane contains `OutOfMemoryException` outside the deliberately unsafe cases.

Three things the run turned up, each handled in the record: (i) the `site-tier` sub-test of `ArenaCloseCheck` failed on three Checked configurations: its fixed 1.5 s window is too short on a loaded machine, on the unfixed candidate too (1 of 5 passes under server GC there in a side-by-side run), and the fix makes the warm-up longer (see the fold-cost paragraph below); the sub-test now waits for the first reset with a 30 s cap, and all 29 `ArenaCloseCheck` runs of the lanes pass with it on the same runtime; (ii) under conservative stack scanning `ArenaCollectible` reports 'scope inert, expected opened' (3 runs): the expected observation, since scopes are inert there by design; (iii) under conservative scanning one case of `ArenaMisuse` (a finalizer has not run when the case checks) failed once on Checked; a control shows the same failure with no arena setting at all (1 of 10; 2 of 10 with the settings; 0 of 5 under precise scanning; 0 of 5 on Release): a property of that test under conservative scanning.

**The defect:** a repository test (`GC/Regressions/v2.0-rtm/494226`: 20 million small arrays all kept, some pinned) under server GC with automatic scopes on Checked finishes in 7.7 s on the unfixed candidate and does not finish in 15 minutes with the fix, with or without the oracle. Cause: about one pinned object per folded region keeps the GC from freeing those regions; when the reserved range is used up, every new scope starts a collection for a region (the fix's new rule), that collection frees nothing, and the next scope starts another: about 20,000 collections of a 2 GB heap. The unfixed candidate at that point runs scopes without regions. Being corrected (after a region collection that produced no region, no further one until another collection has run; a bound for the case where each frees only a few), with a regression test; the verification restarts on the corrected commit. The candidate's code is therefore still not in this branch.

**What a fold costs now (reported, the fix's author; a property of the fix, not a defect).** A scope that folds is charged its committed pages, about 8.5 KB however little it used; one gen0 collection is started per about 520 small folds under workstation GC (480,000 folds, 918 to 926 collections) and per 330 to 500 under server GC. While the method that opens a scope runs unoptimised code every close folds, so the warm-up of a scope-opening method now causes collections it did not cause before: on Release 0 to about 43 gen0 collections before the first reset under workstation GC (180 to 197 ms) and 0 to about 10 under server GC (219 to 302 ms); on Checked the first reset comes about twice as late (581 to 1,129 ms under workstation GC with heap verification; 1,661 to 3,069 ms under server GC). Medians of 5 runs, unfixed against fixed.

**A rare out-of-memory without the oracle stays open.** Seen twice and never reproduced: once in 4 runs by the server GC review on the unfixed candidate, once on an intermediate build of the fix (`R12 plain hc-loh-hints`); not seen in 57 later runs by the fix's author nor in any lane of the integrator's run. It is unexplained.

### Cost when off (interim, reported)

Interim, reported, not verified, from 15 rounds of micro-benchmarks counting instructions. With every scope setting off, against the base: plain reference stores are unchanged; `GC.GetTotalAllocatedBytes` +121%; `Interlocked` exchange +7% and compare-and-swap +17% on references (about 15 instructions per call); small bulk reference copies +7% to +14%; creating a `WeakReference` +6% and a dependent handle +7%; `Regex` +2% to +4%. Micro-benchmarks of a collection show +42% (gen0), +54% (gen1) and +8% (gen2) instructions per collection; **the integrator's whole-workload runs show no difference in pause time or collection count with scopes off, and the discrepancy is not explained yet.** With scopes switched on but none open, reference stores through the barrier were 40% to 70% slower in micro-benchmarks and bulk copies up to 450% slower. Changes that remove these (among them installing the escape-tracking barrier only while a scope is open) are built and being measured. Item 4 of the minimum stays "Not met yet".

## Async scope (branch `t3/arena-flow`, not in this branch)

An async scope is built on branch `t3/arena-flow`, not in this branch and not ready. One arena per logical operation is carried by the operation's `ExecutionContext` across `await` and thread hops; every thread running part of the operation allocates in it; it grows by regions; at close it is retired and the next GC's marking decides: nothing marked, released whole; otherwise folded into the ordinary heap. Internal API `System.Runtime.ArenaFlowScope.Begin()`/`Dispose()`, switch `GCArenaFlow`. It is based on an earlier integration commit (`364d1c21604`), not yet rebased onto the candidate, which is why it is not published.

### Verified correctness

The async test passes 29 of 29 cases on Release and Checked under workstation GC (plain, oracle, poison, heap verification, JIT stress) at the first stage's commit. 16 deliberate-violation runs behave as designed (caught by the oracle and by poison mode on Checked; inert on Release). With the feature off an `await` resume costs 346 user-mode instructions on the base runtime and 346 on this build in tier-1 code with profile-guided optimisation (456 with the feature on and no arena open, 834 inside an arena), identical in three interleaved rounds.

### Defects found by reading reviews

Two independent reading reviews of the first stage found six defects the tests had not:

1. a mark-stack overflow did not rescan retired arenas (memory safety);
2. the mark list's sort range under server GC excluded retired arenas (memory safety; the cause of a Checked-build assert);
3. a path that lost track of regions when a record could not be allocated;
4. tokens repeating, so a stale captured context could attach to an unrelated operation;
5. the oracle's counting mode not protecting the object it reported;
6. with the card scan on, the loader of a collectible type was not reported.

All six are fixed (commit `d24b4ef834e`). Verified by running each new test case on a build of the old commit and of the new one: (2) old Release ends with a segmentation fault 3 of 3 and old Checked asserts 3 of 3, new passes 6 of 6; (4) old 4 false matches in 20,000 operations, new 0; (5) old fails 4 of 4, new passes 4 of 4; (6) old loses the loader with the card scan on, new passes; a separate fault in the async oracle (an interior stack root outside the heap range trips an assert on Checked) aborts 10 of 21 runs on the old build and 0 of 20 on the new with the same test program. (1) passes on the new build 6 of 6 with about 240,000 objects rescanned, but its failing 'before' is reported only (the author's build with the rescan disabled: heap corrupted 6 of 6), because the switch that forces the overflow exists only in the new code. (3) is fixed by reading; not testable without fault injection. The whole suite on the new commit: 33 passed, 1 skipped (large objects, waiting for the candidate's fix) on Release and Checked under workstation and server GC.

### Performance (ten cells verified; the rest reported)

Ten cells were independently re-run (verified) on an own build of commit `f8d5b04dd2d` (before the server GC memory fix and before pacing in code), with the author's reproduction script, ASP.NET, one arena per request, medians of 3 repetitions (10 s warm-up, 20 s measured), against the same runtime with the switches off:

| Cell | Configuration | req/s | p99 ms | pause % | gen0/gen1/gen2 | peak RSS MB | CPU us/req |
|---|---|--:|--:|--:|---|--:|--:|
| heavy-work (about 146 KB per request), 64 in flight, workstation GC | switches off | 6,369 | 36.76 | 16.5 | 3/198/6 | 345 | 344.0 |
| | arenas, original pacing | 6,324 | 17.60 | 22.2 | 1,091/0/0 | 194 | 359.5 |
| | arenas, pending budget 128 MB | 7,327 | 21.25 | 7.7 | 161/0/0 | 337 | 325.1 |
| heavy-work, 256 in flight, workstation GC | switches off | 13,613 | 62.73 | 45.4 | 0/205/0 | 394 | 306.1 |
| | arenas, original pacing | 12,282 | 38.88 | 43.9 | 510/268/0 | 348 | 322.4 |
| | arenas, pending budget 128 MB | 17,684 | 33.10 | 25.6 | 258/133/0 | 575 | 286.6 |
| heavy-work, 64 in flight, server GC | switches off | 6,816 | 32.52 | 18.8 | 208/500/0 | 208 | 354.7 |
| | arenas (before the memory fix) | 3,856 | 53.04 | 22.3 | 556/15/3 | 3,037 | 795.3 |
| work (about 7.7 KB per request), 64 in flight, workstation GC | switches off | 15,620 | 7.21 | 2.9 | 256/210/0 | 169 | 107.5 |
| | arenas, original pacing | 14,047 | 15.27 | 8.6 | 275/0/0 | 329 | 160.9 |

With the original pacing arenas are 1 percent slower at 64 and 10 percent slower at 256 on the large request and 10 percent slower on the small one; with the larger budget they are 15 and 30 percent faster on the large request, with p99 21.3 against 36.8 ms and 33.1 against 62.7 ms, at 575 against 394 MB peak RSS at 256; under server GC before the memory fix they are 43 percent slower with about 3 GB resident. The eight workstation cells are within 4 percent of the author's medians; the two server GC cells are 7 and 10 percent below the author's. In each cell one of the three repetitions ran at about two thirds of the other two (another job on the machine); the medians are of the two that agree. Not re-run: the 256-in-flight small request, the server GC cells other than this one, and everything after `f8d5b04dd2d` (the memory fix, pacing in code, the `AsyncLocal` carrier): those stay reported.

Since then (reported): (a) pacing is in code (the pending budget follows the stock gen0 rule, capped by memory load and the hard limit): under workstation GC in an untimed check 878 to 223 gen0 collections and 4,049 to 6,250 req/s with peak RSS 216 to 521 MB; under server GC about the same throughput and more collections (781 to 1,328), open. (b) the arena is now carried by an `AsyncLocal` whose change handler attaches and detaches; `ExecutionContext` and the thread-pool code are back to the base source. With the feature off an `await` resume costs the same instructions as the base in all four modes measured (346 default; 391 tier 1 without profile-guided optimisation; 397 with `TieredCompilation=0`; 1,817 with no tier-up; with precompiled CoreLib 346, 391, 455, 1,015), which removes the 23-instruction cost stated before; with the feature on, 384 with no arena open (was 456) and 986 inside an arena (was 834). The scope object and its context are now allocated inside the arena, the finalizer is gone, and a stale captured context can no longer attach to a later operation. (c) Two designs are written and reviewed by a second model family before any code: small operations sharing regions (verdict: sound with four corrections, now rules of the design), and a watermark so that only objects allocated since the last GC are walked in full (verdict: unsound as first written, one card rule was a case short; corrected). Neither is built.

### Open

The pacing budget in code; sharing regions between small operations and a card scan that starts at the carded object (both change the safety argument, to be written and reviewed before code); every arena region carries a card because the operation's own context object and the scope object are allocated outside the arena; the rebase onto the candidate; large objects in arenas; a fuzzer for async code.

## 8-MVP. What is proposed, and what it still lacks

Direction from the owner: propose only the minimum viable version, whatever the runtime team says that must consist of, and treat everything else as a bonus. Our guess at the minimum is the table at the top of `docs/design/features/arena-scopes.md`. Work still needed for that guess, in the order planned:

1. Cost when scopes are not in use: measure and remove (`t3/arena-off-cost`, running). Interim instruction-count results are in section 8d, "Cost when off".
2. Server GC and the enter back-off merged into the integrated branch and verified once: verified on the candidate (`e4e9cd2a3a8`, section 8d) except one server GC stage. The back-off stays outside the minimum.
3. Coexistence with background GC: scopes stand aside while one is in progress (designed, about 60 lines, not started).
4. A minimum branch cut from the verified branch: one opt-in setting, the unchecked modes and experiment settings removed, builds everywhere and does nothing where unsupported, the public experimental API. Not started; it waits for 1 to 3 because all of them change the same files.
5. The fix for the large-size-hint bug the fuzzer found: fixed on the candidate (`e4e9cd2a3a8`), verified there (section 8d); a Checked-build assert at exactly the threshold boundary is open (see the candidate's known problems); the replay of the failing case passes, where it failed 3 of 3 before. Still present in this branch.
5a. The close-check shortcut review (`t3/arena-shortcut2` `67c454859aa`, `docs/safety-case-3.md`, 13 native-code attacks): **proven for the precise GC; wrong under `DOTNET_gcConservative=1`**, where six attacks read reused memory (poison mode catches each; the oracle is silent, because it derives roots the same way as the close check). Fixed on the candidate (`e4e9cd2a3a8`) by making scopes inert under conservative stack scanning, verified there (section 8d); still present in this branch. The shortcut is what lets 13.5% of `ArenaRegex`'s scopes reset and nothing else measured.
5b. Found by the same review and now explained: `ArenaCloseCheck --only site-threads` failed its accounting (resets 11,101 to 11,108 against 11,100 clean closes), most often with `GCArenaCheckLog` on. **Cause: the test** (`t3/arena-site-threads` `686b84c315b`, test file only). Each of its 8 threads opens one clean scope before the loop that was never counted, so the limit was 8 too low; a gen2 GC landing during a scope normally hides the difference by turning a few clean closes into empty ones, and logging makes that rarer. The corrected test checks every keeping close on the closing thread's own state (`_GetArenaCounter(-5)`). Worker: 0 of 1,060 keeping closes reset in every traced run; original test 43 of 50 fail with logging and 13 of 50 without on Release; corrected test 140 of 140 pass. **Integrator's re-run** on a separate clean build of `364d1c21604` (Release, shared lock): original test 11 of 12 fail with `GCArenaCheckLog=3` (resets 11,102 to 11,108) and 3 of 12 fail without; corrected test 12 of 12 pass with logging, 12 of 12 without, 4 of 4 under the oracle; the full corrected `ArenaCloseCheck` exits 100 (13 tests). Evidence: `artifacts/arena/evidence/2026-12-08-site-threads-686b84c315b/`.
6. An independent attack on scopes under server GC (`t3/arena-servergc-redteam`: heap count changes, threads changing heap, cross-heap references, parallel mark and relocate, lock ordering, the oracle and poison mode on every heap). It found the large-object out-of-memory failure and the fold problem of section 8d; its final table is verified there (section "Server GC review: final table (verified)"). It is published only after this and the integrator's own run. The fold-pacing fix is `t3/arena-fold-pacing` at `b28c3902c65`, whose first verification is incomplete (section 8d, "First verification of the fix").
7. The world-simulation workload on the prototype (`desktop-prototype` in its own repository, running: correctness stress under safe reset, the oracle and poison mode, then performance).
8. The repository's 48-hour GC stress run (not started; better suited to a rented machine).

## 8a. Ready to open the issue when

Conditions set for opening the design discussion. Each needs the integrator's own re-run, not only a worker's report.

- [ ] **Safety:** poison mode proven to detect each escape kind; the fuzzer campaign, the stress matrix, the misuse tests and the repo GC and JIT suites (as they are, and under auto-scope) complete; no open memory-safety failure, or each one understood and written up.
- [ ] **Safety case:** the red team's first pass is in (section 7.1). Still open: the two unsafe-code breaks need a decision (close the class, or state the guarantee as covering safe code only and say what unsafe code must not do); the unproven shortcut must be proven or switched off; the areas it did not attack must be covered.
- [ ] **No unsafe mode in what is proposed:** unsafe reuse stays a measurement baseline in this branch and is not part of any pull request.
- [x] **Headline number:** the heavy-request matrix is complete and the 64 and 256 in-flight cells were re-run (section 6.2). The safety run under the oracle on all four scoped endpoints found 0 misses (heavy synchronous 15,240 scopes, heavy JSON 12,525, light JSON 16,457, light sync 15,250).
- [ ] **Framework code:** the back-off and Regex results in, so the issue can say what Regex-heavy code gets.
- [x] **Server GC:** stated as unsupported, with the design study to point to.
- [ ] **`await`:** stated as out of scope, with the awaiting heavy-request numbers as the motivation.
- [x] **Design document** (`docs/design/features/arena-scopes.md`, to be updated as the remaining results land) in the shape of `docs/design/features/` (problem, goals, prior art, validation, design, compatibility, future work), including why this must be in the GC and what differs from the earlier proposals that were not accepted: dotnet/runtime #5633, #7175, #57291, #135986 and the in-GC proof of concept dotnet/coreclr#15135.
- [ ] **Cost when scopes are not in use** (raised to a priority by the owner, ahead of background GC): precise micro-benchmarks and a disassembly comparison of the base runtime against the feature off and against the feature enabled with no scope opened, then removal of whatever they show (branch `t3/arena-off-cost`, running). So far only macro comparisons exist, which show no difference beyond run-to-run spread; that is not evidence of zero cost.
- [ ] **Cost when off (earlier wording):** allocation fast path, write barrier and pauses unchanged, and binary size. Measured so far: `libcoreclr.so` Release x64 grows from 5,045,416 to 5,101,384 bytes (+55,968, +1.1%) between `6d574553e55` and `80d3d5383c1`.

Source for the last two and for the list below: a survey of 30 merged community pull requests and eight design-level cases, in `artifacts/arena/research/community-contribution-scrutiny.md` (reported by a worker; nine of its facts spot-checked against GitHub and the repo docs).

**Needed before a pull request, not before the issue**

- A 48-hour GC stress run on a debug build: `docs/project/garbage-collector-guidelines.md` requires it for changes to `gc_heap`.
- Direction agreed on the issue by a GC owner (`docs/area-owners.md`: `area-GC-coreclr`).
- The change split into focused pull requests, and the eleven `GCArena*` switches cut down to what a reviewer would accept.
- Feature-off and feature-on runs on the GC benchmarks in dotnet/performance and one realistic app.
- A statement for each of NativeAOT, standalone GC (`clrgc`), 32-bit, diagnostics (DAC/cDAC, SOS, EventPipe): supported, or explicitly not.

**When the running passes finish, update `docs/design/features/arena-scopes.md`** (and the published branch with it):

- move each "Reported; repeat in progress" and "Running" row of its safety table to its final status, with the final counts (poison mode, stress matrix, misuse cases, repo suites under auto-scope, fuzzer campaign);
- replace the Regex row marked "reported" with the re-run numbers;
- rewrite the "Limits and open questions" entries for the reset-byte budget, the back-off and server GC from "in progress" to what was built and measured;
- update the binary-size and cost-when-off figures from the integrated build;
- correct anything a re-run contradicted.

## 8b. Published snapshot

This branch is public at `https://github.com/scoizzle/runtime`, branch `arena-scopes`, as commits on `dotnet/runtime` `6d574553e55`. The first three commits are the snapshot whose `src/coreclr` tree is byte-identical to the verified commit `80d3d5383c1`. The commits after them bring it to the integrated branch (Regex change, auto-scope and poison modes, reset budget, allocated-bytes fixes, arena tests as repository tests), whose code is identical to the verified commit `775bd60d882`. Machine-local paths and personal details are removed from the published tree; nothing else differs from the working branch. Server GC support and the enter back-off are not in it yet.

## 9. Not tested

- Server GC and concurrent GC with scopes active (unsupported).
- arm64 and Windows.
- Precompiled (ReadyToRun) framework code: every run used an IL-only CoreLib.
- GC stress, JIT stress, unoptimised code and forced on-stack replacement (in progress, section 8).
- Misuse of the API: wrong-thread exit, exceptions through an open scope, a thread ending with a scope open (in progress).
- The repo GC tests on any commit that contains safe reset (in progress).
- The repo JIT tests on any arena build (in progress).
- Library test suites run inside scopes.
- An independent review of write-barrier coverage in the VM.
- A saturated server with a separate load-generating machine.
- Debugger, profiler and EventPipe interactions.

## 10. Reproducing

```bash
# build and lay out a runnable root
./build.sh clr.runtime+clr.corelib -c Release -arch x64 -ninja
mkdir -p artifacts/arena/Core_Root_Release
cp -a <a libs-complete Core_Root>/. artifacts/arena/Core_Root_Release/
B=artifacts/bin/coreclr/linux.x64.Release
cp $B/libcoreclr.so $B/libclrjit.so $B/corerun $B/IL/System.Private.CoreLib.dll artifacts/arena/Core_Root_Release/

# compile a test
CRR=artifacts/arena/Core_Root_Release
.dotnet/dotnet $(ls .dotnet/sdk/*/Roslyn/bincore/csc.dll | head -1) -nologo -nostdlib -noconfig -o+ -unsafe \
  $(for f in $CRR/System.Private.CoreLib.dll $CRR/System.Runtime.dll $CRR/System.*.dll; do echo -r:$f; done | sort -u) \
  -out:artifacts/arena/out/ArenaEscape.dll src/tests/GC/Arena/ArenaEscape.cs

# run under safe reset with the oracle
DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 \
DOTNET_GCArenaSafeReset=1 DOTNET_GCArenaVerifyClose=1 $CRR/corerun artifacts/arena/out/ArenaEscape.dll   # exit 100
```

Benchmarks: `src/tests/GC/Arena/run-bench.sh`, `run-work.sh`, `run-escape-survey.sh`; ASP.NET: `src/tests/GC/Arena/aspnet/README.md`.

## 11. Keeping this current

Each result is added here when it lands: first as **Reported** in section 8, then moved to section 6 or 7 once the integrator has re-run it, with its evidence folder copied out of temporary storage. A result that contradicts an earlier row replaces that row and is noted in section 7.
