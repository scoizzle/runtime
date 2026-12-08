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

## Known bug in this branch

- With a scope size hint above about 85 KB, a large array allocated inside the scope can be placed in the scope's region instead of the large object heap (found by the fuzzer; Checked builds assert in `Object::ValidateInner`). Do not pass a hint above 80 KB until the fix lands. See "A bug the fuzzer found" in the design document.

## Limits of this branch

- Linux x64 and workstation non-concurrent GC only. With server GC or background GC the scope entry points do nothing.
- The scripts accept `ARENA_LOCK_SCRIPT`, a wrapper that serialises timed runs on a shared machine; without it they run directly.

`TESTING.md` uses "integrator" and "worker" for the roles in how this was produced: AI coding agents did the work and one
integrating agent re-ran each result from a clean build before recording it as verified, under human direction.
