# Issue draft (not posted): arena scopes

*Not to be posted as it stands. Numbers are from [`arena-scopes.md`](arena-scopes.md).*

---

**Title:** [Proposal] Arena scopes: a scope whose allocations the GC can reset without a collection

## Problem

Much server allocation is dead by the end of a stretch of synchronous code, such as building a
response. The GC finds that out one gen0 collection at a time. In our allocation-heavy test, stock
server GC is paused 21 % of the time and workstation GC 48 %. A larger gen0 budget trades the pause
for memory.

## Proposal

Let code mark such a stretch. While the scope is open, the thread's small allocations come from GC
regions of its own. At close the runtime either

- **resets** it: if nothing outside refers into the scope, its regions are emptied and reused, with no
  collection and no charge to the gen0 budget; or
- **folds** it: the regions become ordinary gen0 regions, as if there had been no scope.

It is a hint, not a manual lifetime: a reachable object is never freed.

## API shape

```csharp
public readonly struct ArenaScope : IDisposable   // System.Runtime
{
    public static ArenaScope Open();   // inactive if no scope can open
    public bool IsActive { get; }
    public void Dispose();
}

using (ArenaScope.Open()) { /* ordinary allocations */ }
```

In the prototype the type is internal, behind `DOTNET_GCArenaScopes=1` (off by default).

## Safety model

- **Two independent checks before a reset.** A write-barrier flavour records any store of a scope
  object outside its region, as do handle and sync block creation. At close, a check of the closing
  thread's roots (a conservative stack scan, then the GC's precise walk on any hit) must find
  nothing. Otherwise the scope folds.
- **The collector never sees an arena object.** Every collection folds every open scope before it
  marks, and no scope is open during a background GC.
- **Fatal checks in every build** protect these invariants.
- **Wrong hints are bounded.** A thread whose scopes keep escaping stops opening them for its next
  1,024 attempts.
- **`await`.** `Dispose` closes only its own scope; a scope spills into gen0 where its code really
  suspends. A scope around an `await` is safe and gains nothing.
- **Outside the contract**, as for the GC today: references moved by raw memory writes.

## Measurements

Ryzen 5 2600X (6 cores, 12 threads), WSL2, Release, background GC on, medians of 3. Each comparison
is with stock in the same GC mode, its gen0 budget chosen to match the scoped run's peak memory.
An ASP.NET Core endpoint allocates about 172 KB per request inside one scope. Requests per second:

| | stock, matched | scopes |
|---|--:|--:|
| Server GC, 256 in flight | 27,131 | 38,194 (+41 %) |
| Workstation GC, 256 in flight | 17,325 | 38,144 (2.2 times) |
| Workstation GC, `await` before the scope | 12,255 | 30,823 (2.5 times) |
| Server GC, `await` before the scope, 256 in flight | 23,726 | 31,070 (+31 %) |
| the same, 64 in flight | 13,935 | 15,839 (+14 %) |

First row: paused 0.9 % against 14.7 %, p99 14.0 against 20.3 ms, peak resident memory
236 against 230 MB.

Unused means free, as far as measured: with the switch off, or on with no scope opened,
requests per second are within stock's run-to-run range. With it on, instructions per request are 3
to 4 % higher.

## Costs

- **A fixed cost per scope,** about 0.3 microseconds on one thread. A 1 KB microbenchmark shows
  it: 626 against 311 ns per iteration (workstation GC), 629 against 362 ns (server GC). Scopes are
  for request-sized work: a loop of 100 KB scopes takes 1.5 to 13 times less time than matched
  stock.
- **Scopes that outlive a collection** fold and are not counted as wrong hints: 6 to 9 % on a loop
  built for it.
- 100 KB scopes that always escape: no measurable cost.
- More microbenchmark notes are in the design document, including a 12-thread always-escaping 1 KB
  loop, 2 times slower under workstation GC.

## Status

- Prototype, Linux x64.
- 40 test projects. The acceptance campaign is green after two test corrections, with 12 rows not
  applicable for a stock limitation and no test-tree regression.
- Measured on one machine, load generator included.
- A Checked plan-phase assert (`size(xl) > 0`) seen in a server-GC heap-count stress test is a
  stock defect: the same one-bit header corruption reproduced on upstream `6d574553e55`; it is being
  reported separately.

## Links

- Code: https://github.com/scoizzle/runtime/tree/arena-scopes-min (on upstream `6d574553e55`)
- Design: `docs/design/features/arena-scopes.md`; findings: `src/tests/GC/Arena/STRIP-NOTES.md`

## Questions for the runtime team

1. Would the GC take a reset-or-fold hint in principle?
2. Is folding every open scope at every collection acceptable as the permanent rule?
3. With the switch on, code that opens no scope still pays the escape test in the write barrier.
   Must the flavour be armed on demand?
4. The close check walks the closing thread's stack with the GC's callback outside a collection. Can
   the VM keep that contract?
5. Across `await` the prototype folds. Is carrying a scope across a suspension wanted?
6. API: name, namespace, a size hint?
7. Scopes stand aside during a background GC. Keeping them working would change BGC marking (a
   combined barrier; the concurrent mark skips scope regions). Acceptable?
