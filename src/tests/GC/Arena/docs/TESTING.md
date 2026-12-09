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
| GC mode | Workstation, non-concurrent, regions. Server GC with background GC off (`DOTNET_gcServer=1 DOTNET_gcConcurrent=0`) is supported from the second integration (section 8c; stage 1 of `server-gc-design.md`). Scopes are inert under concurrent (background) GC |
| Timing rule | One timed run on the machine at a time (`artifacts/arena/with-build-lock.sh`); builds may overlap each other but never a timed run |
| Size of change | `src/coreclr`: 37 files, +5,406 / −9. `src/tests`: 29 files, +16,105 |

"12 threads" in every table means 12 threads on 6 physical cores.

## 2. Switches

All are off by default. With none set, no arena code path is taken.

| `DOTNET_` switch | Meaning |
|---|---|
| `GCArenaUnsafeNoBarrier=1` | Enables scopes: allocation routed to private regions, folded into gen0 at close |
| `GCArenaReuseAtClose=1` | Reuse mode: a closing scope's region is reset and reused (unsafe on its own) |
| `GCArenaSafeReset=1` | Safe reset: reset only when no escape was detected, fold otherwise |
| `GCArenaCheckSiteCache` (default 1) | Per-call-site cache in the close check |
| `GCArenaEnterBackoff` (default 1), `GCArenaBackoffWindow`, `GCArenaBackoffThreshold`, `GCArenaBackoffProbe`, `GCArenaBackoffProbeCap`, `GCArenaBackoffRecover` | Enter back-off (needs U X S): an enter with a site id (`GC._EnterArenaScopeAt`) whose site's last W closes folded more than T% returns false without opening a scope, with a probe every K enters (K doubles per folding probe up to the cap; R resetting probes end it). Per thread, kept by the EE; counters 67–70. Enters without a site, and auto scopes, are never backed off (section 8c) |
| `GCArenaVerifyClose=1\|2\|3` | Oracle at close: 1 abort on a violation, 2 count it, 3 count and print what refers into the scope |
| `GCArenaEscapeTrace=1\|2\|4` | Print or count escaping stores |
| `GCArenaForceGen0=1` | Every scope inert (all allocation stays in gen0) |
| `GCArenaMaxSize`, `GCArenaQuantum`, `GCArenaPaceAtClose` | Cap, allocation quantum, gen0 pacing at close |
| `GCArenaAutoScope=N` | Stress mode (needs U X S): every thread allocates inside scopes closed with the safe-reset decision every N slow-path allocations and at thread exit; `GCArenaAutoScopeLog=<path>` appends counters 60–63 per process. See `repo-suites-results.md`. Active under server GC too (section 8c) |
| `GCArenaPoisonReset=1\|2`, `GCArenaPoisonQuarantine` | Detector for use after reset: the regions of a reset scope are poisoned (1) or also decommitted (2) and held in a quarantine of `GCArenaPoisonQuarantine` regions (default 4096) before reuse; a use reports `ARENA USE AFTER RESET` and aborts. Counters 64–65. See `stress-results.md`. Active under server GC too: one process-wide quarantine (section 8c) |
| `GCArenaResetGCBudget` (default 1 GiB) | Reuse mode: once the bytes reset at close since the last GC reach this, the closing thread starts a gen0 GC (counter 66); 0 = reset bytes never start a GC. See `repo-suites-results.md` (F2). Under server GC the count is process-wide, not per heap (section 8c) |

Shorthand used below: **U X** = `GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1` (unsafe reuse); **U X S** adds `GCArenaSafeReset=1` (safe reset); **V1/V2/V3** = `GCArenaVerifyClose`.

## 3. Test programs

All live in `src/tests/GC/Arena/`, are run with `corerun`, and exit 100 on success.

| Program | What it checks | Sub-tests |
|---|---|---|
| `ArenaPlumbing` | The enter/exit entry points exist and are inert with switches off | 1 |
| `ArenaRouting` | Scope allocation goes to arena regions; objects survive the fold; accounting; GCs inside a scope; cap; nesting; exceptions; thread death; pacing | 11: `alive-after-exit accounting gc-in-scope-gen2 handles finalizable-and-large cap nesting-and-exceptions thread-death gc-in-scope-ephemeral stress pacing` |
| `ArenaReuse` | Size hint and reuse at close; memory is zeroed on reuse; spills; idle release; counting oracle; large objects inside hinted scopes go to the large object heap | 13: `sized-fastpath overflow large-objects reuse zeroed gc-mid-scope threads spill zeroed-multi accounting enter-clear idle-release count-mode` |
| `ArenaReuse --violate <kind>` | A deliberate escape of each kind. Under U X V1 it must abort (exit 134) naming the reference; under U X S it must fold and keep the object intact | 9 kinds: `stack handle static syncblock threadstatic cctor lock exception arraypool` (plus `older`, `cap` under the fold contract) |
| `ArenaEscape` | Barrier half of safe reset: each store path folds the scope and the escaped object stays intact | 13: `static gen0-object same-scope array-copy interlocked list-growth gchandle-normal gchandle-weak weakreference cwt lock threads` and a clean scope |
| `ArenaCloseCheck` | Close-check half: the closing thread's own roots | 12: `clean keepalive out-param threadstatic exception opener-noopt opener-aggopt backoff threads site-cache site-threads site-tier` |
| `ArenaMisuse` | Misuse of the API (exit without enter, nesting, exceptions and thread ends that skip the exit, wrong-thread exit, enters in finalizers, cctors, locks) and runtime features inside scopes; every kept object re-read after the close, 1,000 more scopes and a GC | 33 cases (`--list`) |
| `ArenaRegex` | Regex inside reuse-mode scopes (its runner is created in the scope, not cached): results identical inside and outside scopes for every engine, threads mixing both, a kept `Match` folds its scope, match-only scopes reset | 4: `results threads kept reset` |
| `ArenaBackoff` | Enter back-off: an always-escaping site goes inert (≥95% of enters after warm-up), a site that stops escaping comes back, a clean site interleaved with a dirty one always resets, 8 threads, the cost of an inert enter; `GC._InArenaScope` follows every enter and exit | 5: `always-escape recover interleaved threads cost` |
| `ArenaHeapCount` | Server GC only (SV U X S): scopes open and close on 12 threads, some held open across GCs and some escaping, while DATAS grows and shrinks the heap count (arena state re-homed, counter 15); fails if the heap count never changed. `--seconds N` (repo test: 30) | 1 |

Every test above also runs with scopes inactive, where only its data checks apply, and every one but `ArenaHeapCount` (server GC only) runs under workstation and server GC with background GC off. Each is also a repo test: `<Name>.csproj` sets its arena switches (`CLRTestEnvironmentVariable`), so `src/tests/build.sh -tree:GC` builds it and `src/tests/run.sh` runs it like any other GC test.

## 4. Detectors

| Detector | How it works | What it cannot see |
|---|---|---|
| Oracle, `GCArenaVerifyClose` | At each close, suspends the runtime and looks for references into the scope in the heap, stacks, handles and sync blocks | Anything the GC would not report; anything after the close; code that was not run |
| Data checks in tests | Escaped objects carry known contents, re-read after later scopes and GCs | Corruption of objects the test does not re-read |
| `DOTNET_HeapVerify=1` (Checked) | The GC's own heap verification | A stale reference that lands on a valid object |
| Benchmark checksum | Every measured iteration's result is checked against a scopes-off run | — |
| Poison and quarantine mode | **Running** (section 8) | |
| Generative fuzzer with a shadow model (`ArenaFuzz`) | Reported: `fuzz-results.md`; found F1 (large objects inside hinted scopes), fixed in section 8c | |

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

Heavy JSON: 100% of scopes reset, close cost 1.5 µs (6.8–7.3 µs on the runtime without the per-site cache). The awaiting endpoint has no arena configuration. Under server GC it promotes and then loses 76% of what it allocates (the worker measured 77%); that figure uses the harness's sentinel method, which scales for collections the sentinel missed, and the scaling has not been reviewed. The safety run under the oracle is still in progress.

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
| Back off at enter for sites that keep folding | `t3/arena-enter-backoff` `9ea35d6f8de` | Reported; merged into the second integration branch (section 8c). Preliminary: an inert scope matches no scopes (17,918 vs 17,958 iterations/s) |
| Regex creates its runner in the scope | `t3/arena-regex-scope-runner` `4e3822e76a3` | Reported; merged into the integration branch (section 8b) |
| Poison and quarantine mode; GC stress, JIT stress and tiering matrix; misuse tests; repo GC tests on the current tree | `t3/arena-poison-stress` `1a03c373b82` | Reported: `stress-results.md`; merged into the integration branch (section 8b) |
| Generative fuzzer with a shadow model; campaign of at least 2,500 seeds | `t3/arena-fuzz` `e25f91b232f` | Reported: `fuzz-results.md`; merged into the second integration branch (section 8c) |
| Repo GC and JIT suites (priority 0) on base, switches off, U X S, and under the auto-scope stress mode with and without the oracle | `t3/arena-repo-suites` | Reported: `repo-suites-results.md` (no difference from base with scopes unused; under auto-scope one design finding, one accounting bug fixed, one oracle-only accounting gap open, no miss) |
| Server GC support, stage 1 (background GC off): oracle fixed for multiple heaps, arena tests and red-team suite under server GC, heap-count changes, repo GC tests, and scopes on server GC against stock server GC on heavy requests | `t3/arena-server-gc-stage1` `52f32a590b7` | Reported: `server-gc-stage1-results.md`; merged into the second integration branch (section 8c) |
| Plan for arm64 and other architectures and operating systems, `docs/arch-support-plan.md` | `t3/arena-arch-plan` `9bcb35d2479` | Reported; five code citations spot-checked. Recommends an escape-check stub in front of the unchanged barrier (an estimated 40–60 lines of assembly per assembler syntax, no per-architecture C++), with eight x64 experiments to run before any port. Raises one open safety question: an interpreted caller's operand stack is not seen by the close check |
| Design study: what server GC and background GC support would take (code reading only), `docs/server-gc-design.md` | `t3/arena-server-gc-study` `bb4016b8a01` | Reported; six of its code citations spot-checked by the integrator. Verdict: no fundamental obstacle; resetting a scope while a background GC is marking is the hardest part. It also found that the oracle scans only threads homed on heap 0, so it would under-report under server GC until fixed |

## 8b. Integration branch `t3/arena-integration` (Reported)

From `44f7417d967`, with `--no-ff` merges of `t3/arena-regex-scope-runner` (`4e3822e76a3`), `t3/arena-repo-suites` (`e0a5feb5369`) and `t3/arena-poison-stress` (`1a03c373b82`), then the three fixes the repo suites pointed out (`repo-suites-results.md` F0, F2, F4) and the clean-up for publishing. A worker's own runs; not yet re-run by the integrator.

**Ids made unique.** Arena counters: 60–63 auto-scope (opened, reset, folded, empty), 64–65 poison (quarantined, released; were 60–61 on their branch), 66 GCs started by the reset budget; `arena_cnt_count` 67. `GetArenaCounter` ids that are not counters: −1 uncharged hinted-block bytes, −2 safe reset in effect, −3 a parked quantum's unused bytes, −4 reuse mode in effect (was −3 on the Regex branch; read by `GC._InArenaScope`). Close flags: 0x1 fold, 0x2 stack hit, 0x4 stack cleared, 0x8 root hit, 0x10 back-off skip, 0x20 site cache hit, 0x40 site cache fill, 0x80 auto scope.

**The exit frame after the Regex branch.** `GC._ExitArenaScope` is now a managed wrapper around the QCall stub `_ExitArenaScopeCore`. `GCArenaCheckLog=4` shows the `InlinedCallFrame` in `_ExitArenaScopeCore` (18 words, no frame register) and, once the wrapper is rejitted with the stub inlined, in `_ExitArenaScope` itself (16 words). Each is a non-dynamic, non-collectible CoreLib method that holds an inlined P/Invoke, so the three shortcuts keep their argument: the scan still starts at that frame's call-site SP (the method saves all callee-saved registers and LSRA keeps no GC reference in one across the call; the wrapper, when not inlined, is an ordinary managed frame above the scan start); the site cache keys on the return address inside whichever method holds the frame, and each code version is its own key; the auto-scope close uses no conservative scan and no cache, only a precise walk from the top Frame, which is the same whatever method holds it.

**F0** (test tree): the seven test programs are repo tests (section 3); `ArenaBench.csproj` is gone (the benchmark is compiled with `csc` as before); the `aspnet/` projects are left out of the GC tree by one line in `src/tests/Common/dirs.proj` and one in `src/tests/GC/GC.csproj`. **F2** (no GC while scopes reset): `GCArenaResetGCBudget`, default 1 GiB. **F4** (`GetTotalAllocatedBytes(precise)` going backwards): a dying thread's context was subtracted twice while its arena state waited for the allocation lock; it is now retired before the wait. Details and numbers: `repo-suites-results.md`.

## 8c. Second integration branch `t3/arena-integration-2` (Reported)

From `t3/arena-integration` `763e0c367a4`, with a `--no-ff` merge of `t3/arena-server-gc-stage1` (`52f32a590b7`; see `server-gc-stage1-results.md`). The features the first integration added after the server GC branch forked were written for one heap; each now works under server GC (background GC off). Workstation GC takes the same code paths as before the merge. A worker's own smoke runs; the full acceptance is the integrator's.

| Feature | Under server GC |
|---|---|
| Reset budget (`GCArenaResetGCBudget`, counter 66) | **Process-wide**, not per heap: a reset charges no heap's budget, every server GC collects every heap, and the count is cleared at the start of every GC, so "bytes reset since the last GC" is one figure as in workstation GC. The closing thread starts the GC with no allocation lock held (the server branch's pacing rule): `arena_trigger_gen0` calls `GarbageCollectGeneration(0)` directly, also from the lock-free reset path. Threads crossing the budget together may start one extra gen0 GC (no lock to re-read the count under) |
| Poison and quarantine (`GCArenaPoisonReset`) | **Active.** One process-wide quarantine ring, changed under a new `arena_quarantine_lock` (taken after the arena heap's allocation lock, or with the EE suspended by the oracle). The lock is a plain spin that never leaves cooperative mode: a GC-aware spin lock lets a waiting thread go preemptive, and a GC then folded the scope in the middle of its reset, after which the reset quarantined regions the GC had freed (Checked: `region_free_list::verify` in `decommit_step`, found by the smoke runs with more than one heap). A region is quarantined by its own heap's close; a region leaving the quarantine moves to the heap that evicts it (whose lock is held) and goes to that heap's free list, with its per-heap committed bytes moved in Debug builds. A heap count change re-homes quarantined regions of retiring heaps with the arena states. Each heap's committed-bytes accounting counts only the quarantined regions it owns. The fault report reads the ring without a lock, as before |
| Auto-scope stress mode (`GCArenaAutoScope`) | **Active.** The EE opens and closes the scope from `Alloc` before the GC allocates, holding no allocation lock, so `arena_enter`'s heap choice and locking apply unchanged. While a scope is open the thread's gen0 slow path goes to the arena's heap without `balance_heaps`, so under this mode a thread's heap is chosen at each enter that has no cached region |
| `GetTotalAllocatedBytes` fixes | The parked quantum's unused bytes (`GC_ARENA_PARKED_UNUSED_BYTES`) now read the state through the tagged `gc_reserved_1` (`arena_of`); before the fix the merge would have read the alloc heap as a state. The dying thread's context is retired before any lock wait, on the heap of its pointer (`fix_allocation_context` with `for_gc_p` false writes only a free object); then the server branch retires the parked quantum under its own heap's lock. The server branch's deferred `alloc_bytes` correction (`pending_alloc_bytes`) affects only the owner's per-thread count, not the totals these fixes correct |
| `GC._InArenaScope`, managed enter and exit wrappers | No change: they read counter 0 of the calling thread's context and id −4 (`arena_reuse_p`), neither of which depends on the GC flavour |
| Oracle | The server branch's per-heap root scan, every-heap contract walk and per-heap suspension are kept; the first integration changed only callers (poison, budget), not the oracle |

**Ids after the merges** (the server branch added only counter 15; the enter back-off branch's counters 60–63 and id −3 collided and were renumbered to 67–70 and −5):

- Counters: 0 open on context, 1 scopes opened, 2 closed, 3–14 routing, accounting and pacing as before, **15 arena states re-homed by a heap count change (server GC)**, 30–36 size hint and reuse, 37–41 oracle violations, 42–59 safe reset, close check and trace, 60–63 auto-scope (opened, reset, folded, empty), 64–65 poison (quarantined, released), 66 GCs started by the reset budget; `arena_cnt_count` 67. Kept by the EE (`vm/comutilnative.cpp`) and read through the same `GetArenaCounter` QCall: 67 enters the back-off made inert, 68 probes, 69 probes that reset, 70 sites currently backed off (per thread, summed).
- `GetArenaCounter` ids that are not counters: −1 uncharged hinted-block bytes, −2 safe reset in effect, −3 a parked quantum's unused bytes, −4 reuse mode in effect, −5 the last scope closed on the context was reset (read by the enter back-off after each exit).
- Close flags: 0x1 fold, 0x2 stack hit, 0x4 stack cleared, 0x8 root hit, 0x10 back-off skip, 0x20 site cache hit, 0x40 site cache fill, 0x80 auto scope.

**Enter back-off merge** (`t3/arena-enter-backoff` `9ea35d6f8de`, after the server GC merge):

- `GC._EnterArenaScopeAt(nuint sizeHint, nint site)` is a managed wrapper like the other enters (QCall `_EnterArenaScopeAtCore`): a true return sets `t_inArenaScope` through `OnArenaScopeEntered`, a false one (back-off, nested, unsupported) leaves it alone, `_ExitArenaScope` clears it. `ArenaBackoff` checks the flag after every enter and exit.
- The back-off only makes an enter return false before the GC is called. A probe passes `force` to the close check, which only stops the check's own per-site skip (a skip always folds); resetting still needs the full check and no recorded escape. Auto scopes open through `EnterArenaScopeAuto` and close through `ExitArenaScopeChecked`, so they never pass a site and are never backed off. An explicit enter the back-off makes inert does not close the thread's auto scope.
- Handing out and clearing the first block after the allocation lock is released is kept on the locked enter path for every mode: the block is in the scope's own committed region (grown under the lock), only the thread's context and atomic counters change, and no GC, oracle suspension or heap count change (which re-homes with the EE suspended) can run before the thread leaves cooperative mode. Server GC: the lock released is the arena heap's. Auto scopes pass no hint and hand out no block. Poison mode: the region is the cached or a new one, never a quarantined one.

**F1, large objects inside hinted scopes (found by the fuzzer, fixed here).** Every allocation fast path (`runtime/<arch>/AllocFast.S` for objects, arrays and strings, and `runtime/portable/AllocFast.cpp`) bump-allocates whatever fits below the context's limit; only the slow path (`vm/gchelpers.cpp`) sends objects of `loh_size_threshold` bytes or more to the large object heap. Gen0 quanta never expose that much, but a hinted scope's first block spanned the whole hint (`arena_hand_out_block`), and `GCArenaQuantum` had no upper bound either, so `new object[12000]` inside a scope with a 1 MB hint was bump-allocated into the scope's region as a small-heap object. Now no arena context spans `loh_size_threshold` or more (`gc_heap::arena_context_cap`: 84,992 bytes of space plus the end padding with the default threshold): the first block and every slow-path quantum are capped, on both enter paths (the lock-free cached-region enter and the locked enter, including its hand-out after the lock is released), under workstation and server GC, with any hint, quantum setting, cached region or auto scope. A hint still commits its whole size at enter; what the first block did not cover (`arena_state::hint_left`) is handed out by the slow path in pieces of up to the cap. Cost: a scope that uses its whole hint takes ceil(hint / cap) - 1 more slow-path allocations, 1 for a 128 KB hint and 12 for a 1 MB hint (none for hints up to about 83 KB). Checked builds assert the cap where a context is widened. Regression test `ArenaReuse --only large-objects`: hints of 86 KB, 128 KB, 1 MB and the cap, each with an `object[12000]`, a 100,000-character string and a `byte[200000]` among small objects; each must report generation 2 right after allocation and be intact after the close and after a GC. Two expectations in `ArenaReuse` changed with the cap: a ~100 KB scope under a 256 KB or 128 KB hint takes at most one slow-path allocation (was none).

**Fuzzer merge** (`t3/arena-fuzz` `e25f91b232f`): `ArenaFuzz.cs` has no project, so the repository test build leaves it out like `ArenaWork`; its scripts find the repository root from their own path and take the lock from `ARENA_LOCK_SCRIPT` as `run-work.sh` does (`fuzz-results.md`).

**Tests.** `ArenaBackoff` is a repo test (`ArenaBackoff.csproj`: W U X S). `ArenaHeapCount` is a repo test (`ArenaHeapCount.csproj`: SV U X S, `--seconds 30`). `ArenaRegex` and `redteam2` no longer treat server GC as inactive (the other programs were changed on the server branch).

## 8a. Ready to open the issue when

The owner asked to be told as soon as these hold. Each needs the integrator's own re-run, not only a worker's report.

- [ ] **Safety:** poison mode proven to detect each escape kind; the fuzzer campaign, the stress matrix, the misuse tests and the repo GC and JIT suites (as they are, and under auto-scope) complete; no open memory-safety failure, or each one understood and written up.
- [ ] **Safety case:** the red team's first pass is in (section 7.1). Still open: the two unsafe-code breaks need a decision (close the class, or state the guarantee as covering safe code only and say what unsafe code must not do); the unproven shortcut must be proven or switched off; the areas it did not attack must be covered.
- [ ] **No unsafe mode in what is proposed:** unsafe reuse stays a measurement baseline in this branch and is not part of any pull request.
- [ ] **Headline number:** the heavy-request matrix complete, with the 256-in-flight cells re-run.
- [ ] **Framework code:** the back-off and Regex results in, so the issue can say what Regex-heavy code gets.
- [x] **Server GC:** stated as unsupported, with the design study to point to.
- [ ] **`await`:** stated as out of scope, with the awaiting heavy-request numbers as the motivation.
- [ ] **Design document** in the shape of `docs/design/features/` (problem, goals, prior art, validation, design, compatibility, future work), including why this must be in the GC and what differs from the earlier proposals that were not accepted: dotnet/runtime #5633, #7175, #57291, #135986 and the in-GC proof of concept dotnet/coreclr#15135.
- [ ] **Cost when off:** allocation fast path, write barrier and pauses unchanged, and binary size. Measured so far: `libcoreclr.so` Release x64 grows from 5,045,416 to 5,101,384 bytes (+55,968, +1.1%) between `6d574553e55` and `80d3d5383c1`.

Source for the last two and for the list below: a survey of 30 merged community pull requests and eight design-level cases, in `artifacts/arena/research/community-contribution-scrutiny.md` (reported by a worker; nine of its facts spot-checked against GitHub and the repo docs).

**Needed before a pull request, not before the issue**

- A 48-hour GC stress run on a debug build: `docs/project/garbage-collector-guidelines.md` requires it for changes to `gc_heap`.
- Direction agreed on the issue by a GC owner (`docs/area-owners.md`: `area-GC-coreclr`).
- The change split into focused pull requests, and the eleven `GCArena*` switches cut down to what a reviewer would accept.
- Feature-off and feature-on runs on the GC benchmarks in dotnet/performance and one realistic app.
- A statement for each of NativeAOT, standalone GC (`clrgc`), 32-bit, diagnostics (DAC/cDAC, SOS, EventPipe): supported, or explicitly not.

## 9. Not tested

- Concurrent (background) GC with scopes active (unsupported). Server GC with background GC off only in the stage-1 runs (`server-gc-stage1-results.md`) and the second integration's smoke runs (section 8c).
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
