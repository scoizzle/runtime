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

- With a scope size hint above about 85 KB, a large array allocated inside the scope can be placed in the scope's region instead of the large object heap (found by the fuzzer; Checked builds assert in `Object::ValidateInner`). Do not pass a hint above 80 KB until the fix lands. See "A bug the fuzzer found" in the design document. **Fixed on the candidate (`e4e9cd2a3a8`), verified there; still present in this branch.** The fix caps what a thread's allocation block may expose below the large-object threshold.
- **Unsound under `DOTNET_gcConservative=1`.** With conservative stack scanning the stock GC keeps an object alive and in place when only a native stack word, or an unreported register or slot, holds its address. The close check ignores exactly those words, resets the scope, and the holder reads reused memory. Found by the third safety review with native-code attacks (six reproduce it; poison mode catches each, the oracle does not). Do not enable scopes together with `gcConservative`. **Fixed on the candidate (`e4e9cd2a3a8`), verified there; still present in this branch.** The fix makes scopes do nothing wherever stack roots are reported conservatively.
- **Unsound with the interpreter enabled** (`DOTNET_Interpreter`, seen on a Checked build): a reference held in an interpreted method's local is not on the thread's stack where the close check looks, so the scope is reset while the reference is live. **Fixed on the candidate (`e4e9cd2a3a8`), verified there; still present in this branch.** The fix folds when an interpreter frame is on the closing thread's stack. A follow-up check found that stores made by interpreted code that has already returned do record the escape (reported: seven kinds of store, handles, sync blocks and thread statics, each folds with correct contents).
- **Explained, not a runtime bug:** `ArenaCloseCheck --only site-threads` sometimes reported a few more resets than clean closes (most often with `DOTNET_GCArenaCheckLog` on). The test did not count one clean scope that each of its 8 threads opens before its loop, so its limit was 8 too low; no keeping close was ever reset (checked close by close, about 148,000 of them). The corrected test (`t3/arena-site-threads` `686b84c315b`) fails the moment any keeping close resets; it is not in this branch yet.

## Known problems of the candidate (not in this branch)

These are problems of the candidate (`e4e9cd2a3a8`, branch `t3/arena-integration-3`) under server GC, found by the server GC review and by the integrator's run. Neither has produced wrong contents; the first can make a correct program fail. The checked record of the integrator's verification is `docs/int3-verification.md`.

- **Folds can exhaust memory.** A fold puts a whole 4 MB region on gen0's list but charges the GC's budget only for the bytes used, so folds do not start the collection that would free those regions. The review measured 18,463 folds with 12 heaps (no collection in that time), 55,959 with 2 heaps and 93,360 under workstation GC before scopes stopped getting regions; after that every scope runs as ordinary gen0 allocation until a collection happens. In the integrator's run this, or something close to it (the cause is being established), ended in `OutOfMemoryException`. A fix is in progress (`t3/arena-fold-pacing`). Scopes under server GC should not be used where scopes fold often until it lands.
- **A slow warm-up makes a call site fold.** While the method that opens a scope still runs unoptimised (tier 0) code, its locals are reported live for the whole method, so every close folds (correctly), and after three folds in a row the close check backs that site off. The site recovers within about half a second of the optimised code arriving. A method called fewer than 30 times is never optimised, so its scopes never reset. A load-free reproduction exists (delaying tier-up); the proposed change is not to count folds from unoptimised code towards the back-off. Not started.

## Limits of this branch

- Linux x64 and workstation non-concurrent GC only. With server GC or background GC the scope entry points do nothing.
- The scripts accept `ARENA_LOCK_SCRIPT`, a wrapper that serialises timed runs on a shared machine; without it they run directly.

`TESTING.md` uses "integrator" and "worker" for the roles in how this was produced: AI coding agents did the work and one
integrating agent re-ran each result from a clean build before recording it as verified, under human direction.
