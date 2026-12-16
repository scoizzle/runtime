# Arena scopes on arm64: the merged branch

A micro-benchmark, not the ASP.NET matrix. The ASP.NET results for the same branch on x64 are in
[`bench3-merged.md`](bench3-merged.md).

## Method

- **Machine:** Apple M-series Mac mini, macOS, `osx-arm64`.
- **Builds:** stock is upstream `6d574553e55`. Scopes is the merged branch `arena-scopes-merged`
  (x64 and arm64 ports merged), built clean, with `DOTNET_GCArenaScopes=1`.
- **Tests:** 42 of the 43 Arena tests pass. The 43rd, `ArenaSiteBackoff`, is unsupported off x64
  Linux (the per-site back-off is built only there).
- **Benchmark:** `ArenaBench`, three shapes: S1 on 1 thread, S2 on 12 threads, S3 on 256 threads.
  Figure: iterations per second, median of 5 runs. Every run exited 100, checksums matched, and no
  close violated the escape rule (0 violating closes).

## Results

| Shape | Stock wks | Stock server | Scopes wks (vs stock wks) | Scopes server (vs stock server) |
|---|--:|--:|--:|--:|
| S1 | 183,877 | 120,044 | 222,154 (+20.8 %) | 224,442 (+87.0 %) |
| S2 | 125,214 | 251,460 | 771,097 (+515.8 %) | 657,380 (+161.4 %), bimodal, see below |
| S3 | 17,797 | 3,354 | 19,965 (+12.2 %) | 20,414 (+508.7 %) |

- **S2 re-run** (independent, 5 repetitions each): stock wks 125,183; scopes wks 768,538; stock server
  249,367; scopes server runs 903,607 / 657,833 / 665,496 / 859,080 / 913,252 (median 859,080).
  Scopes under server GC on S2 is bimodal, about 660 k or about 860 to 913 k iter/s: about 2.6 to 3.6
  times stock server, not one percentage.
- **Stock server GC is slower than stock workstation GC** on S1 and S3 (S3: 507 gen2 GCs and a p99
  pause of about 500 ms in the earlier run). S3's +508.7 % under server GC is mostly stock server
  GC's collapse; against stock workstation, scopes under server GC on S3 is +14.7 %.
- **Switch off** (port built in, `DOTNET_GCArenaScopes` unset) against stock workstation: S1 −1.8 %,
  S2 −0.4 %, S3 +0.9 %.
- **Background GC on**, S3: stock workstation 4,705 (very noisy; earlier repetitions 3,791 to 6,074)
  against scopes 19,980.

## Not tested

Linux arm64 is built by the same code paths (the gate is `TARGET_ARM64 && TARGET_UNIX`) but has not
been tested. Windows is not implemented: scopes never open there.
