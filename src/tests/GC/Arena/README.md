# Arena scopes prototype: tests, benchmarks and evidence

This folder belongs to an experimental, off-by-default GC feature. Start with the design document,
`docs/design/features/arena-scopes.md`.

| Path | What it is |
|---|---|
| `ArenaPlumbing`, `ArenaRouting`, `ArenaReuse`, `ArenaEscape`, `ArenaCloseCheck`, `ArenaMisuse`, `ArenaRegex` (`.cs` and `.csproj`) | Functional tests. They are ordinary tests of the `GC` tree (each sets its own `DOTNET_GCArena*` switches) and can also be compiled and run by hand with `corerun`; exit code 100 is a pass |
| `ArenaBench.cs`, `ArenaWork.cs`, `run-bench.sh`, `run-work.sh`, `run-escape-survey.sh` | Benchmarks and their drivers; not part of the test build |
| `aspnet/` | A Kestrel app, a load client and the matrix driver used for the request measurements, with results; not part of the test build |
| `redteam/`, `redteam2/` | Attack programs written to break the safety mechanism; the known breaks in unsafe code are kept as failing cases |
| `docs/TESTING.md` | The record of every test and measurement, with commands and status |
| `docs/safety-case.md`, `docs/safety-case-2.md`, `docs/unsafe-code-audit.md` | The safety argument claim by claim, and the attacks made on it |
| `docs/stress-results.md`, `docs/repo-suites-results.md` | The stress matrix, and the repository's own `GC` and `JIT` trees run against the prototype |
| `docs/server-gc-design.md`, `docs/arch-support-plan.md`, `docs/flow-arena-design.md` | Design studies for server GC, other architectures, and scopes across `await` |

## Known bugs in this branch

- With a scope size hint above about 85 KB, a large array allocated inside the scope can be placed in the scope's region instead of the large object heap (found by the fuzzer; Checked builds assert in `Object::ValidateInner`). Do not pass a hint above 80 KB until the fix lands. See "A bug the fuzzer found" in the design document. **Fixed on the candidate (`e4e9cd2a3a8`), verified there; still present in this branch.** The fix caps what a thread's allocation block may expose below the large-object threshold; a Checked-build assert at exactly the threshold boundary is open (see the candidate's known problems).
- **Unsound under `DOTNET_gcConservative=1`.** With conservative stack scanning the stock GC keeps an object alive and in place when only a native stack word, or an unreported register or slot, holds its address. The close check ignores exactly those words, resets the scope, and the holder reads reused memory. Found by the third safety review with native-code attacks (six reproduce it; poison mode catches each, the oracle does not). Do not enable scopes together with `gcConservative`. **Fixed on the candidate (`e4e9cd2a3a8`), verified there; still present in this branch.** The fix makes scopes do nothing wherever stack roots are reported conservatively.
- **Unsound with the interpreter enabled** (`DOTNET_Interpreter`, seen on a Checked build): a reference held in an interpreted method's local is not on the thread's stack where the close check looks, so the scope is reset while the reference is live. **Fixed on the candidate (`e4e9cd2a3a8`), verified there; still present in this branch.** The fix folds when an interpreter frame is on the closing thread's stack. A follow-up check found that stores made by interpreted code that has already returned do record the escape (reported: seven kinds of store, handles, sync blocks and thread statics, each folds with correct contents).
- **Explained, not a runtime bug:** `ArenaCloseCheck --only site-threads` sometimes reported a few more resets than clean closes (most often with `DOTNET_GCArenaCheckLog` on). The test did not count one clean scope that each of its 8 threads opens before its loop, so its limit was 8 too low; no keeping close was ever reset (checked close by close, about 148,000 of them). The corrected test (`t3/arena-site-threads` `686b84c315b`) fails the moment any keeping close resets; it is not in this branch yet.

## Known problems of the candidate (not in this branch)

These are problems of the candidate (`e4e9cd2a3a8`, branch `t3/arena-integration-3`), found by the server GC review and by the integrator's run. The first needs the oracle diagnostic to be on to make a correct program fail; none has produced wrong contents. The checked record of the integrator's verification is `docs/int3-verification.md`.

- **With the oracle on, under server GC with a heap hard limit, a large-object allocation can fail with `OutOfMemoryException`.** The cause is reported by the fix in progress (`t3/arena-fold-pacing`, from a diagnostic build): under server GC with a heap hard limit, the stock allocator gives up on a large-object allocation after two 'retry' results and returns null (`allocate_more_space`, large-object branch, `UOH_ALLOCATION_RETRY_MAX_COUNT` = 2), which surfaces as `OutOfMemoryException`. 'Retry' is returned whenever a GC is marked as started. The oracle (`GCArenaVerifyClose`) suspends the runtime at every scope close and marks itself as a GC while it does (about 100 times a second with 24 threads), so a large allocation that meets three of those in a row fails with almost nothing allocated (at the failure: 40 MB committed, 261 regions in use of a 74,764 MB reserved range, no commit failure). Neither the large-size-hint fix nor fold charging is involved.

  Independent re-run on the unmodified candidate build (`e4e9cd2a3a8`, Release, server GC, 12 heaps, the review's `loh-hints` case, 10 runs of about 4 s each per configuration), verified:

  | Configuration | Runs failing with `OutOfMemoryException` |
  |---|---|
  | Memory-limited control group (heap hard limit set by the runtime), oracle on | 2 of 10 |
  | Memory-limited control group, oracle off | 0 of 10 |
  | No memory limit, oracle on | 0 of 10 |
  | No memory limit from the system, `DOTNET_GCHeapHardLimit=0x3a68e5800` set explicitly, oracle on | 2 of 10 |

  Reported by the fix in progress, not re-run: 8 of 18 failing with the oracle and the limit on its diagnostic build; 0 of 40 without the oracle; 0 of 10 with the oracle and no limit. The server GC review's single failure in 4 runs without the oracle has not been reproduced in 50 runs (40 reported, 10 verified); it stays recorded as unconfirmed, not as disproved.

  So the failure needs two things together: the oracle diagnostic and a heap hard limit (which the runtime sets by itself in a memory-limited container or control group). Until the fix lands, do not run the oracle (`GCArenaVerifyClose`) under server GC with a heap hard limit in a program that allocates large objects; without the oracle the failure has not been reproduced. The fix is in progress on `t3/arena-fold-pacing`.
- **Folds are not charged to the GC's budget.** A fold puts a whole 4 MB region on gen0's list but charges the GC's budget only for the bytes used, so folds do not start the collection that would free those regions. The review measured 18,463 folds with 12 heaps (no collection in that time), 55,959 with 2 heaps and 93,360 under workstation GC before scopes stopped getting regions; after that every scope runs as ordinary gen0 allocation until a collection happens. No failure of a program has been tied to this. Scopes under server GC should not be used where scopes fold often until the fix in progress (`t3/arena-fold-pacing`) lands.
- **A slow warm-up makes a call site fold.** While the method that opens a scope still runs unoptimised (tier 0) code, its locals are reported live for the whole method, so every close folds (correctly), and after three folds in a row the close check backs that site off. The site recovers within about half a second of the optimised code arriving. A method called fewer than 30 times is never optimised, so its scopes never reset. A load-free reproduction exists (delaying tier-up); the proposed change is not to count folds from unoptimised code towards the back-off. Not started.
- **A Checked-build assert at the large-object threshold boundary.** In Checked builds the assert the large-size-hint fix added, `(limit - pad) < loh_size_threshold` (`gc/allocation.cpp`, in `arena_try_allocate`), fires when an object of 84,993 to 84,999 bytes (aligned size exactly 85,000) is allocated inside a scope, in safe code, under both GC modes (reported by the server GC review: all 16 of its Checked runs of the two cases that allocate at that boundary). In Release builds no large object was placed in a scope region over 1,600 such boundary scopes, so it is either the assert that is one alignment unit too strict or an off-by-one in the cap; being settled on `t3/arena-fold-pacing`.

## Checked and found sound: collectible types

Question: does an object of a collectible type (from an unloadable assembly) in an open scope keep its type's loader alive across a GC, as on the stock runtime? Answer: yes. Test `ArenaCollectible` (commit `8074d8c7ed9` on branch `t3/arena-collectible`, on top of the candidate; not in this branch): six cases (instance, array, generic list, boxed struct, delegate, 2,000 instances); in each the type stays alive through three rounds of gen0 and gen1 collections with the scope open, the object works, and the type is unloaded at the end once nothing refers to it. Verified by an independent re-run from a clean checkout: 8 runs, all exit 100: a scopes-off control, then scopes on under workstation GC Release and Checked, server GC Release and Checked, with the oracle, with heap verification (Checked), and with tiered compilation off. The reason, from the code: the walk of open scopes reports the loader of each object of a collectible type before the object's fields (`gc/allocation.cpp`, `arena_walk_objects`, the `COLLECTIBLE_CLASS` block), as the normal mark code does.

## Limits of this branch

- Linux x64 and workstation non-concurrent GC only. With server GC or background GC the scope entry points do nothing.
- The scripts accept `ARENA_LOCK_SCRIPT`, a wrapper that serialises timed runs on a shared machine; without it they run directly.

`TESTING.md` uses "integrator" and "worker" for the roles in how this was produced: AI coding agents did the work and one
integrating agent re-ran each result from a clean build before recording it as verified, under human direction.
