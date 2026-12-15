# bench3 on the merged build

- **Builds:** stock is upstream `6d574553e55`, out of the box (defaults; server GC has DATAS on). Scopes
  is the merged branch `arena-scopes-merged` at `3d91900425e` (x64 and arm64 ports merged) with
  `DOTNET_GCArenaScopes=1`. Release, Linux x64.
- **When:** one campaign, 15 December 2026, 11:05 to 15:20 (closed loop from 11:06, fixed load from
  12:43, heap hard limit from 14:00, fourth repetitions from 15:17). The stock rows are fresh runs in
  that campaign; no stock record of the earlier bench3 (`bench3.md`) is reused.
- **Method:** the bench3 harness, machine, CPU pinning, `rates.json` and `limits.json`, unchanged
  (see `bench3.md` and the Measurements section of `docs/design/features/arena-scopes.md`). Script
  `artifacts/arena/bench3/campaign-merged.sh`; per-run records under `artifacts/arena/bench3-merged/runs/`,
  exported to `artifacts/arena/bench3/bench3-merged-runs.json` (measurement checkout, not committed).
  3 repetitions per row, a fourth for closed-loop rows where scopes and stock were within 2 %.
- **The two scoped configurations are one configuration.** "scopes, `3d91900425e`" (default) and
  "scopes, `3d91900425e`, back-off off" (`DOTNET_GCArenaSiteBackoffBytes=0`) run the same code: the
  per-call-site back-off is opt-in and off by default, and every one of the 292 scoped records has
  every site counter at 0. Read them as two independent repetition sets of one configuration; where
  they disagree, that is run-to-run spread. Fixed-load p99 in particular is noisy: for example
  workstation ingest at 50 % has p99 25.6 ms in one set and 5.19 ms in the other, server JSON API at
  75 % 294 ms and 9.10 ms, and stock server ingest at 75 % ranges from 115 to 778 ms over its three
  runs.
- **Resets and folds, from the scoped records' runtime counters** (all 292 scoped records, summed per GC
  mode and shape; about 208 million scopes). Every row resets 99.80 % to 99.94 % of its scopes:
  workstation heavy 99.86 %, JSON API 99.80 %, ingest 99.87 %, fortunes 99.94 %; server heavy 99.89 %,
  JSON API 99.82 %, ingest 99.87 %, fortunes 99.84 %. The folds are almost all scopes open when a
  collection started (counter 8); 12 were escapes found at close (counter 42, workstation heavy). The
  close check folded none (counter 47 is 0 everywhere): every stack hit of its conservative scan
  (counter 48) was cleared by the precise walk (counter 49, equal to 48 in every row). So on these
  shapes neither framework code nor the close check makes scopes fold.
- **Not run:** the hand-tuned gen0 side comparison. The table generator still printed its section
  with the stock rows only; that section is dropped here.


## Headline: scopes against stock's defaults

## workstation GC

### Closed loop, workstation GC: throughput

| shape, in flight | configuration | req/s, median (min-max), n | req/s vs out of the box |
|---|---|--:|--:|
| heavy, 64 | out of the box | 13,357 req/s (12,700-13,373), n=3 | - |
| heavy, 64 | scopes, `3d91900425e` | 32,914 req/s (32,400-33,053), n=3 | +146.4 % |
| heavy, 64 | scopes, `3d91900425e`, back-off off | 33,247 req/s (32,686-33,594), n=3 | +148.9 % |
| heavy, 256 | out of the box | 13,716 req/s (13,445-14,059), n=3 | - |
| heavy, 256 | scopes, `3d91900425e` | 36,068 req/s (35,517-36,315), n=3 | +163.0 % |
| heavy, 256 | scopes, `3d91900425e`, back-off off | 36,153 req/s (36,056-36,693), n=3 | +163.6 % |
| api, 64 | out of the box | 13,264 req/s (13,174-13,450), n=3 | - |
| api, 64 | scopes, `3d91900425e` | 16,881 req/s (16,869-17,032), n=3 | +27.3 % |
| api, 64 | scopes, `3d91900425e`, back-off off | 16,768 req/s (16,045-16,933), n=3 | +26.4 % |
| api, 256 | out of the box | 12,778 req/s (12,778-13,130), n=3 | - |
| api, 256 | scopes, `3d91900425e` | 17,207 req/s (17,061-17,393), n=3 | +34.7 % |
| api, 256 | scopes, `3d91900425e`, back-off off | 17,128 req/s (16,942-17,759), n=3 | +34.0 % |
| ingest, 64 | out of the box | 27,927 req/s (27,610-28,375), n=3 | - |
| ingest, 64 | scopes, `3d91900425e` | 32,049 req/s (30,371-32,450), n=3 | +14.8 % |
| ingest, 64 | scopes, `3d91900425e`, back-off off | 32,268 req/s (32,043-32,663), n=3 | +15.5 % |
| ingest, 256 | out of the box | 28,936 req/s (28,857-29,662), n=3 | - |
| ingest, 256 | scopes, `3d91900425e` | 36,551 req/s (36,056-37,190), n=3 | +26.3 % |
| ingest, 256 | scopes, `3d91900425e`, back-off off | 36,701 req/s (35,882-36,804), n=3 | +26.8 % |
| fortunes, 64 | out of the box | 69,076 req/s (67,018-69,152), n=3 | - |
| fortunes, 64 | scopes, `3d91900425e` | 77,498 req/s (76,893-78,451), n=3 | +12.2 % |
| fortunes, 64 | scopes, `3d91900425e`, back-off off | 77,921 req/s (74,958-78,965), n=3 | +12.8 % |
| fortunes, 256 | out of the box | 78,025 req/s (77,890-78,224), n=3 | - |
| fortunes, 256 | scopes, `3d91900425e` | 85,335 req/s (84,092-85,703), n=3 | +9.4 % |
| fortunes, 256 | scopes, `3d91900425e`, back-off off | 86,930 req/s (85,139-87,295), n=3 | +11.4 % |

### Closed loop, workstation GC: pauses and memory

| shape, in flight | configuration | pause share of wall time; p99 latency | peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 64 | out of the box | 45.9 %; 14.7 ms | 176 MB / 167 MB |
| heavy, 64 | scopes, `3d91900425e` | 1.64 %; 5.71 ms | 175 MB / 164 MB |
| heavy, 64 | scopes, `3d91900425e`, back-off off | 1.67 %; 5.69 ms | 176 MB / 162 MB |
| heavy, 256 | out of the box | 47.4 %; 44.5 ms | 181 MB / 175 MB |
| heavy, 256 | scopes, `3d91900425e` | 2.40 %; 15.7 ms | 177 MB / 165 MB |
| heavy, 256 | scopes, `3d91900425e`, back-off off | 2.41 %; 15.0 ms | 177 MB / 165 MB |
| api, 64 | out of the box | 22.0 %; 11.7 ms | 177 MB / 177 MB |
| api, 64 | scopes, `3d91900425e` | 1.59 %; 9.65 ms | 184 MB / 173 MB |
| api, 64 | scopes, `3d91900425e`, back-off off | 1.57 %; 9.81 ms | 181 MB / 173 MB |
| api, 256 | out of the box | 27.0 %; 41.7 ms | 195 MB / 202 MB |
| api, 256 | scopes, `3d91900425e` | 2.16 %; 32.2 ms | 198 MB / 199 MB |
| api, 256 | scopes, `3d91900425e`, back-off off | 2.18 %; 32.0 ms | 197 MB / 199 MB |
| ingest, 64 | out of the box | 16.5 %; 6.27 ms | 166 MB / 156 MB |
| ingest, 64 | scopes, `3d91900425e` | 1.76 %; 5.14 ms | 195 MB / 174 MB |
| ingest, 64 | scopes, `3d91900425e`, back-off off | 1.88 %; 5.19 ms | 198 MB / 178 MB |
| ingest, 256 | out of the box | 27.1 %; 18.1 ms | 174 MB / 164 MB |
| ingest, 256 | scopes, `3d91900425e` | 3.49 %; 14.8 ms | 202 MB / 180 MB |
| ingest, 256 | scopes, `3d91900425e`, back-off off | 3.09 %; 15.0 ms | 198 MB / 178 MB |
| fortunes, 64 | out of the box | 17.1 %; 2.52 ms | 160 MB / 155 MB |
| fortunes, 64 | scopes, `3d91900425e` | 2.61 %; 2.46 ms | 202 MB / 176 MB |
| fortunes, 64 | scopes, `3d91900425e`, back-off off | 2.69 %; 2.49 ms | 205 MB / 177 MB |
| fortunes, 256 | out of the box | 35.5 %; 6.81 ms | 166 MB / 160 MB |
| fortunes, 256 | scopes, `3d91900425e` | 4.94 %; 6.68 ms | 208 MB / 181 MB |
| fortunes, 256 | scopes, `3d91900425e`, back-off off | 5.15 %; 6.49 ms | 207 MB / 182 MB |

### Fixed load at 50 % and 75 % of out-of-the-box stock's largest req/s, workstation GC: latency from the scheduled send time

| shape, request rate | configuration | latency p50 / p99 median (min-max) / p99.9 / max | pause share; peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 6,990 req/s | out of the box | 0.66 / 2.25 (2.16-2.46) / 3.63 / 9.09 ms | 16.7 %; 180 MB / 167 MB |
| heavy, 6,990 req/s | scopes, `3d91900425e` | 0.57 / 1.80 (1.57-2.09) / 2.84 / 7.06 ms | 0.28 %; 182 MB / 162 MB |
| heavy, 6,990 req/s | scopes, `3d91900425e`, back-off off | 0.57 / 1.67 (1.58-1.76) / 3.75 / 8.57 ms | 0.24 %; 186 MB / 164 MB |
| heavy, 10,485 req/s | out of the box | 1.17 / 19.7 (8.14-45.3) / 41.3 / 74.3 ms | 30.2 %; 181 MB / 171 MB |
| heavy, 10,485 req/s | scopes, `3d91900425e` | 0.57 / 2.31 (2.24-3.18) / 5.41 / 11.9 ms | 0.51 %; 178 MB / 161 MB |
| heavy, 10,485 req/s | scopes, `3d91900425e`, back-off off | 0.56 / 2.37 (2.11-4.00) / 4.66 / 10.8 ms | 0.51 %; 181 MB / 162 MB |
| api, 6,863 req/s | out of the box | 0.85 / 13.9 (2.76-63.1) / 53.5 / 112 ms | 9.52 %; 194 MB / 200 MB |
| api, 6,863 req/s | scopes, `3d91900425e` | 0.81 / 2.84 (2.66-2.84) / 5.93 / 11.2 ms | 0.54 %; 198 MB / 201 MB |
| api, 6,863 req/s | scopes, `3d91900425e`, back-off off | 0.80 / 2.31 (2.27-3.64) / 3.91 / 10.9 ms | 0.54 %; 207 MB / 202 MB |
| api, 10,294 req/s | out of the box | 1.75 / 320 (71.1-733) / 360 / 379 ms | 17.6 %; 197 MB / 203 MB |
| api, 10,294 req/s | scopes, `3d91900425e` | 0.99 / 4.47 (4.23-4.79) / 8.08 / 16.4 ms | 0.91 %; 201 MB / 200 MB |
| api, 10,294 req/s | scopes, `3d91900425e`, back-off off | 0.96 / 5.20 (4.65-65.0) / 12.1 / 22.6 ms | 0.92 %; 197 MB / 201 MB |
| ingest, 15,001 req/s | out of the box | 0.76 / 8.97 (4.19-26.9) / 43.6 / 79.9 ms | 10.3 %; 175 MB / 166 MB |
| ingest, 15,001 req/s | scopes, `3d91900425e` | 0.66 / 25.6 (3.55-26.8) / 59.1 / 78.1 ms | 0.86 %; 195 MB / 169 MB |
| ingest, 15,001 req/s | scopes, `3d91900425e`, back-off off | 0.66 / 5.19 (3.46-8.26) / 29.0 / 60.6 ms | 0.95 %; 197 MB / 167 MB |
| ingest, 22,502 req/s | out of the box | 1.81 / 537 (463-663) / 574 / 584 ms | 18.9 %; 174 MB / 165 MB |
| ingest, 22,502 req/s | scopes, `3d91900425e` | 1.03 / 368 (6.83-555) / 436 / 453 ms | 1.46 %; 199 MB / 170 MB |
| ingest, 22,502 req/s | scopes, `3d91900425e`, back-off off | 1.03 / 438 (8.86-444) / 500 / 513 ms | 1.37 %; 196 MB / 170 MB |
| fortunes, 38,740 req/s | out of the box | 0.92 / 5.74 (5.27-31.9) / 10.0 / 16.2 ms | 13.6 %; 164 MB / 157 MB |
| fortunes, 38,740 req/s | scopes, `3d91900425e` | 0.66 / 5.28 (5.20-10.2) / 8.65 / 28.9 ms | 1.84 %; 199 MB / 176 MB |
| fortunes, 38,740 req/s | scopes, `3d91900425e`, back-off off | 0.67 / 5.66 (5.33-6.05) / 9.17 / 19.6 ms | 1.88 %; 203 MB / 180 MB |
| fortunes, 58,110 req/s | out of the box | 3.02 / 684 (260-736) / 719 / 725 ms | 24.9 %; 163 MB / 157 MB |
| fortunes, 58,110 req/s | scopes, `3d91900425e` | 3.37 / 1,414 (1,194-1,447) / 1,461 / 1,468 ms | 3.85 %; 202 MB / 178 MB |
| fortunes, 58,110 req/s | scopes, `3d91900425e`, back-off off | 2.79 / 1,016 (928-1,285) / 1,062 / 1,071 ms | 3.78 %; 203 MB / 178 MB |

### Heap hard limit = out-of-the-box stock's peak committed under the final harness, rounded up to 16 MB, workstation GC: closed loop

| shape, in flight, limit | configuration | req/s (vs out of the box under the limit); p99 latency | pause share; peak RSS; out of memory |
|---|---|--:|--:|
| heavy, 64, 32.0 MB | out of the box | 13,207 req/s; 14.6 ms | 46.9 %; 103 MB; none |
| heavy, 64, 32.0 MB | scopes, `3d91900425e` | 32,798 req/s (+148.3 %); 5.89 ms | 1.67 %; 99.7 MB; none |
| heavy, 64, 32.0 MB | scopes, `3d91900425e`, back-off off | 33,557 req/s (+154.1 %); 5.64 ms | 1.91 %; 98.9 MB; none |
| heavy, 256, 48.0 MB | out of the box | 13,825 req/s; 45.4 ms | 47.5 %; 110 MB; none |
| heavy, 256, 48.0 MB | scopes, `3d91900425e` | 36,473 req/s (+163.8 %); 15.0 ms | 2.43 %; 106 MB; none |
| heavy, 256, 48.0 MB | scopes, `3d91900425e`, back-off off | 36,248 req/s (+162.2 %); 15.4 ms | 2.44 %; 105 MB; none |
| api, 64, 48.0 MB | out of the box | 13,288 req/s; 11.5 ms | 22.4 %; 106 MB; none |
| api, 64, 48.0 MB | scopes, `3d91900425e` | 16,933 req/s (+27.4 %); 9.65 ms | 1.64 %; 111 MB; none |
| api, 64, 48.0 MB | scopes, `3d91900425e`, back-off off | 16,897 req/s (+27.2 %); 9.57 ms | 1.70 %; 109 MB; none |
| api, 256, 80.0 MB | out of the box | 12,981 req/s; 40.2 ms | 27.4 %; 124 MB; none |
| api, 256, 80.0 MB | scopes, `3d91900425e` | 17,121 req/s (+31.9 %); 33.8 ms | 2.19 %; 126 MB; none |
| api, 256, 80.0 MB | scopes, `3d91900425e`, back-off off | 16,888 req/s (+30.1 %); 33.3 ms | 2.25 %; 127 MB; none |
| ingest, 64, 32.0 MB | out of the box | 25,680 req/s; 6.89 ms | 24.5 %; 93.2 MB; none |
| ingest, 64, 32.0 MB | scopes, `3d91900425e` | 31,727 req/s (+23.5 %); 5.33 ms | 2.65 %; 107 MB; none |
| ingest, 64, 32.0 MB | scopes, `3d91900425e`, back-off off | 31,763 req/s (+23.7 %); 5.35 ms | 2.72 %; 107 MB; none |
| ingest, 256, 32.0 MB | out of the box | 25,894 req/s; 21.1 ms | 34.6 %; 99.3 MB; none |
| ingest, 256, 32.0 MB | scopes, `3d91900425e` | 35,930 req/s (+38.8 %); 14.9 ms | 3.96 %; 106 MB; none |
| ingest, 256, 32.0 MB | scopes, `3d91900425e`, back-off off | 36,003 req/s (+39.0 %); 14.9 ms | 4.01 %; 106 MB; none |
| fortunes, 64, 16.0 MB | out of the box | 50,557 req/s; 2.92 ms | 38.5 %; 86.0 MB; none |
| fortunes, 64, 16.0 MB | scopes, `3d91900425e` | 76,885 req/s (+52.1 %); 2.29 ms | 6.15 %; 89.2 MB; none |
| fortunes, 64, 16.0 MB | scopes, `3d91900425e`, back-off off | 76,815 req/s (+51.9 %); 2.25 ms | 6.18 %; 89.4 MB; none |
| fortunes, 256, 32.0 MB | out of the box | 65,215 req/s; 8.13 ms | 45.1 %; 92.5 MB; none |
| fortunes, 256, 32.0 MB | scopes, `3d91900425e` | 86,548 req/s (+32.7 %); 6.31 ms | 6.52 %; 103 MB; none |
| fortunes, 256, 32.0 MB | scopes, `3d91900425e`, back-off off | 87,630 req/s (+34.4 %); 6.19 ms | 6.65 %; 103 MB; none |

## server GC

### Closed loop, server GC: throughput

| shape, in flight | configuration | req/s, median (min-max), n | req/s vs out of the box |
|---|---|--:|--:|
| heavy, 64 | out of the box | 22,002 req/s (21,218-22,549), n=3 | - |
| heavy, 64 | scopes, `3d91900425e` | 32,976 req/s (32,488-32,979), n=3 | +49.9 % |
| heavy, 64 | scopes, `3d91900425e`, back-off off | 33,237 req/s (33,008-33,357), n=3 | +51.1 % |
| heavy, 256 | out of the box | 23,264 req/s (23,137-23,601), n=3 | - |
| heavy, 256 | scopes, `3d91900425e` | 36,762 req/s (35,703-37,881), n=3 | +58.0 % |
| heavy, 256 | scopes, `3d91900425e`, back-off off | 36,046 req/s (34,350-36,890), n=3 | +54.9 % |
| api, 64 | out of the box | 15,681 req/s (15,486-15,845), n=3 | - |
| api, 64 | scopes, `3d91900425e` | 17,009 req/s (16,933-17,010), n=3 | +8.5 % |
| api, 64 | scopes, `3d91900425e`, back-off off | 16,663 req/s (16,637-17,536), n=3 | +6.3 % |
| api, 256 | out of the box | 15,331 req/s (14,161-15,922), n=3 | - |
| api, 256 | scopes, `3d91900425e` | 17,375 req/s (15,841-17,706), n=3 | +13.3 % |
| api, 256 | scopes, `3d91900425e`, back-off off | 17,416 req/s (16,523-17,559), n=3 | +13.6 % |
| ingest, 64 | out of the box | 31,154 req/s (30,764-31,467), n=4 | - |
| ingest, 64 | scopes, `3d91900425e` | 31,984 req/s (29,433-32,693), n=4 | +2.7 % |
| ingest, 64 | scopes, `3d91900425e`, back-off off | 32,267 req/s (32,132-32,492), n=4 | +3.6 % |
| ingest, 256 | out of the box | 34,649 req/s (33,250-35,795), n=3 | - |
| ingest, 256 | scopes, `3d91900425e` | 36,351 req/s (36,108-37,083), n=3 | +4.9 % |
| ingest, 256 | scopes, `3d91900425e`, back-off off | 36,865 req/s (36,244-37,337), n=3 | +6.4 % |
| fortunes, 64 | out of the box | 59,616 req/s (58,185-59,661), n=3 | - |
| fortunes, 64 | scopes, `3d91900425e` | 76,780 req/s (75,980-77,281), n=3 | +28.8 % |
| fortunes, 64 | scopes, `3d91900425e`, back-off off | 76,384 req/s (75,205-76,933), n=3 | +28.1 % |
| fortunes, 256 | out of the box | 83,654 req/s (82,755-87,208), n=4 | - |
| fortunes, 256 | scopes, `3d91900425e` | 85,671 req/s (85,008-89,478), n=4 | +2.4 % |
| fortunes, 256 | scopes, `3d91900425e`, back-off off | 85,062 req/s (83,822-89,450), n=4 | +1.7 % |

### Closed loop, server GC: pauses and memory

| shape, in flight | configuration | pause share of wall time; p99 latency | peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 64 | out of the box | 18.4 %; 9.70 ms | 223 MB / 216 MB |
| heavy, 64 | scopes, `3d91900425e` | 0.58 %; 5.79 ms | 227 MB / 194 MB |
| heavy, 64 | scopes, `3d91900425e`, back-off off | 0.57 %; 5.49 ms | 210 MB / 194 MB |
| heavy, 256 | out of the box | 20.5 %; 25.3 ms | 237 MB / 224 MB |
| heavy, 256 | scopes, `3d91900425e` | 0.79 %; 14.6 ms | 222 MB / 205 MB |
| heavy, 256 | scopes, `3d91900425e`, back-off off | 0.93 %; 16.2 ms | 238 MB / 201 MB |
| api, 64 | out of the box | 8.02 %; 10.8 ms | 194 MB / 193 MB |
| api, 64 | scopes, `3d91900425e` | 1.00 %; 10.1 ms | 218 MB / 197 MB |
| api, 64 | scopes, `3d91900425e`, back-off off | 1.47 %; 10.2 ms | 207 MB / 189 MB |
| api, 256 | out of the box | 12.8 %; 36.2 ms | 216 MB / 218 MB |
| api, 256 | scopes, `3d91900425e` | 1.20 %; 32.2 ms | 249 MB / 248 MB |
| api, 256 | scopes, `3d91900425e`, back-off off | 1.16 %; 32.1 ms | 253 MB / 238 MB |
| ingest, 64 | out of the box | 5.59 %; 5.65 ms | 200 MB / 190 MB |
| ingest, 64 | scopes, `3d91900425e` | 1.22 %; 5.11 ms | 209 MB / 187 MB |
| ingest, 64 | scopes, `3d91900425e`, back-off off | 1.22 %; 5.12 ms | 212 MB / 185 MB |
| ingest, 256 | out of the box | 10.3 %; 16.4 ms | 192 MB / 180 MB |
| ingest, 256 | scopes, `3d91900425e` | 1.99 %; 15.1 ms | 222 MB / 194 MB |
| ingest, 256 | scopes, `3d91900425e`, back-off off | 1.95 %; 14.7 ms | 218 MB / 191 MB |
| fortunes, 64 | out of the box | 27.1 %; 2.81 ms | 157 MB / 150 MB |
| fortunes, 64 | scopes, `3d91900425e` | 4.08 %; 2.40 ms | 190 MB / 168 MB |
| fortunes, 64 | scopes, `3d91900425e`, back-off off | 4.13 %; 2.45 ms | 188 MB / 168 MB |
| fortunes, 256 | out of the box | 11.9 %; 6.87 ms | 182 MB / 174 MB |
| fortunes, 256 | scopes, `3d91900425e` | 8.12 %; 6.92 ms | 193 MB / 174 MB |
| fortunes, 256 | scopes, `3d91900425e`, back-off off | 7.81 %; 6.98 ms | 194 MB / 176 MB |

### Fixed load at 50 % and 75 % of out-of-the-box stock's largest req/s, server GC: latency from the scheduled send time

| shape, request rate | configuration | latency p50 / p99 median (min-max) / p99.9 / max | pause share; peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 11,997 req/s | out of the box | 0.69 / 17.4 (4.57-71.3) / 33.3 / 57.0 ms | 12.7 %; 230 MB / 218 MB |
| heavy, 11,997 req/s | scopes, `3d91900425e` | 0.58 / 2.28 (2.26-2.54) / 6.39 / 14.8 ms | 0.25 %; 212 MB / 178 MB |
| heavy, 11,997 req/s | scopes, `3d91900425e`, back-off off | 0.58 / 2.39 (2.20-2.42) / 7.00 / 11.5 ms | 0.28 %; 218 MB / 183 MB |
| heavy, 17,996 req/s | out of the box | 2.04 / 16.3 (15.8-17.9) / 27.5 / 48.2 ms | 18.3 %; 233 MB / 220 MB |
| heavy, 17,996 req/s | scopes, `3d91900425e` | 0.73 / 4.53 (3.32-17.2) / 29.1 / 76.2 ms | 0.35 %; 225 MB / 186 MB |
| heavy, 17,996 req/s | scopes, `3d91900425e`, back-off off | 0.70 / 2.91 (2.86-3.23) / 7.48 / 18.7 ms | 0.33 %; 216 MB / 187 MB |
| api, 8,246 req/s | out of the box | 0.85 / 21.1 (4.73-632) / 42.6 / 84.7 ms | 6.88 %; 225 MB / 221 MB |
| api, 8,246 req/s | scopes, `3d91900425e` | 0.85 / 3.62 (2.69-26.6) / 8.42 / 14.3 ms | 0.48 %; 231 MB / 206 MB |
| api, 8,246 req/s | scopes, `3d91900425e`, back-off off | 0.84 / 2.86 (2.64-2.95) / 6.49 / 15.5 ms | 0.44 %; 236 MB / 208 MB |
| api, 12,370 req/s | out of the box | 1.70 / 374 (14.1-488) / 401 / 415 ms | 9.87 %; 213 MB / 218 MB |
| api, 12,370 req/s | scopes, `3d91900425e` | 1.27 / 294 (6.87-295) / 349 / 372 ms | 0.73 %; 255 MB / 231 MB |
| api, 12,370 req/s | scopes, `3d91900425e`, back-off off | 1.25 / 9.10 (6.17-387) / 18.8 / 37.5 ms | 0.76 %; 246 MB / 223 MB |
| ingest, 16,927 req/s | out of the box | 0.73 / 11.0 (5.78-283) / 30.1 / 47.8 ms | 5.36 %; 191 MB / 181 MB |
| ingest, 16,927 req/s | scopes, `3d91900425e` | 0.69 / 3.82 (3.72-28.1) / 8.25 / 18.0 ms | 0.84 %; 216 MB / 179 MB |
| ingest, 16,927 req/s | scopes, `3d91900425e`, back-off off | 0.70 / 4.38 (3.57-4.93) / 9.16 / 16.5 ms | 0.84 %; 218 MB / 179 MB |
| ingest, 25,391 req/s | out of the box | 1.63 / 122 (115-778) / 178 / 191 ms | 9.37 %; 193 MB / 180 MB |
| ingest, 25,391 req/s | scopes, `3d91900425e` | 1.54 / 880 (816-1,141) / 938 / 952 ms | 1.35 %; 221 MB / 184 MB |
| ingest, 25,391 req/s | scopes, `3d91900425e`, back-off off | 1.79 / 1,143 (673-1,182) / 1,196 / 1,210 ms | 1.26 %; 219 MB / 191 MB |
| fortunes, 34,733 req/s | out of the box | 0.86 / 49.0 (9.26-638) / 77.8 / 108 ms | 13.2 %; 181 MB / 174 MB |
| fortunes, 34,733 req/s | scopes, `3d91900425e` | 0.61 / 6.11 (5.24-9.82) / 12.7 / 43.8 ms | 2.58 %; 187 MB / 166 MB |
| fortunes, 34,733 req/s | scopes, `3d91900425e`, back-off off | 0.62 / 5.46 (5.14-134) / 9.77 / 20.3 ms | 2.35 %; 188 MB / 168 MB |
| fortunes, 52,100 req/s | out of the box | 2.11 / 657 (543-2,543) / 700 / 706 ms | 9.92 %; 182 MB / 175 MB |
| fortunes, 52,100 req/s | scopes, `3d91900425e` | 1.64 / 401 (26.5-629) / 445 / 460 ms | 4.99 %; 190 MB / 168 MB |
| fortunes, 52,100 req/s | scopes, `3d91900425e`, back-off off | 1.54 / 274 (33.1-305) / 304 / 311 ms | 4.61 %; 190 MB / 168 MB |

### Heap hard limit = out-of-the-box stock's peak committed under the final harness, rounded up to 16 MB, server GC: closed loop

| shape, in flight, limit | configuration | req/s (vs out of the box under the limit); p99 latency | pause share; peak RSS; out of memory |
|---|---|--:|--:|
| heavy, 64, 80.0 MB | out of the box | 19,946 req/s; 10.1 ms | 26.8 %; 112 MB; none |
| heavy, 64, 80.0 MB | scopes, `3d91900425e` | 33,193 req/s (+66.4 %); 5.88 ms | 1.72 %; 120 MB; none |
| heavy, 64, 80.0 MB | scopes, `3d91900425e`, back-off off | 31,460 req/s (+57.7 %); 6.61 ms | 1.69 %; 116 MB; none |
| heavy, 256, 96.0 MB | out of the box | 20,912 req/s; 30.1 ms | 28.9 %; 127 MB; none |
| heavy, 256, 96.0 MB | scopes, `3d91900425e` | 36,503 req/s (+74.6 %); 15.5 ms | 1.13 %; 130 MB; none |
| heavy, 256, 96.0 MB | scopes, `3d91900425e`, back-off off | 36,666 req/s (+75.3 %); 15.1 ms | 0.95 %; 126 MB; none |
| api, 64, 64.0 MB | out of the box | 14,440 req/s; 11.5 ms | 12.7 %; 108 MB; none |
| api, 64, 64.0 MB | scopes, `3d91900425e` | 16,841 req/s (+16.6 %); 9.91 ms | 1.32 %; 122 MB; none |
| api, 64, 64.0 MB | scopes, `3d91900425e`, back-off off | 16,968 req/s (+17.5 %); 9.85 ms | 1.34 %; 118 MB; none |
| api, 256, 80.0 MB | out of the box | 14,667 req/s; 37.2 ms | 15.1 %; 132 MB; none |
| api, 256, 80.0 MB | scopes, `3d91900425e` | 17,260 req/s (+17.7 %); 33.2 ms | 1.12 %; 136 MB; none |
| api, 256, 80.0 MB | scopes, `3d91900425e`, back-off off | 17,324 req/s (+18.1 %); 32.4 ms | 2.07 %; 136 MB; none |
| ingest, 64, 48.0 MB | out of the box | 28,228 req/s; 6.17 ms | 14.9 %; 96.8 MB; none |
| ingest, 64, 48.0 MB | scopes, `3d91900425e` | 31,784 req/s (+12.6 %); 5.21 ms | 1.83 %; 117 MB; none |
| ingest, 64, 48.0 MB | scopes, `3d91900425e`, back-off off | 31,839 req/s (+12.8 %); 5.18 ms | 1.94 %; 117 MB; none |
| ingest, 256, 48.0 MB | out of the box | 31,659 req/s; 17.0 ms | 18.2 %; 113 MB; none |
| ingest, 256, 48.0 MB | scopes, `3d91900425e` | 36,373 req/s (+14.9 %); 14.9 ms | 2.83 %; 122 MB; none |
| ingest, 256, 48.0 MB | scopes, `3d91900425e`, back-off off | 36,297 req/s (+14.6 %); 14.7 ms | 2.91 %; 123 MB; none |
| fortunes, 64, 16.0 MB | out of the box | 58,480 req/s; 2.88 ms | 28.1 %; 83.7 MB; none |
| fortunes, 64, 16.0 MB | scopes, `3d91900425e` | 76,683 req/s (+31.1 %); 2.44 ms | 5.04 %; 90.0 MB; none |
| fortunes, 64, 16.0 MB | scopes, `3d91900425e`, back-off off | 75,882 req/s (+29.8 %); 2.49 ms | 5.35 %; 90.0 MB; none |
| fortunes, 256, 48.0 MB | out of the box | 78,790 req/s; 6.99 ms | 33.0 %; 95.6 MB; none |
| fortunes, 256, 48.0 MB | scopes, `3d91900425e` | 87,012 req/s (+10.4 %); 6.20 ms | 3.78 %; 116 MB; none |
| fortunes, 256, 48.0 MB | scopes, `3d91900425e`, back-off off | 87,939 req/s (+11.6 %); 6.24 ms | 3.79 %; 115 MB; none |

The client kept the schedule on the fixed-load rows: its scheduler's wake-up lateness p99 has median 1.26 ms over 48 rows, largest 8.22 ms. The time from the due time to the send (p99) has median 1.62 ms and largest 1411.66 ms (wks-bgc fortunes l75): beyond the scheduler that is requests whose connection was still busy, i.e. queueing the latency must include.

Odd repetitions (req/s more than 5 % from the row's median; kept in the medians):
- svr-bgc-api-c256-on-merged-r0 (15,841 req/s against the row's median 17,375)
- svr-bgc-api-c256-on-merged-nobackoff-r0 (16,523 req/s against the row's median 17,416)
- svr-bgc-api-c256-stock-r0 (14,161 req/s against the row's median 15,331)
- svr-bgc-api-c64-on-merged-nobackoff-r2 (17,536 req/s against the row's median 16,663)
- svr-bgc-fortunes-c256-on-merged-nobackoff-r3 (89,450 req/s against the row's median 85,062)
- svr-bgc-fortunes-c64-stock-lim16-r0 (53,764 req/s against the row's median 58,480)
- svr-bgc-ingest-c64-on-merged-r0 (29,433 req/s against the row's median 31,984)
- wks-bgc-ingest-c64-on-merged-r0 (30,371 req/s against the row's median 32,049)
