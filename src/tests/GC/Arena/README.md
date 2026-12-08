# Arena scopes prototype: tests, benchmarks and evidence

This folder belongs to an experimental, off-by-default GC feature. Start with the design document,
`docs/design/features/arena-scopes.md`.

| Path | What it is |
|---|---|
| `ArenaPlumbing.cs`, `ArenaRouting.cs`, `ArenaReuse.cs`, `ArenaEscape.cs`, `ArenaCloseCheck.cs` | Functional tests. Run with `corerun`; exit code 100 is a pass |
| `ArenaBench.cs`, `ArenaWork.cs`, `run-bench.sh`, `run-work.sh`, `run-escape-survey.sh` | Benchmarks and their drivers |
| `aspnet/` | A Kestrel app, a load client and the matrix driver used for the request measurements, with results |
| `redteam/`, `redteam2/` | Attack programs written to break the safety mechanism; two known breaks in unsafe code are kept as failing cases |
| `docs/TESTING.md` | The record of every test and measurement, with commands and status |
| `docs/safety-case.md`, `docs/safety-case-2.md`, `docs/unsafe-code-audit.md` | The safety argument claim by claim, and the attacks made on it |
| `docs/server-gc-design.md`, `docs/arch-support-plan.md`, `docs/flow-arena-design.md` | Design studies for server GC, other architectures, and scopes across `await` |

## Known problems in this snapshot

- With this folder present, `src/tests/build.sh -tree:GC` fails: several programs here have their own `Main` inside a merged
  test group, and the `aspnet/` projects need a package restore. The programs are built and run by hand as `TESTING.md`
  describes. A fix is in progress.
- Linux x64 and workstation non-concurrent GC only. With server GC or background GC the scope entry points do nothing.
- The scripts take `ARENA_LOCK_SCRIPT` (a wrapper that serialises timed runs on a shared machine); by default they run directly.

`TESTING.md` uses "integrator" and "worker" for the roles in how this was produced: AI coding agents did the work and one
integrating agent re-ran each result from a clean build before recording it as verified, under human direction.
