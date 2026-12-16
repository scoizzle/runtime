# Bench3: scopes against stock's defaults, fixed-load latency and a heap limit

Runtimes (`@Commit` checked at every run): stock `6d574553e55` and the `before` product `57612b33a23`
are separate Release builds; the fixed product is `c2a2b8e3693` (product code identical to
`b6187706620`; the fixes worker's inert-path root is `33e5d3b7fb4`, export only); client
`76e3c03e6b29`. Server on cores 0-7, client on 8-11, 10 s warm-up and 20 s measured, one run per
exclusive machine lock. Every record carries the idle guard (load average, no other lock holder,
CPU idle); one worker used the machine at a time. Three repetitions per row (a fourth where scopes
and a baseline were within 2 %); cells are medians with (min-max). The heap limit is stock's peak
committed under the final harness, rounded up to 16 MB; fixed load is 50 %/75 % of out-of-the-box
stock's largest closed-loop req/s, open loop with latency measured from the due time.


## Headline: scopes against stock's defaults

## workstation GC

### Closed loop, workstation GC: throughput

| shape, in flight | configuration | req/s, median (min-max), n | req/s vs out of the box |
|---|---|--:|--:|
| heavy, 64 | out of the box | 13,542 req/s (13,427-14,049), n=3 | - |
| heavy, 64 | scopes, `57612b33a23` (before the fixes) | 33,998 req/s (33,207-34,242), n=3 | +151.1 % |
| heavy, 64 | scopes, `c2a2b8e3693` (with the fixes) | 34,024 req/s (33,724-34,162), n=3 | +151.3 % |
| heavy, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 33,790 req/s (33,711-34,397), n=3 | +149.5 % |
| heavy, 256 | out of the box | 13,981 req/s (13,886-14,064), n=3 | - |
| heavy, 256 | scopes, `57612b33a23` (before the fixes) | 36,745 req/s (36,518-38,102), n=3 | +162.8 % |
| heavy, 256 | scopes, `c2a2b8e3693` (with the fixes) | 37,494 req/s (36,800-37,546), n=3 | +168.2 % |
| heavy, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 36,821 req/s (36,722-37,616), n=3 | +163.4 % |
| api, 64 | out of the box | 13,638 req/s (13,569-13,959), n=3 | - |
| api, 64 | scopes, `57612b33a23` (before the fixes) | 17,665 req/s (17,648-17,835), n=3 | +29.5 % |
| api, 64 | scopes, `c2a2b8e3693` (with the fixes) | 17,417 req/s (16,778-17,541), n=3 | +27.7 % |
| api, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 17,271 req/s (16,804-17,455), n=3 | +26.6 % |
| api, 256 | out of the box | 13,262 req/s (13,139-13,448), n=3 | - |
| api, 256 | scopes, `57612b33a23` (before the fixes) | 17,416 req/s (17,227-17,849), n=3 | +31.3 % |
| api, 256 | scopes, `c2a2b8e3693` (with the fixes) | 17,245 req/s (17,196-17,455), n=3 | +30.0 % |
| api, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 17,399 req/s (17,058-17,704), n=3 | +31.2 % |
| ingest, 64 | out of the box | 28,771 req/s (28,681-29,093), n=4 | - |
| ingest, 64 | scopes, `57612b33a23` (before the fixes) | 32,066 req/s (31,774-32,140), n=3 | +11.5 % |
| ingest, 64 | scopes, `c2a2b8e3693` (with the fixes) | 27,854 req/s (27,005-28,868), n=4 | -3.2 % |
| ingest, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 31,367 req/s (30,390-31,756), n=4 | +9.0 % |
| ingest, 256 | out of the box | 29,465 req/s (28,860-29,657), n=3 | - |
| ingest, 256 | scopes, `57612b33a23` (before the fixes) | 35,825 req/s (35,259-36,581), n=3 | +21.6 % |
| ingest, 256 | scopes, `c2a2b8e3693` (with the fixes) | 28,851 req/s (28,513-29,103), n=3 | -2.1 % |
| ingest, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 35,113 req/s (34,954-35,394), n=3 | +19.2 % |
| fortunes, 64 | out of the box | 62,935 req/s (62,616-64,027), n=4 | - |
| fortunes, 64 | scopes, `57612b33a23` (before the fixes) | 69,130 req/s (68,045-70,604), n=4 | +9.8 % |
| fortunes, 64 | scopes, `c2a2b8e3693` (with the fixes) | 60,452 req/s (57,641-62,959), n=3 | -3.9 % |
| fortunes, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 67,295 req/s (66,290-69,307), n=3 | +6.9 % |
| fortunes, 256 | out of the box | 76,270 req/s (75,829-76,422), n=3 | - |
| fortunes, 256 | scopes, `57612b33a23` (before the fixes) | 74,281 req/s (74,227-75,003), n=3 | -2.6 % |
| fortunes, 256 | scopes, `c2a2b8e3693` (with the fixes) | 75,178 req/s (74,486-76,633), n=3 | -1.4 % |
| fortunes, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 74,367 req/s (71,979-74,373), n=3 | -2.5 % |

### Closed loop, workstation GC: pauses and memory

| shape, in flight | configuration | pause share of wall time; p99 latency | peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 64 | out of the box | 45.9 %; 14.3 ms | 175 MB / 166 MB |
| heavy, 64 | scopes, `57612b33a23` (before the fixes) | 1.62 %; 5.92 ms | 175 MB / 164 MB |
| heavy, 64 | scopes, `c2a2b8e3693` (with the fixes) | 1.64 %; 5.89 ms | 170 MB / 162 MB |
| heavy, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 1.66 %; 5.88 ms | 172 MB / 162 MB |
| heavy, 256 | out of the box | 46.7 %; 47.0 ms | 181 MB / 175 MB |
| heavy, 256 | scopes, `57612b33a23` (before the fixes) | 2.38 %; 14.8 ms | 173 MB / 165 MB |
| heavy, 256 | scopes, `c2a2b8e3693` (with the fixes) | 2.40 %; 14.6 ms | 175 MB / 167 MB |
| heavy, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 2.34 %; 14.6 ms | 175 MB / 165 MB |
| api, 64 | out of the box | 22.4 %; 11.2 ms | 176 MB / 176 MB |
| api, 64 | scopes, `57612b33a23` (before the fixes) | 1.56 %; 9.09 ms | 178 MB / 173 MB |
| api, 64 | scopes, `c2a2b8e3693` (with the fixes) | 1.56 %; 9.39 ms | 178 MB / 173 MB |
| api, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 1.52 %; 9.64 ms | 179 MB / 173 MB |
| api, 256 | out of the box | 27.0 %; 41.4 ms | 197 MB / 205 MB |
| api, 256 | scopes, `57612b33a23` (before the fixes) | 2.16 %; 31.5 ms | 192 MB / 197 MB |
| api, 256 | scopes, `c2a2b8e3693` (with the fixes) | 2.15 %; 31.4 ms | 196 MB / 200 MB |
| api, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 2.13 %; 31.7 ms | 193 MB / 200 MB |
| ingest, 64 | out of the box | 16.4 %; 6.35 ms | 166 MB / 157 MB |
| ingest, 64 | scopes, `57612b33a23` (before the fixes) | 1.72 %; 5.81 ms | 193 MB / 170 MB |
| ingest, 64 | scopes, `c2a2b8e3693` (with the fixes) | 16.3 %; 6.55 ms | 173 MB / 163 MB |
| ingest, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 1.82 %; 6.08 ms | 190 MB / 172 MB |
| ingest, 256 | out of the box | 27.4 %; 18.5 ms | 174 MB / 164 MB |
| ingest, 256 | scopes, `57612b33a23` (before the fixes) | 2.98 %; 14.7 ms | 195 MB / 179 MB |
| ingest, 256 | scopes, `c2a2b8e3693` (with the fixes) | 26.2 %; 18.6 ms | 179 MB / 169 MB |
| ingest, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 3.02 %; 15.3 ms | 196 MB / 180 MB |
| fortunes, 64 | out of the box | 15.0 %; 2.68 ms | 160 MB / 155 MB |
| fortunes, 64 | scopes, `57612b33a23` (before the fixes) | 2.22 %; 2.68 ms | 197 MB / 179 MB |
| fortunes, 64 | scopes, `c2a2b8e3693` (with the fixes) | 15.0 %; 2.85 ms | 166 MB / 161 MB |
| fortunes, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 2.34 %; 2.72 ms | 201 MB / 176 MB |
| fortunes, 256 | out of the box | 34.1 %; 6.90 ms | 166 MB / 160 MB |
| fortunes, 256 | scopes, `57612b33a23` (before the fixes) | 3.94 %; 7.04 ms | 200 MB / 176 MB |
| fortunes, 256 | scopes, `c2a2b8e3693` (with the fixes) | 33.3 %; 6.93 ms | 172 MB / 168 MB |
| fortunes, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 3.95 %; 6.98 ms | 200 MB / 176 MB |

### Fixed load at 50 % and 75 % of out-of-the-box stock's largest req/s, workstation GC: latency from the scheduled send time

| shape, request rate | configuration | latency p50 / p99 median (min-max) / p99.9 / max | pause share; peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 6,990 req/s | out of the box | 0.63 / 2.24 (2.07-2.59) / 4.33 / 9.82 ms | 16.8 %; 180 MB / 168 MB |
| heavy, 6,990 req/s | scopes, `57612b33a23` (before the fixes) | 0.55 / 1.57 (1.56-1.58) / 2.83 / 6.19 ms | 0.25 %; 183 MB / 166 MB |
| heavy, 6,990 req/s | scopes, `c2a2b8e3693` (with the fixes) | 0.55 / 1.56 (1.53-51.0) / 2.80 / 7.19 ms | 0.29 %; 172 MB / 161 MB |
| heavy, 6,990 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.55 / 4.93 (1.54-11.4) / 47.8 / 69.0 ms | 0.29 %; 178 MB / 161 MB |
| heavy, 10,485 req/s | out of the box | 0.96 / 3.33 (3.29-207) / 6.99 / 21.8 ms | 28.1 %; 185 MB / 167 MB |
| heavy, 10,485 req/s | scopes, `57612b33a23` (before the fixes) | 0.54 / 2.13 (1.99-2.14) / 4.07 / 8.76 ms | 0.49 %; 177 MB / 163 MB |
| heavy, 10,485 req/s | scopes, `c2a2b8e3693` (with the fixes) | 0.55 / 2.19 (2.00-8.34) / 3.82 / 7.45 ms | 0.45 %; 181 MB / 161 MB |
| heavy, 10,485 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.55 / 2.14 (2.14-9.31) / 4.53 / 9.98 ms | 0.48 %; 175 MB / 161 MB |
| api, 6,863 req/s | out of the box | 0.81 / 3.02 (2.77-4.45) / 4.99 / 10.6 ms | 9.26 %; 194 MB / 200 MB |
| api, 6,863 req/s | scopes, `57612b33a23` (before the fixes) | 0.76 / 2.14 (2.05-2.25) / 3.58 / 7.89 ms | 0.52 %; 195 MB / 201 MB |
| api, 6,863 req/s | scopes, `c2a2b8e3693` (with the fixes) | 0.78 / 5.53 (2.14-11.9) / 23.7 / 37.2 ms | 0.54 %; 201 MB / 200 MB |
| api, 6,863 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.77 / 2.33 (2.05-102) / 4.41 / 7.35 ms | 0.54 %; 196 MB / 204 MB |
| api, 10,294 req/s | out of the box | 1.29 / 174 (157-683) / 217 / 238 ms | 15.9 %; 195 MB / 202 MB |
| api, 10,294 req/s | scopes, `57612b33a23` (before the fixes) | 0.90 / 3.55 (3.52-3.55) / 6.01 / 12.0 ms | 0.92 %; 196 MB / 201 MB |
| api, 10,294 req/s | scopes, `c2a2b8e3693` (with the fixes) | 0.93 / 3.97 (3.59-23.4) / 7.29 / 13.5 ms | 0.89 %; 198 MB / 201 MB |
| api, 10,294 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.92 / 3.79 (3.49-3.93) / 7.50 / 16.9 ms | 0.89 %; 197 MB / 203 MB |
| ingest, 15,001 req/s | out of the box | 0.72 / 4.86 (4.07-4.88) / 8.07 / 13.4 ms | 10.4 %; 174 MB / 165 MB |
| ingest, 15,001 req/s | scopes, `57612b33a23` (before the fixes) | 0.61 / 4.46 (4.29-4.49) / 7.33 / 12.3 ms | 0.91 %; 194 MB / 168 MB |
| ingest, 15,001 req/s | scopes, `c2a2b8e3693` (with the fixes) | 0.72 / 4.43 (4.38-6.61) / 6.97 / 13.3 ms | 9.51 %; 179 MB / 169 MB |
| ingest, 15,001 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.62 / 4.54 (4.50-4.59) / 7.94 / 11.9 ms | 0.85 %; 195 MB / 167 MB |
| ingest, 22,502 req/s | out of the box | 2.38 / 926 (362-1,402) / 964 / 980 ms | 20.5 %; 175 MB / 165 MB |
| ingest, 22,502 req/s | scopes, `57612b33a23` (before the fixes) | 0.96 / 7.72 (6.85-9.53) / 12.7 / 21.0 ms | 1.58 %; 191 MB / 167 MB |
| ingest, 22,502 req/s | scopes, `c2a2b8e3693` (with the fixes) | 2.25 / 1,023 (619-1,297) / 1,065 / 1,082 ms | 20.4 %; 182 MB / 171 MB |
| ingest, 22,502 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.98 / 7.92 (7.86-24.2) / 13.5 / 21.8 ms | 1.61 %; 193 MB / 167 MB |
| fortunes, 38,740 req/s | out of the box | 1.12 / 7.20 (6.73-43.6) / 9.93 / 19.4 ms | 13.6 %; 164 MB / 157 MB |
| fortunes, 38,740 req/s | scopes, `57612b33a23` (before the fixes) | 0.73 / 7.89 (7.13-8.06) / 11.8 / 24.4 ms | 1.87 %; 196 MB / 175 MB |
| fortunes, 38,740 req/s | scopes, `c2a2b8e3693` (with the fixes) | 1.08 / 6.93 (6.90-7.85) / 10.6 / 23.3 ms | 13.4 %; 167 MB / 162 MB |
| fortunes, 38,740 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.77 / 8.00 (7.46-10.7) / 13.0 / 42.0 ms | 1.93 %; 201 MB / 179 MB |
| fortunes, 58,110 req/s | out of the box | 6.60 / 841 (686-1,011) / 874 / 879 ms | 26.6 %; 164 MB / 159 MB |
| fortunes, 58,110 req/s | scopes, `57612b33a23` (before the fixes) | 320 / 1,051 (814-1,228) / 1,054 / 1,060 ms | 3.53 %; 204 MB / 179 MB |
| fortunes, 58,110 req/s | scopes, `c2a2b8e3693` (with the fixes) | 4.75 / 578 (557-840) / 604 / 614 ms | 25.8 %; 171 MB / 165 MB |
| fortunes, 58,110 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 946 / 1,366 (1,351-1,576) / 1,376 / 1,388 ms | 3.28 %; 200 MB / 172 MB |

### Heap hard limit = out-of-the-box stock's peak committed under the final harness, rounded up to 16 MB, workstation GC: closed loop

| shape, in flight, limit | configuration | req/s (vs out of the box under the limit); p99 latency | pause share; peak RSS; out of memory |
|---|---|--:|--:|
| heavy, 64, 32.0 MB | out of the box | 13,349 req/s; 14.1 ms | 46.3 %; 104 MB; none |
| heavy, 64, 32.0 MB | scopes, `57612b33a23` (before the fixes) | 33,660 req/s (+152.2 %); 5.97 ms | 1.78 %; 97.1 MB; none |
| heavy, 64, 32.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 34,003 req/s (+154.7 %); 5.86 ms | 1.71 %; 96.6 MB; none |
| heavy, 64, 32.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 34,401 req/s (+157.7 %); 5.70 ms | 1.71 %; 96.5 MB; none |
| heavy, 256, 48.0 MB | out of the box | 13,320 req/s; 52.6 ms | 47.7 %; 111 MB; none |
| heavy, 256, 48.0 MB | scopes, `57612b33a23` (before the fixes) | 37,329 req/s (+180.2 %); 14.6 ms | 2.37 %; 102 MB; none |
| heavy, 256, 48.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 36,562 req/s (+174.5 %); 14.7 ms | 2.33 %; 102 MB; none |
| heavy, 256, 48.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 36,952 req/s (+177.4 %); 14.8 ms | 2.31 %; 105 MB; none |
| api, 64, 48.0 MB | out of the box | 13,407 req/s; 11.4 ms | 22.8 %; 106 MB; none |
| api, 64, 48.0 MB | scopes, `57612b33a23` (before the fixes) | 17,535 req/s (+30.8 %); 9.23 ms | 1.63 %; 107 MB; none |
| api, 64, 48.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 17,429 req/s (+30.0 %); 9.18 ms | 1.62 %; 107 MB; none |
| api, 64, 48.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 17,174 req/s (+28.1 %); 9.49 ms | 1.63 %; 105 MB; none |
| api, 256, 80.0 MB | out of the box | 13,143 req/s; 39.2 ms | 26.8 %; 124 MB; none |
| api, 256, 80.0 MB | scopes, `57612b33a23` (before the fixes) | 17,334 req/s (+31.9 %); 32.0 ms | 2.17 %; 122 MB; none |
| api, 256, 80.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 17,419 req/s (+32.5 %); 32.1 ms | 2.15 %; 122 MB; none |
| api, 256, 80.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 17,357 req/s (+32.1 %); 32.2 ms | 2.21 %; 122 MB; none |
| ingest, 64, 32.0 MB | out of the box | 26,015 req/s; 6.75 ms | 23.3 %; 92.2 MB; none |
| ingest, 64, 32.0 MB | scopes, `57612b33a23` (before the fixes) | 31,261 req/s (+20.2 %); 5.95 ms | 2.67 %; 103 MB; none |
| ingest, 64, 32.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 25,635 req/s (-1.5 %); 6.82 ms | 24.1 %; 97.1 MB; none |
| ingest, 64, 32.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 31,415 req/s (+20.8 %); 5.95 ms | 2.68 %; 103 MB; none |
| ingest, 256, 32.0 MB | out of the box | 25,602 req/s; 21.2 ms | 34.6 %; 102 MB; none |
| ingest, 256, 32.0 MB | scopes, `57612b33a23` (before the fixes) | 35,346 req/s (+38.1 %); 15.3 ms | 3.89 %; 103 MB; none |
| ingest, 256, 32.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 26,303 req/s (+2.7 %); 20.4 ms | 31.5 %; 104 MB; none |
| ingest, 256, 32.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 35,715 req/s (+39.5 %); 14.9 ms | 3.76 %; 103 MB; none |
| fortunes, 64, 16.0 MB | out of the box | 49,701 req/s; 2.96 ms | 36.9 %; 84.6 MB; none |
| fortunes, 64, 16.0 MB | scopes, `57612b33a23` (before the fixes) | 66,695 req/s (+34.2 %); 2.62 ms | 5.23 %; 86.8 MB; none |
| fortunes, 64, 16.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 51,306 req/s (+3.2 %); 2.83 ms | 37.1 %; 86.2 MB; none |
| fortunes, 64, 16.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 66,868 req/s (+34.5 %); 2.64 ms | 5.19 %; 86.2 MB; none |
| fortunes, 256, 32.0 MB | out of the box | 62,347 req/s; 8.62 ms | 41.2 %; 92.7 MB; none |
| fortunes, 256, 32.0 MB | scopes, `57612b33a23` (before the fixes) | 73,211 req/s (+17.4 %); 7.03 ms | 5.41 %; 102 MB; none |
| fortunes, 256, 32.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 63,705 req/s (+2.2 %); 8.22 ms | 41.2 %; 97.9 MB; none |
| fortunes, 256, 32.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 73,838 req/s (+18.4 %); 7.14 ms | 5.50 %; 100.0 MB; none |

## server GC

### Closed loop, server GC: throughput

| shape, in flight | configuration | req/s, median (min-max), n | req/s vs out of the box |
|---|---|--:|--:|
| heavy, 64 | out of the box | 23,146 req/s (22,718-24,829), n=3 | - |
| heavy, 64 | scopes, `57612b33a23` (before the fixes) | 33,959 req/s (33,904-34,421), n=3 | +46.7 % |
| heavy, 64 | scopes, `c2a2b8e3693` (with the fixes) | 34,326 req/s (33,806-34,340), n=3 | +48.3 % |
| heavy, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 34,521 req/s (34,194-34,994), n=3 | +49.1 % |
| heavy, 256 | out of the box | 23,438 req/s (22,449-24,060), n=3 | - |
| heavy, 256 | scopes, `57612b33a23` (before the fixes) | 37,965 req/s (37,527-38,573), n=3 | +62.0 % |
| heavy, 256 | scopes, `c2a2b8e3693` (with the fixes) | 37,394 req/s (36,378-38,531), n=3 | +59.5 % |
| heavy, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 37,559 req/s (36,984-38,125), n=3 | +60.2 % |
| api, 64 | out of the box | 16,317 req/s (15,886-16,476), n=4 | - |
| api, 64 | scopes, `57612b33a23` (before the fixes) | 17,547 req/s (17,367-17,640), n=4 | +7.5 % |
| api, 64 | scopes, `c2a2b8e3693` (with the fixes) | 17,623 req/s (17,473-17,836), n=4 | +8.0 % |
| api, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 17,542 req/s (15,858-17,649), n=4 | +7.5 % |
| api, 256 | out of the box | 16,350 req/s (15,693-16,559), n=4 | - |
| api, 256 | scopes, `57612b33a23` (before the fixes) | 17,654 req/s (17,468-17,864), n=3 | +8.0 % |
| api, 256 | scopes, `c2a2b8e3693` (with the fixes) | 17,466 req/s (16,980-17,684), n=4 | +6.8 % |
| api, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 17,529 req/s (17,443-17,876), n=4 | +7.2 % |
| ingest, 64 | out of the box | 30,748 req/s (28,648-31,598), n=4 | - |
| ingest, 64 | scopes, `57612b33a23` (before the fixes) | 32,129 req/s (31,420-32,652), n=4 | +4.5 % |
| ingest, 64 | scopes, `c2a2b8e3693` (with the fixes) | 30,416 req/s (30,298-30,616), n=4 | -1.1 % |
| ingest, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 31,714 req/s (31,316-31,906), n=4 | +3.1 % |
| ingest, 256 | out of the box | 35,461 req/s (34,284-36,581), n=4 | - |
| ingest, 256 | scopes, `57612b33a23` (before the fixes) | 36,020 req/s (35,301-37,337), n=4 | +1.6 % |
| ingest, 256 | scopes, `c2a2b8e3693` (with the fixes) | 33,548 req/s (33,257-33,814), n=4 | -5.4 % |
| ingest, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 35,461 req/s (35,236-35,627), n=4 | -0.0 % |
| fortunes, 64 | out of the box | 56,617 req/s (56,583-57,059), n=3 | - |
| fortunes, 64 | scopes, `57612b33a23` (before the fixes) | 66,568 req/s (64,780-68,701), n=3 | +17.6 % |
| fortunes, 64 | scopes, `c2a2b8e3693` (with the fixes) | 55,959 req/s (55,347-56,362), n=3 | -1.2 % |
| fortunes, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 65,679 req/s (50,704-67,488), n=3 | +16.0 % |
| fortunes, 256 | out of the box | 68,533 req/s (61,896-70,871), n=4 | - |
| fortunes, 256 | scopes, `57612b33a23` (before the fixes) | 73,906 req/s (73,136-74,757), n=3 | +7.8 % |
| fortunes, 256 | scopes, `c2a2b8e3693` (with the fixes) | 69,089 req/s (66,195-72,209), n=4 | +0.8 % |
| fortunes, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 74,476 req/s (70,909-75,487), n=4 | +8.7 % |

### Closed loop, server GC: pauses and memory

| shape, in flight | configuration | pause share of wall time; p99 latency | peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 64 | out of the box | 19.5 %; 9.37 ms | 223 MB / 217 MB |
| heavy, 64 | scopes, `57612b33a23` (before the fixes) | 0.56 %; 5.81 ms | 217 MB / 194 MB |
| heavy, 64 | scopes, `c2a2b8e3693` (with the fixes) | 0.59 %; 5.81 ms | 218 MB / 191 MB |
| heavy, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.52 %; 5.57 ms | 202 MB / 187 MB |
| heavy, 256 | out of the box | 21.0 %; 26.2 ms | 232 MB / 223 MB |
| heavy, 256 | scopes, `57612b33a23` (before the fixes) | 0.92 %; 14.2 ms | 225 MB / 203 MB |
| heavy, 256 | scopes, `c2a2b8e3693` (with the fixes) | 0.92 %; 14.8 ms | 235 MB / 206 MB |
| heavy, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.94 %; 15.1 ms | 225 MB / 201 MB |
| api, 64 | out of the box | 8.68 %; 10.2 ms | 211 MB / 209 MB |
| api, 64 | scopes, `57612b33a23` (before the fixes) | 0.93 %; 9.53 ms | 209 MB / 194 MB |
| api, 64 | scopes, `c2a2b8e3693` (with the fixes) | 0.85 %; 9.24 ms | 219 MB / 201 MB |
| api, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 1.12 %; 9.57 ms | 212 MB / 197 MB |
| api, 256 | out of the box | 13.0 %; 34.0 ms | 211 MB / 218 MB |
| api, 256 | scopes, `57612b33a23` (before the fixes) | 1.23 %; 31.7 ms | 245 MB / 245 MB |
| api, 256 | scopes, `c2a2b8e3693` (with the fixes) | 1.19 %; 32.1 ms | 246 MB / 243 MB |
| api, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 1.13 %; 31.9 ms | 246 MB / 243 MB |
| ingest, 64 | out of the box | 5.34 %; 6.35 ms | 212 MB / 202 MB |
| ingest, 64 | scopes, `57612b33a23` (before the fixes) | 1.33 %; 5.81 ms | 204 MB / 185 MB |
| ingest, 64 | scopes, `c2a2b8e3693` (with the fixes) | 5.70 %; 6.39 ms | 182 MB / 171 MB |
| ingest, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 1.42 %; 5.90 ms | 208 MB / 186 MB |
| ingest, 256 | out of the box | 7.10 %; 14.9 ms | 210 MB / 200 MB |
| ingest, 256 | scopes, `57612b33a23` (before the fixes) | 1.94 %; 15.4 ms | 212 MB / 190 MB |
| ingest, 256 | scopes, `c2a2b8e3693` (with the fixes) | 9.96 %; 16.7 ms | 192 MB / 180 MB |
| ingest, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 2.12 %; 15.9 ms | 210 MB / 186 MB |
| fortunes, 64 | out of the box | 26.1 %; 2.90 ms | 156 MB / 150 MB |
| fortunes, 64 | scopes, `57612b33a23` (before the fixes) | 3.55 %; 2.79 ms | 184 MB / 168 MB |
| fortunes, 64 | scopes, `c2a2b8e3693` (with the fixes) | 26.0 %; 2.99 ms | 159 MB / 152 MB |
| fortunes, 64 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 3.54 %; 2.79 ms | 181 MB / 168 MB |
| fortunes, 256 | out of the box | 9.65 %; 8.16 ms | 182 MB / 174 MB |
| fortunes, 256 | scopes, `57612b33a23` (before the fixes) | 2.05 %; 7.06 ms | 196 MB / 179 MB |
| fortunes, 256 | scopes, `c2a2b8e3693` (with the fixes) | 8.83 %; 8.23 ms | 215 MB / 202 MB |
| fortunes, 256 | scopes, `c2a2b8e3693` (with the fixes), back-off off | 2.87 %; 7.36 ms | 189 MB / 176 MB |

### Fixed load at 50 % and 75 % of out-of-the-box stock's largest req/s, server GC: latency from the scheduled send time

| shape, request rate | configuration | latency p50 / p99 median (min-max) / p99.9 / max | pause share; peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 11,997 req/s | out of the box | 0.67 / 59.3 (8.01-93.6) / 118 / 140 ms | 14.0 %; 230 MB / 215 MB |
| heavy, 11,997 req/s | scopes, `57612b33a23` (before the fixes) | 0.56 / 2.25 (2.22-2.89) / 6.20 / 14.4 ms | 0.27 %; 212 MB / 183 MB |
| heavy, 11,997 req/s | scopes, `c2a2b8e3693` (with the fixes) | 0.57 / 2.40 (2.24-2.46) / 6.94 / 11.1 ms | 0.27 %; 211 MB / 182 MB |
| heavy, 11,997 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.56 / 2.34 (2.11-2.42) / 4.54 / 13.0 ms | 0.20 %; 212 MB / 184 MB |
| heavy, 17,996 req/s | out of the box | 43.0 / 1,347 (83.1-4,773) / 1,382 / 1,396 ms | 23.5 %; 240 MB / 224 MB |
| heavy, 17,996 req/s | scopes, `57612b33a23` (before the fixes) | 0.68 / 3.46 (3.19-4.10) / 7.21 / 21.2 ms | 0.29 %; 212 MB / 186 MB |
| heavy, 17,996 req/s | scopes, `c2a2b8e3693` (with the fixes) | 0.70 / 3.49 (3.41-7.21) / 7.67 / 16.0 ms | 0.36 %; 226 MB / 183 MB |
| heavy, 17,996 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.70 / 3.43 (3.38-3.87) / 6.98 / 14.4 ms | 0.33 %; 219 MB / 184 MB |
| api, 8,246 req/s | out of the box | 0.83 / 5.60 (4.46-23.4) / 17.6 / 31.8 ms | 5.27 %; 214 MB / 218 MB |
| api, 8,246 req/s | scopes, `57612b33a23` (before the fixes) | 0.80 / 3.08 (2.48-3.27) / 8.44 / 14.4 ms | 0.55 %; 231 MB / 207 MB |
| api, 8,246 req/s | scopes, `c2a2b8e3693` (with the fixes) | 0.81 / 3.01 (2.95-3.32) / 8.80 / 14.4 ms | 0.55 %; 227 MB / 209 MB |
| api, 8,246 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.82 / 27.4 (4.77-38.8) / 61.1 / 87.3 ms | 0.51 %; 236 MB / 209 MB |
| api, 12,370 req/s | out of the box | 1.88 / 586 (103-1,717) / 633 / 651 ms | 10.4 %; 215 MB / 217 MB |
| api, 12,370 req/s | scopes, `57612b33a23` (before the fixes) | 1.17 / 6.87 (6.68-7.11) / 13.3 / 27.5 ms | 0.82 %; 249 MB / 225 MB |
| api, 12,370 req/s | scopes, `c2a2b8e3693` (with the fixes) | 1.21 / 7.53 (5.69-58.7) / 24.4 / 47.2 ms | 0.80 %; 246 MB / 242 MB |
| api, 12,370 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 1.22 / 7.89 (7.80-9.80) / 15.8 / 26.9 ms | 0.83 %; 239 MB / 223 MB |
| ingest, 16,927 req/s | out of the box | 0.70 / 26.6 (22.9-32.4) / 78.8 / 94.7 ms | 5.00 %; 191 MB / 180 MB |
| ingest, 16,927 req/s | scopes, `57612b33a23` (before the fixes) | 0.66 / 5.59 (5.40-5.80) / 9.68 / 16.6 ms | 0.81 %; 213 MB / 183 MB |
| ingest, 16,927 req/s | scopes, `c2a2b8e3693` (with the fixes) | 0.70 / 8.94 (8.05-13.9) / 30.3 / 46.3 ms | 3.82 %; 195 MB / 184 MB |
| ingest, 16,927 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.68 / 6.18 (5.83-44.7) / 11.1 / 20.9 ms | 0.82 %; 211 MB / 179 MB |
| ingest, 25,391 req/s | out of the box | 1.96 / 155 (105-472) / 214 / 225 ms | 8.98 %; 194 MB / 184 MB |
| ingest, 25,391 req/s | scopes, `57612b33a23` (before the fixes) | 1.37 / 45.3 (30.1-109) / 106 / 122 ms | 1.30 %; 212 MB / 187 MB |
| ingest, 25,391 req/s | scopes, `c2a2b8e3693` (with the fixes) | 2.13 / 460 (180-1,135) / 511 / 528 ms | 8.88 %; 196 MB / 186 MB |
| ingest, 25,391 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 1.61 / 325 (287-555) / 365 / 377 ms | 1.41 %; 214 MB / 187 MB |
| fortunes, 34,733 req/s | out of the box | 0.71 / 40.6 (8.28-58.6) / 75.4 / 90.2 ms | 5.64 %; 182 MB / 174 MB |
| fortunes, 34,733 req/s | scopes, `57612b33a23` (before the fixes) | 0.62 / 6.57 (6.47-6.86) / 10.4 / 22.0 ms | 2.71 %; 183 MB / 163 MB |
| fortunes, 34,733 req/s | scopes, `c2a2b8e3693` (with the fixes) | 0.68 / 26.5 (12.1-283) / 41.0 / 53.7 ms | 5.41 %; 183 MB / 176 MB |
| fortunes, 34,733 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 0.62 / 6.90 (6.08-7.33) / 10.7 / 19.1 ms | 1.09 %; 192 MB / 172 MB |
| fortunes, 52,100 req/s | out of the box | 5.40 / 576 (62.8-726) / 601 / 611 ms | 3.97 %; 220 MB / 213 MB |
| fortunes, 52,100 req/s | scopes, `57612b33a23` (before the fixes) | 3.00 / 272 (10.0-458) / 301 / 309 ms | 4.83 %; 184 MB / 168 MB |
| fortunes, 52,100 req/s | scopes, `c2a2b8e3693` (with the fixes) | 7.05 / 663 (280-952) / 676 / 682 ms | 8.36 %; 188 MB / 181 MB |
| fortunes, 52,100 req/s | scopes, `c2a2b8e3693` (with the fixes), back-off off | 3.01 / 176 (13.5-256) / 211 / 221 ms | 1.79 %; 202 MB / 181 MB |

### Heap hard limit = out-of-the-box stock's peak committed under the final harness, rounded up to 16 MB, server GC: closed loop

| shape, in flight, limit | configuration | req/s (vs out of the box under the limit); p99 latency | pause share; peak RSS; out of memory |
|---|---|--:|--:|
| heavy, 64, 80.0 MB | out of the box | 20,012 req/s; 10.6 ms | 25.6 %; 113 MB; none |
| heavy, 64, 80.0 MB | scopes, `57612b33a23` (before the fixes) | 33,904 req/s (+69.4 %); 5.91 ms | 1.60 %; 112 MB; none |
| heavy, 64, 80.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 33,432 req/s (+67.1 %); 6.11 ms | 1.65 %; 113 MB; none |
| heavy, 64, 80.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 34,202 req/s (+70.9 %); 5.78 ms | 0.72 %; 117 MB; none |
| heavy, 256, 96.0 MB | out of the box | 20,626 req/s; 31.2 ms | 30.1 %; 126 MB; none |
| heavy, 256, 96.0 MB | scopes, `57612b33a23` (before the fixes) | 37,682 req/s (+82.7 %); 14.9 ms | 0.97 %; 124 MB; none |
| heavy, 256, 96.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 38,386 req/s (+86.1 %); 13.9 ms | 1.05 %; 122 MB; none |
| heavy, 256, 96.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 37,752 req/s (+83.0 %); 14.3 ms | 0.95 %; 125 MB; none |
| api, 64, 64.0 MB | out of the box | 14,858 req/s; 11.2 ms | 12.8 %; 108 MB; none |
| api, 64, 64.0 MB | scopes, `57612b33a23` (before the fixes) | 17,746 req/s (+19.4 %); 9.10 ms | 1.31 %; 119 MB; none |
| api, 64, 64.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 17,427 req/s (+17.3 %); 9.47 ms | 1.30 %; 122 MB; none |
| api, 64, 64.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 17,568 req/s (+18.2 %); 9.33 ms | 1.34 %; 122 MB; none |
| api, 256, 80.0 MB | out of the box | 14,848 req/s; 36.4 ms | 14.9 %; 131 MB; none |
| api, 256, 80.0 MB | scopes, `57612b33a23` (before the fixes) | 17,591 req/s (+18.5 %); 31.2 ms | 1.17 %; 132 MB; none |
| api, 256, 80.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 17,196 req/s (+15.8 %); 34.0 ms | 1.27 %; 133 MB; none |
| api, 256, 80.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 17,117 req/s (+15.3 %); 32.7 ms | 1.00 %; 134 MB; none |
| ingest, 64, 48.0 MB | out of the box | 28,092 req/s; 6.56 ms | 14.5 %; 95.3 MB; none |
| ingest, 64, 48.0 MB | scopes, `57612b33a23` (before the fixes) | 31,790 req/s (+13.2 %); 5.79 ms | 1.98 %; 114 MB; none |
| ingest, 64, 48.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 28,543 req/s (+1.6 %); 6.44 ms | 13.2 %; 98.4 MB; none |
| ingest, 64, 48.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 31,590 req/s (+12.5 %); 6.16 ms | 1.99 %; 112 MB; none |
| ingest, 256, 48.0 MB | out of the box | 32,876 req/s; 16.5 ms | 15.5 %; 112 MB; none |
| ingest, 256, 48.0 MB | scopes, `57612b33a23` (before the fixes) | 35,883 req/s (+9.1 %); 14.9 ms | 2.36 %; 119 MB; none |
| ingest, 256, 48.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 31,871 req/s (-3.1 %); 16.8 ms | 17.5 %; 117 MB; none |
| ingest, 256, 48.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 36,100 req/s (+9.8 %); 14.6 ms | 2.21 %; 120 MB; none |
| fortunes, 64, 16.0 MB | out of the box | 55,377 req/s; 2.97 ms | 25.9 %; 85.9 MB; none |
| fortunes, 64, 16.0 MB | scopes, `57612b33a23` (before the fixes) | 65,279 req/s (+17.9 %); 2.87 ms | 4.27 %; 86.6 MB; none |
| fortunes, 64, 16.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 51,649 req/s (-6.7 %); 2.95 ms | 33.8 %; 87.3 MB; none |
| fortunes, 64, 16.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 66,087 req/s (+19.3 %); 2.90 ms | 4.43 %; 87.3 MB; none |
| fortunes, 256, 48.0 MB | out of the box | 74,816 req/s; 7.28 ms | 19.1 %; 101 MB; none |
| fortunes, 256, 48.0 MB | scopes, `57612b33a23` (before the fixes) | 73,517 req/s (-1.7 %); 6.83 ms | 3.26 %; 102 MB; none |
| fortunes, 256, 48.0 MB | scopes, `c2a2b8e3693` (with the fixes) | 75,638 req/s (+1.1 %); 7.24 ms | 32.0 %; 95.9 MB; none |
| fortunes, 256, 48.0 MB | scopes, `c2a2b8e3693` (with the fixes), back-off off | 74,446 req/s (-0.5 %); 6.92 ms | 3.01 %; 105 MB; none |

## Side comparison: hand-tuned gen0

Stock with a fixed gen0 budget (the smallest and largest budget set to the same value), matched per row on the scoped run's peak resident memory. Separate from the headline above.

### workstation GC

### Closed loop, workstation GC: throughput

| shape, in flight | configuration | req/s, median (min-max), n | req/s vs out of the box |
|---|---|--:|--:|
| heavy, 64 | out of the box | 13,542 req/s (13,427-14,049), n=3 | - |
| heavy, 64 | tuned, gen0 fixed at 8 MB | 16,471 req/s (16,350-16,548), n=3 | +21.6 % |
| heavy, 256 | out of the box | 13,981 req/s (13,886-14,064), n=3 | - |
| heavy, 256 | tuned, gen0 fixed at 4 MB | 11,702 req/s (11,175-12,014), n=3 | -16.3 % |
| api, 64 | out of the box | 13,638 req/s (13,569-13,959), n=3 | - |
| api, 64 | tuned, gen0 fixed at 8 MB | 15,101 req/s (14,038-15,373), n=3 | +10.7 % |
| api, 256 | out of the box | 13,262 req/s (13,139-13,448), n=3 | - |
| api, 256 | tuned, gen0 fixed at 8 MB | 14,495 req/s (12,316-14,974), n=3 | +9.3 % |
| ingest, 64 | out of the box | 28,771 req/s (28,681-29,093), n=4 | - |
| ingest, 64 | tuned, gen0 fixed at 24 MB | 31,679 req/s (30,923-33,000), n=4 | +10.1 % |
| ingest, 256 | out of the box | 29,465 req/s (28,860-29,657), n=3 | - |
| ingest, 256 | tuned, gen0 fixed at 16 MB | 34,368 req/s (34,300-35,407), n=3 | +16.6 % |
| fortunes, 64 | out of the box | 62,935 req/s (62,616-64,027), n=4 | - |
| fortunes, 64 | tuned, gen0 fixed at 32 MB | 70,606 req/s (61,157-72,038), n=4 | +12.2 % |
| fortunes, 256 | out of the box | 76,270 req/s (75,829-76,422), n=3 | - |
| fortunes, 256 | tuned, gen0 fixed at 48 MB | 76,731 req/s (75,316-78,897), n=3 | +0.6 % |

### Closed loop, workstation GC: pauses and memory

| shape, in flight | configuration | pause share of wall time; p99 latency | peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 64 | out of the box | 45.9 %; 14.3 ms | 175 MB / 166 MB |
| heavy, 64 | tuned, gen0 fixed at 8 MB | 37.1 %; 11.1 ms | 174 MB / 167 MB |
| heavy, 256 | out of the box | 46.7 %; 47.0 ms | 181 MB / 175 MB |
| heavy, 256 | tuned, gen0 fixed at 4 MB | 52.2 %; 54.5 ms | 183 MB / 173 MB |
| api, 64 | out of the box | 22.4 %; 11.2 ms | 176 MB / 176 MB |
| api, 64 | tuned, gen0 fixed at 8 MB | 14.4 %; 10.7 ms | 178 MB / 177 MB |
| api, 256 | out of the box | 27.0 %; 41.4 ms | 197 MB / 205 MB |
| api, 256 | tuned, gen0 fixed at 8 MB | 19.6 %; 37.4 ms | 198 MB / 205 MB |
| ingest, 64 | out of the box | 16.4 %; 6.35 ms | 166 MB / 157 MB |
| ingest, 64 | tuned, gen0 fixed at 24 MB | 3.32 %; 5.83 ms | 188 MB / 178 MB |
| ingest, 256 | out of the box | 27.4 %; 18.5 ms | 174 MB / 164 MB |
| ingest, 256 | tuned, gen0 fixed at 16 MB | 8.94 %; 15.8 ms | 187 MB / 178 MB |
| fortunes, 64 | out of the box | 15.0 %; 2.68 ms | 160 MB / 155 MB |
| fortunes, 64 | tuned, gen0 fixed at 32 MB | 2.21 %; 2.57 ms | 187 MB / 181 MB |
| fortunes, 256 | out of the box | 34.1 %; 6.90 ms | 166 MB / 160 MB |
| fortunes, 256 | tuned, gen0 fixed at 48 MB | 2.87 %; 6.78 ms | 210 MB / 205 MB |

### Fixed load at 50 % and 75 %, workstation GC: latency from the scheduled send time

| shape, request rate | configuration | latency p50 / p99 median (min-max) / p99.9 / max | pause share; peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 6,990 req/s | out of the box | 0.63 / 2.24 (2.07-2.59) / 4.33 / 9.82 ms | 16.8 %; 180 MB / 168 MB |
| heavy, 6,990 req/s | tuned, gen0 fixed at 8 MB | 0.58 / 1.99 (1.94-2.08) / 3.01 / 5.71 ms | 9.85 %; 180 MB / 168 MB |
| heavy, 10,485 req/s | out of the box | 0.96 / 3.33 (3.29-207) / 6.99 / 21.8 ms | 28.1 %; 185 MB / 167 MB |
| heavy, 10,485 req/s | tuned, gen0 fixed at 8 MB | 0.71 / 3.11 (2.96-209) / 23.7 / 45.4 ms | 17.4 %; 183 MB / 171 MB |
| api, 6,863 req/s | out of the box | 0.81 / 3.02 (2.77-4.45) / 4.99 / 10.6 ms | 9.26 %; 194 MB / 200 MB |
| api, 6,863 req/s | tuned, gen0 fixed at 32 MB | 0.76 / 2.32 (2.09-16.2) / 4.14 / 9.47 ms | 1.33 %; 220 MB / 228 MB |
| api, 10,294 req/s | out of the box | 1.29 / 174 (157-683) / 217 / 238 ms | 15.9 %; 195 MB / 202 MB |
| api, 10,294 req/s | tuned, gen0 fixed at 8 MB | 1.00 / 4.10 (4.01-20.7) / 6.25 / 11.4 ms | 8.63 %; 198 MB / 205 MB |
| ingest, 15,001 req/s | out of the box | 0.72 / 4.86 (4.07-4.88) / 8.07 / 13.4 ms | 10.4 %; 174 MB / 165 MB |
| ingest, 15,001 req/s | tuned, gen0 fixed at 16 MB | 0.70 / 26.9 (4.45-31.9) / 48.5 / 70.7 ms | 2.85 %; 187 MB / 178 MB |
| ingest, 22,502 req/s | out of the box | 2.38 / 926 (362-1,402) / 964 / 980 ms | 20.5 %; 175 MB / 165 MB |
| ingest, 22,502 req/s | tuned, gen0 fixed at 24 MB | 1.07 / 7.60 (7.13-77.1) / 13.5 / 23.2 ms | 2.80 %; 195 MB / 186 MB |
| fortunes, 38,740 req/s | out of the box | 1.12 / 7.20 (6.73-43.6) / 9.93 / 19.4 ms | 13.6 %; 164 MB / 157 MB |
| fortunes, 38,740 req/s | tuned, gen0 fixed at 32 MB | 0.73 / 7.29 (7.07-7.59) / 10.1 / 24.8 ms | 1.83 %; 194 MB / 189 MB |
| fortunes, 58,110 req/s | out of the box | 6.60 / 841 (686-1,011) / 874 / 879 ms | 26.6 %; 164 MB / 159 MB |
| fortunes, 58,110 req/s | tuned, gen0 fixed at 32 MB | 30.8 / 916 (808-916) / 926 / 937 ms | 3.32 %; 194 MB / 185 MB |

### server GC

### Closed loop, server GC: throughput

| shape, in flight | configuration | req/s, median (min-max), n | req/s vs out of the box |
|---|---|--:|--:|
| heavy, 64 | out of the box | 23,146 req/s (22,718-24,829), n=3 | - |
| heavy, 64 | tuned, gen0 fixed at 48 MB | 25,146 req/s (24,819-25,693), n=3 | +8.6 % |
| heavy, 256 | out of the box | 23,438 req/s (22,449-24,060), n=3 | - |
| heavy, 256 | tuned, gen0 fixed at 64 MB | 25,338 req/s (25,227-26,451), n=3 | +8.1 % |
| api, 64 | out of the box | 16,317 req/s (15,886-16,476), n=4 | - |
| api, 64 | tuned, gen0 fixed at 48 MB | 17,259 req/s (17,225-17,646), n=4 | +5.8 % |
| api, 256 | out of the box | 16,350 req/s (15,693-16,559), n=4 | - |
| api, 256 | tuned, gen0 fixed at 64 MB | 17,432 req/s (17,271-17,664), n=4 | +6.6 % |
| ingest, 64 | out of the box | 30,748 req/s (28,648-31,598), n=4 | - |
| ingest, 64 | tuned, gen0 fixed at 48 MB | 31,675 req/s (31,533-32,596), n=4 | +3.0 % |
| ingest, 256 | out of the box | 35,461 req/s (34,284-36,581), n=4 | - |
| ingest, 256 | tuned, gen0 fixed at 48 MB | 35,636 req/s (33,620-37,550), n=4 | +0.5 % |
| fortunes, 64 | out of the box | 56,617 req/s (56,583-57,059), n=3 | - |
| fortunes, 64 | tuned, gen0 fixed at 24 MB | 69,716 req/s (67,213-70,632), n=3 | +23.1 % |
| fortunes, 256 | out of the box | 68,533 req/s (61,896-70,871), n=4 | - |
| fortunes, 256 | tuned, gen0 fixed at 32 MB | 76,078 req/s (74,379-78,771), n=4 | +11.0 % |

### Closed loop, server GC: pauses and memory

| shape, in flight | configuration | pause share of wall time; p99 latency | peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 64 | out of the box | 19.5 %; 9.37 ms | 223 MB / 217 MB |
| heavy, 64 | tuned, gen0 fixed at 48 MB | 14.8 %; 8.00 ms | 211 MB / 204 MB |
| heavy, 256 | out of the box | 21.0 %; 26.2 ms | 232 MB / 223 MB |
| heavy, 256 | tuned, gen0 fixed at 64 MB | 17.5 %; 21.8 ms | 230 MB / 224 MB |
| api, 64 | out of the box | 8.68 %; 10.2 ms | 211 MB / 209 MB |
| api, 64 | tuned, gen0 fixed at 48 MB | 3.48 %; 9.15 ms | 222 MB / 220 MB |
| api, 256 | out of the box | 13.0 %; 34.0 ms | 211 MB / 218 MB |
| api, 256 | tuned, gen0 fixed at 64 MB | 2.38 %; 31.9 ms | 291 MB / 296 MB |
| ingest, 64 | out of the box | 5.34 %; 6.35 ms | 212 MB / 202 MB |
| ingest, 64 | tuned, gen0 fixed at 48 MB | 1.90 %; 5.77 ms | 218 MB / 208 MB |
| ingest, 256 | out of the box | 7.10 %; 14.9 ms | 210 MB / 200 MB |
| ingest, 256 | tuned, gen0 fixed at 48 MB | 2.91 %; 15.6 ms | 217 MB / 207 MB |
| fortunes, 64 | out of the box | 26.1 %; 2.90 ms | 156 MB / 150 MB |
| fortunes, 64 | tuned, gen0 fixed at 24 MB | 3.09 %; 2.57 ms | 180 MB / 173 MB |
| fortunes, 256 | out of the box | 9.65 %; 8.16 ms | 182 MB / 174 MB |
| fortunes, 256 | tuned, gen0 fixed at 32 MB | 4.42 %; 6.86 ms | 193 MB / 185 MB |

### Fixed load at 50 % and 75 %, server GC: latency from the scheduled send time

| shape, request rate | configuration | latency p50 / p99 median (min-max) / p99.9 / max | pause share; peak RSS / peak committed |
|---|---|--:|--:|
| heavy, 11,997 req/s | out of the box | 0.67 / 59.3 (8.01-93.6) / 118 / 140 ms | 14.0 %; 230 MB / 215 MB |
| heavy, 11,997 req/s | tuned, gen0 fixed at 48 MB | 0.68 / 27.3 (4.42-2,280) / 54.9 / 81.4 ms | 8.17 %; 215 MB / 207 MB |
| heavy, 17,996 req/s | out of the box | 43.0 / 1,347 (83.1-4,773) / 1,382 / 1,396 ms | 23.5 %; 240 MB / 224 MB |
| heavy, 17,996 req/s | tuned, gen0 fixed at 32 MB | 1.73 / 238 (195-2,908) / 274 / 305 ms | 19.8 %; 194 MB / 187 MB |
| api, 8,246 req/s | out of the box | 0.83 / 5.60 (4.46-23.4) / 17.6 / 31.8 ms | 5.27 %; 214 MB / 218 MB |
| api, 8,246 req/s | tuned, gen0 fixed at 32 MB | 0.80 / 3.63 (3.03-9.32) / 6.66 / 14.9 ms | 2.40 %; 223 MB / 228 MB |
| api, 12,370 req/s | out of the box | 1.88 / 586 (103-1,717) / 633 / 651 ms | 10.4 %; 215 MB / 217 MB |
| api, 12,370 req/s | tuned, gen0 fixed at 48 MB | 1.20 / 6.47 (5.13-12.7) / 21.5 / 42.3 ms | 2.89 %; 241 MB / 250 MB |
| ingest, 16,927 req/s | out of the box | 0.70 / 26.6 (22.9-32.4) / 78.8 / 94.7 ms | 5.00 %; 191 MB / 180 MB |
| ingest, 16,927 req/s | tuned, gen0 fixed at 32 MB | 0.69 / 5.85 (5.17-6.54) / 11.4 / 22.2 ms | 1.53 %; 202 MB / 192 MB |
| ingest, 25,391 req/s | out of the box | 1.96 / 155 (105-472) / 214 / 225 ms | 8.98 %; 194 MB / 184 MB |
| ingest, 25,391 req/s | tuned, gen0 fixed at 32 MB | 1.40 / 23.3 (10.9-36.2) / 60.3 / 74.5 ms | 2.54 %; 202 MB / 192 MB |
| fortunes, 34,733 req/s | out of the box | 0.71 / 40.6 (8.28-58.6) / 75.4 / 90.2 ms | 5.64 %; 182 MB / 174 MB |
| fortunes, 34,733 req/s | tuned, gen0 fixed at 24 MB | 0.63 / 6.69 (6.13-14.8) / 11.0 / 21.8 ms | 2.31 %; 185 MB / 176 MB |
| fortunes, 52,100 req/s | out of the box | 5.40 / 576 (62.8-726) / 601 / 611 ms | 3.97 %; 220 MB / 213 MB |
| fortunes, 52,100 req/s | tuned, gen0 fixed at 32 MB | 2.78 / 277 (124-348) / 340 / 348 ms | 3.03 %; 195 MB / 188 MB |

The client kept the schedule on the fixed-load rows: its scheduler's wake-up lateness p99 has median 1.25 ms over 80 rows, largest 12.35 ms. The time from the due time to the send (p99) has median 1.49 ms and largest 1361.15 ms (wks-bgc fortunes l75): beyond the scheduler that is requests whose connection was still busy, i.e. queueing the latency must include.

Odd repetitions (req/s more than 5 % from the row's median; kept in the medians):
- svr-bgc-api-c64-on-fix-nobackoff-r1 (15,858 req/s against the row's median 17,542)
- svr-bgc-fortunes-c256-stock-r2 (61,896 req/s against the row's median 68,533)
- svr-bgc-fortunes-c64-on-fix-nobackoff-r1 (50,704 req/s against the row's median 65,679)
- svr-bgc-heavy-c256-stock-lim96-r0 (21,666 req/s against the row's median 20,626)
- svr-bgc-heavy-c64-stock-r2 (24,829 req/s against the row's median 23,146)
- svr-bgc-heavy-c64-stock-lim80-r2 (21,273 req/s against the row's median 20,012)
- svr-bgc-ingest-c256-tuned48-r0 (37,550 req/s against the row's median 35,636)
- svr-bgc-ingest-c256-tuned48-r1 (33,620 req/s against the row's median 35,636)
- svr-bgc-ingest-c64-stock-r0 (28,648 req/s against the row's median 30,748)
- wks-bgc-api-c256-tuned8-r1 (12,316 req/s against the row's median 14,495)
- wks-bgc-api-c64-on-fix-lim48-r2 (15,495 req/s against the row's median 17,429)
- wks-bgc-api-c64-tuned8-r1 (14,038 req/s against the row's median 15,101)
- wks-bgc-fortunes-c64-tuned32-r1 (61,157 req/s against the row's median 70,606)
- wks-bgc-heavy-c256-on-fix-nobackoff-lim48-r2 (34,388 req/s against the row's median 36,952)
- wks-bgc-heavy-c64-on-ref-lim32-r0 (31,633 req/s against the row's median 33,660)

## Inert path after the fix

The fixes worker added root `asp-fixsite-33e5d3b7fb4` (`@Commit 33e5d3b7fb4`) and measured the two
shapes whose `ArenaScope.Open` call site allocates below the 32 KB back-off threshold, fortunes
(11 KB per request) and ingest (21 KB), in both GC modes at 64 and 256 in flight, three repetitions,
out of the box and under the re-derived heap limits (24 `on-fixsite` and 24 `on-fixsite-lim` records).
The runtime reports `siteBackoff=present`; the dump's counters 100-104 show the site inert
(`sitesInert_102 = 1`, about 1.4-1.5 M inert enters, one probe enter per 1,024, and the number of
scopes actually opened equal to the probes). Eighteen `recheck-*` records (six rows, three
repetitions) re-measure earlier low-limit/stock rows. These are not campaign configurations, so they
are excluded from the tables (their row keys would otherwise merge with a campaign row) and are
included in the export `bench3-runs.json`, with their site counters.

## Summary

- Stock defaults are the comparison; every statement here is per row. At fixed load the repetition spread is large (p99 at 75 % spans up to 57x between repetitions), so the fixed-load tables show p99 as median (min-max).
- Closed loop, heavy: scopes +47…+61 % (server) and +150…+167 % (workstation); api +7…+8 % (server) and +27…+30 % (workstation); the fixes leave both unchanged (back-off on or off within noise).
- Closed loop, ingest/fortunes with the back-off off: ingest +3.1/-0.0 % (server), +8.9/+18.8 % (workstation); fortunes +16.0/+8.7 % (server), +6.9/-2.5 % (workstation). With the back-off (inert) they sit at stock: ingest -1.4/-5.6 % (server), -3.8/-2.9 % (workstation); fortunes -0.9/+0.8 % (server), -3.1/-1.9 % (workstation), with stock's pause share.
- Fixed load, p99 medians (active scopes vs stock) where scopes win: server heavy 2.3 vs 59.3 (l50) and 3.4 vs 1,347 (l75), api l75 7.9 vs 586, ingest l50 6.2 vs 26.6, fortunes 6.9 vs 40.6 (l50) and 175.8 vs 576 (l75); workstation heavy l75 2.1 vs 3.3, api l50 2.3 vs 3.0 and l75 3.8 vs 174, ingest l50 4.5 vs 4.9 and l75 7.9 vs 926.
- Fixed load, p99 medians where scopes lose: server api l50 27.4 vs 5.6 ms and ingest l75 325 vs 155 ms; workstation heavy l50 4.9 vs 2.2 ms, fortunes l50 8.0 vs 7.2 ms and l75 1,366 vs 841 ms.
- Heap limit (16-96 MB, stock's own peak): every configuration starts and runs with no campaign OOMs; heavy +67...+86 % (server) and +154...+177 % (workstation), api +15...+33 %; ingest/fortunes -0.5...+39.5 % with the back-off off (server fortunes l75 is 0.5 % below stock), and -6.7...+3.2 % when inert.
- Side comparison: stock with a hand-set fixed gen0 budget is in its own section above; none of these statements depends on it.
- Net: the back-off makes the two small shapes inert and stock-like (removing their scope gain) and leaves heavy/api unchanged; with it off the scopes win most rows but not all closed-loop rows (workstation fortunes c256 -2.5 %, server ingest c256 -0.0 %) or fixed-load p99 rows (server api l50 and ingest l75; workstation heavy l50 and fortunes l50/l75).

## Method notes and excluded records

- The stock closed-loop r0-r2 records of the first session (2026-12-13 16:34-16:59) lacked the
  driver's CPU-idle sample; they are kept under `invalid-no-idle-sample/` and were re-measured on
  2026-12-14 with the machine held alone and the full idle guard (the r3 fourth repetitions, which
  have the sample, were kept). Every stock closed-loop record now carries `cpu_idle_pct`. Stock
  medians moved -2.6...+4.7 % (the tables show the new ones); the fixed-load rates are the frozen
  50/75 % targets in `rates.json`, which predate this re-measure.
- The first session (2026-12-13 15:06-15:33) measured 17 records beside the fixes worker's build and
  tests; they are kept under `artifacts/arena/bench3/invalid-contended/` and none is used here.
- Under `GCHeapHardLimit` the server's own 144 MB of catalogues used to consume the limit; every
  `*-lim` record measured then (258 files) is kept under `invalid-limit-harness/` and all limited
  rows are re-measured. The limits were re-derived from `stock-base` rows (stock at a huge,
  non-binding limit, hence the same small catalogues): 16-96 MB from stock peak committed of
  11-88 MB, not the earlier 160-256 MB. Under a limit the catalogues are sized for the window
  (`instrCaps`), an out-of-memory in the GC sentinel's `GetGCMemoryInfo` is a missed sample instead
  of an abort, and the dump answers a compact form (`compact: true`).
- The open-loop sender sent every request as a GET with a body, so ingest at 50 %/75 % before
  commit `3add0291` was answered 405; those records (36 files) are kept under `invalid-ingest-get/`
  and re-measured.
- The heap-limited rows once lost their server statistics to an out-of-memory in the full dump; the
  nine records are kept under `invalid-dump-under-limit/` and re-measured.
- Odd repetitions (req/s more than 5 % from the row's median) are listed under the tables and are
  kept in the medians.
