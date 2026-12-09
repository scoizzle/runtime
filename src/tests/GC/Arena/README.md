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

- With a scope size hint above about 85 KB, a large array allocated inside the scope can be placed in the scope's region instead of the large object heap (found by the fuzzer; Checked builds assert in `Object::ValidateInner`). Do not pass a hint above 80 KB until the fix lands. See "A bug the fuzzer found" in the design document. **Fixed on `t3/arena-integration-2` (`364d1c21604`), not yet in this branch:** the fix caps what a thread's allocation block may expose below the large-object threshold; the integrator's verification of that branch is in progress.
- **Unsound under `DOTNET_gcConservative=1`.** With conservative stack scanning the stock GC keeps an object alive and in place when only a native stack word, or an unreported register or slot, holds its address. The close check ignores exactly those words, resets the scope, and the holder reads reused memory. Found by the third safety review with native-code attacks (six reproduce it; poison mode catches each, the oracle does not). Do not enable scopes together with `gcConservative`. A fix that makes scopes do nothing wherever stack roots are reported conservatively is in progress (`t3/arena-conservative`).
- **Unsound with the interpreter enabled** (`DOTNET_Interpreter`, seen on a Checked build): a reference held in an interpreted method's local is not on the thread's stack where the close check looks, so the scope is reset while the reference is live. Reported by the same fix work, not yet re-run independently; it is closed by the same change.
- **Explained, not a runtime bug:** `ArenaCloseCheck --only site-threads` sometimes reported a few more resets than clean closes (most often with `DOTNET_GCArenaCheckLog` on). The test did not count one clean scope that each of its 8 threads opens before its loop, so its limit was 8 too low; no keeping close was ever reset (checked close by close, about 148,000 of them). The corrected test (`t3/arena-site-threads` `686b84c315b`) fails the moment any keeping close resets; it is not in this branch yet.

## Limits of this branch

- Linux x64 and workstation non-concurrent GC only. With server GC or background GC the scope entry points do nothing.
- The scripts accept `ARENA_LOCK_SCRIPT`, a wrapper that serialises timed runs on a shared machine; without it they run directly.

`TESTING.md` uses "integrator" and "worker" for the roles in how this was produced: AI coding agents did the work and one
integrating agent re-ran each result from a clean build before recording it as verified, under human direction.
