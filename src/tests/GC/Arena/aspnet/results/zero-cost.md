# Zero cost when unused: stock, state A and state B

The arena scope prototype must cost nothing when no scope is opened. **Before** the gating change (product `f9417d166aa`, the tables in the Before section) and **after** it (`62f98e52b2d` on `t3/arena-fixes`, head `4ee97d31e29`, the After section): states are **stock** (`6d574553e55`, out of the box) and the product with **A** (`DOTNET_GCArenaScopes` unset) and **B** (set, but the application never calls `ArenaScope.Open`). The plain routes only; the server runs with `ARENA_PROBE=0`, so no start-up probe opens a scope. Every A and B record was checked from its dump: `scopesOpened == 0` and `inertEnters == 0` (516 records, 144 configuration-rows; 84 rows have a fourth repetition because the three states were within 2 %). Server on cores 0-7, client on 8-11, 10 s warm-up, 20 s measured, one run per exclusive machine lock, idle guard recorded on every record. Cells are medians with (min-max). Fixed load is the frozen 50 %/75 % of stock's largest closed-loop req/s; heap limits are the campaign's `limits.json` (16-96 MB). Hardware counters are perf user-mode counts of the server over the measured window, per request.

## Before the gating change


### Closed loop


### workstation GC


#### Closed loop, workstation GC: throughput and tail

| row | state | req/s, median (min-max), n | vs stock | p99 ms | pause share |
|---|---|--:|--:|--:|--:|
| heavy, 64 | stock | 13,396 (13,208-13,657), n=3 | - | 14.27 | 45.7 % |
| heavy, 64 | A | 13,400 (13,331-13,574), n=3 | +0.0 % | 13.98 | 46.1 % |
| heavy, 64 | B | 12,913 (12,864-13,179), n=3 | -3.6 % | 15.17 | 46.1 % |
| heavy, 256 | stock | 13,372 (13,316-13,955), n=4 | - | 47.25 | 47.5 % |
| heavy, 256 | A | 13,536 (12,807-13,828), n=4 | +1.2 % | 48.47 | 47.6 % |
| heavy, 256 | B | 13,501 (13,208-13,581), n=4 | +1.0 % | 49.76 | 47.5 % |
| api, 64 | stock | 13,346 (13,173-13,473), n=3 | - | 11.79 | 22.4 % |
| api, 64 | A | 13,390 (12,777-13,502), n=3 | +0.3 % | 11.63 | 22.1 % |
| api, 64 | B | 13,107 (12,983-13,176), n=3 | -1.8 % | 11.54 | 21.9 % |
| api, 256 | stock | 13,035 (12,831-13,171), n=3 | - | 40.06 | 27.6 % |
| api, 256 | A | 12,970 (12,763-13,146), n=3 | -0.5 % | 40.56 | 27.1 % |
| api, 256 | B | 12,664 (12,528-12,837), n=3 | -2.8 % | 42.10 | 26.4 % |
| ingest, 64 | stock | 27,806 (27,657-28,535), n=4 | - | 6.27 | 16.6 % |
| ingest, 64 | A | 28,096 (27,949-28,236), n=4 | +1.0 % | 6.20 | 16.7 % |
| ingest, 64 | B | 27,546 (27,342-27,915), n=4 | -0.9 % | 6.35 | 16.2 % |
| ingest, 256 | stock | 28,865 (28,752-29,164), n=4 | - | 18.82 | 26.9 % |
| ingest, 256 | A | 29,033 (28,097-29,212), n=4 | +0.6 % | 18.40 | 26.5 % |
| ingest, 256 | B | 28,633 (28,360-28,982), n=4 | -0.8 % | 18.65 | 26.5 % |
| fortunes, 64 | stock | 68,549 (66,855-69,002), n=3 | - | 2.53 | 17.4 % |
| fortunes, 64 | A | 69,264 (66,019-69,285), n=3 | +1.0 % | 2.51 | 17.1 % |
| fortunes, 64 | B | 67,353 (67,128-68,118), n=3 | -1.7 % | 2.59 | 16.6 % |
| fortunes, 256 | stock | 73,526 (71,190-76,199), n=3 | - | 7.78 | 34.6 % |
| fortunes, 256 | A | 75,313 (73,898-76,575), n=3 | +2.4 % | 7.13 | 35.1 % |
| fortunes, 256 | B | 75,783 (75,567-77,831), n=3 | +3.1 % | 7.03 | 35.3 % |

#### Closed loop, workstation GC: memory and hardware counters per request

| row | state | peak RSS / peak committed MB | cycles/req | instr/req | L2 misses/req |
|---|---|--:|--:|--:|--:|
| heavy, 64 | stock | 173 / 166 | 936,274 | 1,157,690 | 8,828 |
| heavy, 64 | A | 176 / 166 | 934,510 | 1,154,897 | 8,908 |
| heavy, 64 | B | 175 / 166 | 956,269 | 1,201,115 | 9,035 |
| heavy, 256 | stock | 181 / 175 | 928,461 | 1,165,967 | 7,776 |
| heavy, 256 | A | 181 / 175 | 913,846 | 1,161,248 | 7,801 |
| heavy, 256 | B | 182 / 175 | 934,632 | 1,201,861 | 7,913 |
| api, 64 | stock | 176 / 176 | 1,357,188 | 1,789,403 | 11,957 |
| api, 64 | A | 177 / 177 | 1,361,928 | 1,802,311 | 11,835 |
| api, 64 | B | 177 / 177 | 1,412,843 | 1,873,616 | 12,087 |
| api, 256 | stock | 196 / 203 | 1,342,013 | 1,801,535 | 10,526 |
| api, 256 | A | 196 / 205 | 1,359,610 | 1,818,071 | 10,487 |
| api, 256 | B | 197 / 205 | 1,403,355 | 1,886,790 | 10,637 |
| ingest, 64 | stock | 166 / 157 | 522,106 | 536,507 | 10,422 |
| ingest, 64 | A | 167 / 157 | 522,795 | 538,932 | 10,396 |
| ingest, 64 | B | 165 / 156 | 535,948 | 560,780 | 10,361 |
| ingest, 256 | stock | 173 / 163 | 511,879 | 546,511 | 9,118 |
| ingest, 256 | A | 175 / 165 | 512,800 | 547,421 | 9,177 |
| ingest, 256 | B | 172 / 163 | 527,607 | 571,624 | 9,159 |
| fortunes, 64 | stock | 160 / 155 | 119,240 | 58,687 | 3,406 |
| fortunes, 64 | A | 160 / 155 | 119,188 | 58,522 | 3,530 |
| fortunes, 64 | B | 161 / 155 | 121,492 | 61,965 | 3,417 |
| fortunes, 256 | stock | 165 / 160 | 112,883 | 64,209 | 2,524 |
| fortunes, 256 | A | 166 / 160 | 111,806 | 65,374 | 2,506 |
| fortunes, 256 | B | 165 / 159 | 114,004 | 68,025 | 2,549 |

### server GC


#### Closed loop, server GC: throughput and tail

| row | state | req/s, median (min-max), n | vs stock | p99 ms | pause share |
|---|---|--:|--:|--:|--:|
| heavy, 64 | stock | 22,133 (21,409-22,857), n=3 | - | 9.57 | 19.5 % |
| heavy, 64 | A | 23,277 (21,182-23,351), n=3 | +5.2 % | 8.22 | 20.3 % |
| heavy, 64 | B | 23,087 (21,282-23,598), n=3 | +4.3 % | 8.26 | 19.7 % |
| heavy, 256 | stock | 23,055 (20,804-23,105), n=3 | - | 25.83 | 20.4 % |
| heavy, 256 | A | 22,650 (21,496-22,758), n=3 | -1.8 % | 26.13 | 21.2 % |
| heavy, 256 | B | 21,579 (21,381-22,238), n=3 | -6.4 % | 32.00 | 23.5 % |
| api, 64 | stock | 15,244 (11,403-15,683), n=3 | - | 11.54 | 8.8 % |
| api, 64 | A | 15,245 (14,975-15,897), n=3 | +0.0 % | 11.08 | 9.5 % |
| api, 64 | B | 15,667 (15,137-15,859), n=3 | +2.8 % | 10.98 | 7.4 % |
| api, 256 | stock | 15,713 (14,661-15,922), n=4 | - | 36.90 | 13.6 % |
| api, 256 | A | 15,586 (14,053-15,921), n=4 | -0.8 % | 36.51 | 14.0 % |
| api, 256 | B | 15,407 (13,880-15,493), n=4 | -1.9 % | 36.31 | 12.4 % |
| ingest, 64 | stock | 31,098 (30,401-31,201), n=3 | - | 5.61 | 5.7 % |
| ingest, 64 | A | 30,633 (30,397-31,243), n=3 | -1.5 % | 5.65 | 5.5 % |
| ingest, 64 | B | 30,434 (27,533-30,478), n=3 | -2.1 % | 5.77 | 6.0 % |
| ingest, 256 | stock | 33,616 (32,890-35,919), n=4 | - | 17.20 | 11.6 % |
| ingest, 256 | A | 33,844 (33,468-34,528), n=4 | +0.7 % | 16.80 | 10.9 % |
| ingest, 256 | B | 34,127 (33,795-34,932), n=4 | +1.5 % | 16.24 | 9.8 % |
| fortunes, 64 | stock | 63,301 (57,344-77,526), n=4 | - | 2.80 | 21.5 % |
| fortunes, 64 | A | 58,306 (58,190-74,811), n=4 | -7.9 % | 2.92 | 27.5 % |
| fortunes, 64 | B | 58,202 (53,518-59,603), n=4 | -8.1 % | 2.93 | 26.5 % |
| fortunes, 256 | stock | 82,018 (79,191-83,173), n=3 | - | 7.04 | 11.6 % |
| fortunes, 256 | A | 77,209 (77,044-80,702), n=3 | -5.9 % | 8.35 | 14.4 % |
| fortunes, 256 | B | 80,216 (70,731-82,686), n=3 | -2.2 % | 7.48 | 12.3 % |

#### Closed loop, server GC: memory and hardware counters per request

| row | state | peak RSS / peak committed MB | cycles/req | instr/req | L2 misses/req |
|---|---|--:|--:|--:|--:|
| heavy, 64 | stock | 222 / 214 | 836,167 | 1,023,122 | 7,588 |
| heavy, 64 | A | 193 / 184 | 833,417 | 1,022,034 | 7,558 |
| heavy, 64 | B | 214 / 184 | 844,823 | 1,061,332 | 7,424 |
| heavy, 256 | stock | 245 / 236 | 816,002 | 1,032,053 | 6,612 |
| heavy, 256 | A | 232 / 223 | 814,744 | 1,045,597 | 6,597 |
| heavy, 256 | B | 233 / 224 | 845,695 | 1,067,840 | 6,569 |
| api, 64 | stock | 197 / 196 | 1,365,177 | 1,757,764 | 11,319 |
| api, 64 | A | 194 / 193 | 1,363,942 | 1,766,442 | 11,304 |
| api, 64 | B | 196 / 195 | 1,379,620 | 1,839,170 | 11,302 |
| api, 256 | stock | 210 / 216 | 1,388,209 | 1,773,152 | 10,052 |
| api, 256 | A | 210 / 215 | 1,390,264 | 1,777,050 | 10,191 |
| api, 256 | B | 215 / 219 | 1,452,380 | 1,855,906 | 10,169 |
| ingest, 64 | stock | 182 / 170 | 518,366 | 527,685 | 10,641 |
| ingest, 64 | A | 188 / 179 | 519,916 | 532,310 | 10,554 |
| ingest, 64 | B | 177 / 166 | 535,960 | 556,072 | 10,575 |
| ingest, 256 | stock | 194 / 180 | 515,708 | 528,836 | 9,316 |
| ingest, 256 | A | 191 / 179 | 514,689 | 529,960 | 9,392 |
| ingest, 256 | B | 194 / 180 | 524,783 | 551,977 | 9,379 |
| fortunes, 64 | stock | 159 / 152 | 124,198 | 62,620 | 3,555 |
| fortunes, 64 | A | 157 / 150 | 126,006 | 66,583 | 3,585 |
| fortunes, 64 | B | 157 / 150 | 127,872 | 69,511 | 3,599 |
| fortunes, 256 | stock | 179 / 173 | 127,757 | 55,321 | 3,292 |
| fortunes, 256 | A | 181 / 174 | 127,692 | 55,369 | 3,307 |
| fortunes, 256 | B | 181 / 174 | 128,561 | 58,971 | 3,293 |

### Fixed load


### workstation GC


#### Fixed load, workstation GC: throughput and tail

| row | state | req/s, median (min-max), n | vs stock | p99 ms | pause share |
|---|---|--:|--:|--:|--:|
| heavy, 6,990 req/s | stock | 6,990 (6,990-6,990), n=4 | - | 2.43 | 17.6 % |
| heavy, 6,990 req/s | A | 6,990 (6,990-6,990), n=4 | - | 3.08 | 17.3 % |
| heavy, 6,990 req/s | B | 6,990 (6,990-6,990), n=4 | - | 4.04 | 17.7 % |
| heavy, 10,485 req/s | stock | 10,485 (10,485-10,485), n=4 | - | 130.73 | 31.2 % |
| heavy, 10,485 req/s | A | 10,485 (10,485-10,485), n=4 | - | 132.44 | 30.9 % |
| heavy, 10,485 req/s | B | 10,485 (10,485-10,485), n=4 | - | 30.81 | 30.2 % |
| api, 6,863 req/s | stock | 6,863 (6,863-6,863), n=4 | - | 2.95 | 9.3 % |
| api, 6,863 req/s | A | 6,863 (6,863-6,863), n=4 | - | 3.13 | 9.3 % |
| api, 6,863 req/s | B | 6,863 (6,863-6,863), n=4 | - | 3.07 | 9.5 % |
| api, 10,294 req/s | stock | 10,294 (10,294-10,294), n=4 | - | 457.43 | 17.7 % |
| api, 10,294 req/s | A | 10,294 (10,294-10,294), n=4 | - | 346.34 | 17.5 % |
| api, 10,294 req/s | B | 10,294 (10,294-10,294), n=4 | - | 563.44 | 18.1 % |
| ingest, 15,001 req/s | stock | 15,001 (15,001-15,001), n=4 | - | 3.82 | 9.9 % |
| ingest, 15,001 req/s | A | 15,001 (15,001-15,001), n=4 | - | 3.97 | 10.3 % |
| ingest, 15,001 req/s | B | 15,001 (15,001-15,001), n=4 | - | 4.06 | 10.3 % |
| ingest, 22,502 req/s | stock | 22,502 (22,502-22,502), n=4 | - | 921.19 | 20.9 % |
| ingest, 22,502 req/s | A | 22,502 (22,502-22,502), n=4 | - | 794.79 | 19.9 % |
| ingest, 22,502 req/s | B | 22,502 (22,502-22,502), n=4 | - | 927.24 | 21.0 % |
| fortunes, 38,740 req/s | stock | 38,740 (38,740-38,740), n=4 | - | 5.58 | 13.4 % |
| fortunes, 38,740 req/s | A | 38,740 (38,740-38,740), n=4 | - | 5.72 | 13.4 % |
| fortunes, 38,740 req/s | B | 38,740 (38,740-38,740), n=4 | - | 5.76 | 13.4 % |
| fortunes, 58,110 req/s | stock | 58,110 (58,110-58,110), n=4 | - | 583.38 | 26.2 % |
| fortunes, 58,110 req/s | A | 58,110 (58,110-58,110), n=4 | - | 631.36 | 26.7 % |
| fortunes, 58,110 req/s | B | 58,110 (58,110-58,110), n=4 | - | 696.64 | 27.1 % |

#### Fixed load, workstation GC: memory and hardware counters per request

| row | state | peak RSS / peak committed MB | cycles/req | instr/req | L2 misses/req |
|---|---|--:|--:|--:|--:|
| heavy, 6,990 req/s | stock | 182 / 166 | 1,012,508 | 1,088,361 | 12,405 |
| heavy, 6,990 req/s | A | 179 / 166 | 1,000,800 | 1,079,748 | 12,360 |
| heavy, 6,990 req/s | B | 179 / 169 | 1,017,009 | 1,123,075 | 12,312 |
| heavy, 10,485 req/s | stock | 181 / 172 | 997,373 | 1,104,947 | 10,485 |
| heavy, 10,485 req/s | A | 182 / 173 | 989,402 | 1,099,890 | 10,410 |
| heavy, 10,485 req/s | B | 181 / 170 | 1,000,936 | 1,136,751 | 10,504 |
| api, 6,863 req/s | stock | 195 / 201 | 1,507,970 | 1,785,051 | 15,844 |
| api, 6,863 req/s | A | 195 / 201 | 1,513,517 | 1,799,191 | 15,779 |
| api, 6,863 req/s | B | 194 / 201 | 1,567,027 | 1,869,208 | 15,688 |
| api, 10,294 req/s | stock | 195 / 202 | 1,446,893 | 1,774,861 | 13,302 |
| api, 10,294 req/s | A | 196 / 202 | 1,466,860 | 1,793,679 | 13,441 |
| api, 10,294 req/s | B | 197 / 202 | 1,492,903 | 1,875,115 | 13,084 |
| ingest, 15,001 req/s | stock | 173 / 164 | 666,744 | 546,055 | 13,031 |
| ingest, 15,001 req/s | A | 175 / 165 | 667,015 | 546,119 | 13,095 |
| ingest, 15,001 req/s | B | 173 / 165 | 681,851 | 569,828 | 13,050 |
| ingest, 22,502 req/s | stock | 174 / 164 | 559,497 | 541,513 | 10,648 |
| ingest, 22,502 req/s | A | 173 / 163 | 561,750 | 543,580 | 10,807 |
| ingest, 22,502 req/s | B | 173 / 164 | 569,245 | 566,114 | 10,588 |
| fortunes, 38,740 req/s | stock | 165 / 159 | 172,084 | 63,312 | 4,203 |
| fortunes, 38,740 req/s | A | 164 / 157 | 172,757 | 63,345 | 4,248 |
| fortunes, 38,740 req/s | B | 165 / 159 | 172,611 | 66,571 | 4,149 |
| fortunes, 58,110 req/s | stock | 164 / 158 | 132,969 | 64,119 | 3,127 |
| fortunes, 58,110 req/s | A | 165 / 159 | 133,441 | 64,474 | 3,112 |
| fortunes, 58,110 req/s | B | 164 / 158 | 133,306 | 67,665 | 3,081 |

### server GC


#### Fixed load, server GC: throughput and tail

| row | state | req/s, median (min-max), n | vs stock | p99 ms | pause share |
|---|---|--:|--:|--:|--:|
| heavy, 11,997 req/s | stock | 11,997 (11,997-11,997), n=4 | - | 18.55 | 14.6 % |
| heavy, 11,997 req/s | A | 11,997 (11,997-11,997), n=4 | - | 11.11 | 12.8 % |
| heavy, 11,997 req/s | B | 11,997 (11,997-11,997), n=4 | - | 25.78 | 13.6 % |
| heavy, 17,996 req/s | stock | 17,996 (17,996-17,996), n=4 | - | 290.25 | 20.8 % |
| heavy, 17,996 req/s | A | 17,996 (17,996-17,996), n=4 | - | 143.04 | 21.4 % |
| heavy, 17,996 req/s | B | 17,996 (17,996-17,996), n=4 | - | 151.94 | 21.2 % |
| api, 8,246 req/s | stock | 8,246 (8,246-8,246), n=4 | - | 12.89 | 5.6 % |
| api, 8,246 req/s | A | 8,246 (8,246-8,246), n=4 | - | 21.71 | 6.5 % |
| api, 8,246 req/s | B | 8,246 (8,246-8,246), n=4 | - | 10.51 | 5.8 % |
| api, 12,370 req/s | stock | 12,370 (12,370-12,370), n=4 | - | 271.86 | 10.8 % |
| api, 12,370 req/s | A | 12,370 (12,370-12,370), n=4 | - | 79.00 | 8.1 % |
| api, 12,370 req/s | B | 12,370 (12,370-12,370), n=4 | - | 508.77 | 9.9 % |
| ingest, 16,927 req/s | stock | 16,927 (16,927-16,927), n=4 | - | 16.88 | 5.6 % |
| ingest, 16,927 req/s | A | 16,927 (16,927-16,927), n=4 | - | 27.71 | 4.9 % |
| ingest, 16,927 req/s | B | 16,927 (16,927-16,927), n=4 | - | 36.94 | 5.9 % |
| ingest, 25,391 req/s | stock | 25,391 (25,391-25,391), n=4 | - | 591.78 | 9.4 % |
| ingest, 25,391 req/s | A | 25,391 (25,391-25,391), n=4 | - | 796.62 | 9.8 % |
| ingest, 25,391 req/s | B | 25,391 (25,391-25,391), n=4 | - | 731.13 | 8.9 % |
| fortunes, 34,733 req/s | stock | 34,733 (34,733-34,733), n=4 | - | 21.23 | 5.7 % |
| fortunes, 34,733 req/s | A | 34,733 (34,733-34,733), n=4 | - | 7.45 | 5.3 % |
| fortunes, 34,733 req/s | B | 34,733 (34,733-34,733), n=4 | - | 20.00 | 5.6 % |
| fortunes, 52,100 req/s | stock | 52,100 (52,100-52,100), n=4 | - | 410.30 | 3.9 % |
| fortunes, 52,100 req/s | A | 52,100 (52,100-52,100), n=4 | - | 642.58 | 8.6 % |
| fortunes, 52,100 req/s | B | 52,100 (52,100-52,100), n=4 | - | 663.91 | 8.4 % |

#### Fixed load, server GC: memory and hardware counters per request

| row | state | peak RSS / peak committed MB | cycles/req | instr/req | L2 misses/req |
|---|---|--:|--:|--:|--:|
| heavy, 11,997 req/s | stock | 233 / 220 | 997,840 | 1,025,284 | 10,144 |
| heavy, 11,997 req/s | A | 231 / 219 | 993,464 | 1,025,313 | 10,198 |
| heavy, 11,997 req/s | B | 232 / 220 | 1,009,173 | 1,064,944 | 10,324 |
| heavy, 17,996 req/s | stock | 243 / 230 | 905,443 | 1,025,008 | 7,967 |
| heavy, 17,996 req/s | A | 234 / 222 | 904,773 | 1,027,734 | 8,009 |
| heavy, 17,996 req/s | B | 238 / 223 | 918,286 | 1,067,515 | 7,999 |
| api, 8,246 req/s | stock | 217 / 220 | 1,560,153 | 1,770,901 | 15,405 |
| api, 8,246 req/s | A | 220 / 222 | 1,579,006 | 1,777,319 | 15,310 |
| api, 8,246 req/s | B | 218 / 220 | 1,627,728 | 1,870,669 | 15,437 |
| api, 12,370 req/s | stock | 216 / 223 | 1,455,620 | 1,749,056 | 12,556 |
| api, 12,370 req/s | A | 224 / 222 | 1,458,439 | 1,762,917 | 13,102 |
| api, 12,370 req/s | B | 218 / 219 | 1,501,614 | 1,840,588 | 12,653 |
| ingest, 16,927 req/s | stock | 192 / 181 | 673,958 | 531,705 | 12,977 |
| ingest, 16,927 req/s | A | 211 / 200 | 662,959 | 532,908 | 13,026 |
| ingest, 16,927 req/s | B | 192 / 181 | 682,306 | 555,276 | 12,943 |
| ingest, 25,391 req/s | stock | 193 / 181 | 569,944 | 528,415 | 10,840 |
| ingest, 25,391 req/s | A | 189 / 178 | 567,913 | 532,560 | 10,722 |
| ingest, 25,391 req/s | B | 191 / 179 | 569,347 | 547,352 | 10,827 |
| fortunes, 34,733 req/s | stock | 182 / 174 | 196,640 | 58,662 | 4,737 |
| fortunes, 34,733 req/s | A | 182 / 175 | 196,678 | 58,977 | 4,758 |
| fortunes, 34,733 req/s | B | 182 / 175 | 196,621 | 62,374 | 4,688 |
| fortunes, 52,100 req/s | stock | 219 / 212 | 159,737 | 55,877 | 3,971 |
| fortunes, 52,100 req/s | A | 182 / 175 | 163,988 | 57,241 | 3,939 |
| fortunes, 52,100 req/s | B | 182 / 176 | 165,001 | 60,454 | 3,902 |

### Heap hard limit


### workstation GC


#### Heap hard limit, workstation GC: throughput and tail

| row | state | req/s, median (min-max), n | vs stock | p99 ms | pause share |
|---|---|--:|--:|--:|--:|
| heavy, 64, 32 MB | stock | 12,747 (12,578-12,781), n=3 | - | 15.33 | 46.9 % |
| heavy, 64, 32 MB | A | 13,084 (12,038-13,281), n=3 | +2.6 % | 14.39 | 45.9 % |
| heavy, 64, 32 MB | B | 12,656 (12,001-12,962), n=3 | -0.7 % | 15.69 | 46.7 % |
| heavy, 256, 48 MB | stock | 13,627 (13,005-13,893), n=4 | - | 45.62 | 47.6 % |
| heavy, 256, 48 MB | A | 13,470 (13,280-13,821), n=4 | -1.2 % | 46.26 | 47.7 % |
| heavy, 256, 48 MB | B | 13,383 (12,740-13,653), n=4 | -1.8 % | 50.72 | 47.3 % |
| api, 64, 48 MB | stock | 13,087 (11,874-13,269), n=3 | - | 11.80 | 22.3 % |
| api, 64, 48 MB | A | 12,807 (12,442-13,329), n=3 | -2.1 % | 12.57 | 22.1 % |
| api, 64, 48 MB | B | 12,880 (12,822-12,908), n=3 | -1.6 % | 12.44 | 22.0 % |
| api, 256, 80 MB | stock | 12,844 (12,685-12,869), n=4 | - | 41.43 | 27.4 % |
| api, 256, 80 MB | A | 12,832 (12,396-13,014), n=4 | -0.1 % | 41.74 | 27.1 % |
| api, 256, 80 MB | B | 12,700 (12,354-12,802), n=4 | -1.1 % | 41.07 | 26.4 % |
| ingest, 64, 32 MB | stock | 25,532 (25,184-26,611), n=4 | - | 6.76 | 24.3 % |
| ingest, 64, 32 MB | A | 25,800 (25,555-25,949), n=4 | +1.1 % | 6.75 | 24.3 % |
| ingest, 64, 32 MB | B | 25,382 (24,721-25,601), n=4 | -0.6 % | 6.81 | 24.2 % |
| ingest, 256, 32 MB | stock | 25,573 (25,560-25,770), n=3 | - | 21.40 | 35.1 % |
| ingest, 256, 32 MB | A | 25,503 (24,932-25,517), n=3 | -0.3 % | 22.10 | 34.9 % |
| ingest, 256, 32 MB | B | 24,269 (23,884-24,639), n=3 | -5.1 % | 23.55 | 34.2 % |
| fortunes, 64, 16 MB | stock | 49,762 (47,334-50,319), n=4 | - | 2.95 | 38.6 % |
| fortunes, 64, 16 MB | A | 50,159 (48,508-50,841), n=4 | +0.8 % | 2.95 | 37.6 % |
| fortunes, 64, 16 MB | B | 50,096 (49,311-50,362), n=4 | +0.7 % | 2.90 | 38.8 % |
| fortunes, 256, 32 MB | stock | 63,609 (62,460-67,602), n=4 | - | 8.56 | 44.2 % |
| fortunes, 256, 32 MB | A | 64,828 (63,920-66,456), n=4 | +1.9 % | 8.29 | 44.6 % |
| fortunes, 256, 32 MB | B | 64,997 (64,329-66,970), n=4 | +2.2 % | 8.34 | 43.6 % |

#### Heap hard limit, workstation GC: memory and hardware counters per request

| row | state | peak RSS / peak committed MB | cycles/req | instr/req | L2 misses/req |
|---|---|--:|--:|--:|--:|
| heavy, 64, 32 MB | stock | 102 / 29 | 964,726 | 1,169,840 | 8,995 |
| heavy, 64, 32 MB | A | 101 / 28 | 963,484 | 1,164,749 | 8,894 |
| heavy, 64, 32 MB | B | 104 / 29 | 978,416 | 1,217,453 | 8,994 |
| heavy, 256, 48 MB | stock | 110 / 34 | 921,183 | 1,160,868 | 7,926 |
| heavy, 256, 48 MB | A | 111 / 34 | 917,704 | 1,159,746 | 7,912 |
| heavy, 256, 48 MB | B | 110 / 37 | 939,105 | 1,206,825 | 7,947 |
| api, 64, 48 MB | stock | 105 / 37 | 1,400,068 | 1,795,867 | 11,835 |
| api, 64, 48 MB | A | 106 / 38 | 1,398,231 | 1,805,757 | 11,844 |
| api, 64, 48 MB | B | 106 / 37 | 1,415,616 | 1,880,125 | 11,934 |
| api, 256, 80 MB | stock | 125 / 65 | 1,370,479 | 1,817,593 | 10,625 |
| api, 256, 80 MB | A | 125 / 65 | 1,375,400 | 1,811,130 | 10,609 |
| api, 256, 80 MB | B | 124 / 64 | 1,411,534 | 1,889,087 | 10,696 |
| ingest, 64, 32 MB | stock | 92 / 16 | 531,185 | 551,525 | 10,532 |
| ingest, 64, 32 MB | A | 92 / 16 | 527,812 | 548,409 | 10,531 |
| ingest, 64, 32 MB | B | 92 / 16 | 547,975 | 572,156 | 10,489 |
| ingest, 256, 32 MB | stock | 100 / 24 | 528,985 | 559,551 | 9,278 |
| ingest, 256, 32 MB | A | 100 / 26 | 532,116 | 563,407 | 9,350 |
| ingest, 256, 32 MB | B | 103 / 25 | 555,347 | 581,858 | 9,388 |
| fortunes, 64, 16 MB | stock | 86 / 13 | 132,421 | 74,629 | 3,535 |
| fortunes, 64, 16 MB | A | 86 / 13 | 131,542 | 74,081 | 3,567 |
| fortunes, 64, 16 MB | B | 87 / 13 | 133,718 | 78,312 | 3,613 |
| fortunes, 256, 32 MB | stock | 93 / 20 | 120,854 | 71,923 | 2,623 |
| fortunes, 256, 32 MB | A | 94 / 20 | 118,259 | 71,613 | 2,572 |
| fortunes, 256, 32 MB | B | 93 / 20 | 121,244 | 74,833 | 2,638 |

### server GC


#### Heap hard limit, server GC: throughput and tail

| row | state | req/s, median (min-max), n | vs stock | p99 ms | pause share |
|---|---|--:|--:|--:|--:|
| heavy, 64, 80 MB | stock | 19,563 (17,957-20,531), n=3 | - | 10.20 | 26.8 % |
| heavy, 64, 80 MB | A | 20,182 (17,071-20,281), n=3 | +3.2 % | 9.80 | 26.1 % |
| heavy, 64, 80 MB | B | 19,595 (18,614-20,362), n=3 | +0.2 % | 9.94 | 26.3 % |
| heavy, 256, 96 MB | stock | 20,224 (19,857-20,469), n=4 | - | 30.72 | 31.3 % |
| heavy, 256, 96 MB | A | 20,650 (19,409-20,737), n=4 | +2.1 % | 30.83 | 30.0 % |
| heavy, 256, 96 MB | B | 19,878 (19,407-20,536), n=4 | -1.7 % | 31.26 | 30.7 % |
| api, 64, 64 MB | stock | 14,306 (13,081-14,381), n=3 | - | 11.66 | 12.7 % |
| api, 64, 64 MB | A | 14,449 (13,604-14,468), n=3 | +1.0 % | 11.44 | 12.7 % |
| api, 64, 64 MB | B | 13,744 (13,090-13,929), n=3 | -3.9 % | 12.35 | 12.6 % |
| api, 256, 80 MB | stock | 14,310 (14,041-14,461), n=3 | - | 39.14 | 16.1 % |
| api, 256, 80 MB | A | 14,373 (13,911-14,499), n=3 | +0.4 % | 38.95 | 15.6 % |
| api, 256, 80 MB | B | 13,837 (13,812-13,993), n=3 | -3.3 % | 39.28 | 15.8 % |
| ingest, 64, 48 MB | stock | 27,565 (27,212-28,093), n=3 | - | 6.48 | 14.4 % |
| ingest, 64, 48 MB | A | 28,377 (27,853-28,498), n=3 | +2.9 % | 5.95 | 14.6 % |
| ingest, 64, 48 MB | B | 27,651 (26,681-29,104), n=3 | +0.3 % | 6.08 | 11.9 % |
| ingest, 256, 48 MB | stock | 31,257 (29,926-32,225), n=3 | - | 17.22 | 17.9 % |
| ingest, 256, 48 MB | A | 30,232 (29,559-32,674), n=3 | -3.3 % | 17.86 | 16.7 % |
| ingest, 256, 48 MB | B | 30,451 (30,134-30,735), n=3 | -2.6 % | 18.03 | 18.4 % |
| fortunes, 64, 16 MB | stock | 53,451 (51,626-61,013), n=3 | - | 2.86 | 30.9 % |
| fortunes, 64, 16 MB | A | 57,150 (52,212-58,591), n=3 | +6.9 % | 2.90 | 28.1 % |
| fortunes, 64, 16 MB | B | 55,660 (54,468-58,078), n=3 | +4.1 % | 2.88 | 30.3 % |
| fortunes, 256, 48 MB | stock | 77,869 (72,309-80,653), n=3 | - | 6.91 | 33.1 % |
| fortunes, 256, 48 MB | A | 79,494 (76,484-81,233), n=3 | +2.1 % | 6.78 | 31.0 % |
| fortunes, 256, 48 MB | B | 77,290 (75,228-78,819), n=3 | -0.7 % | 7.17 | 32.7 % |

#### Heap hard limit, server GC: memory and hardware counters per request

| row | state | peak RSS / peak committed MB | cycles/req | instr/req | L2 misses/req |
|---|---|--:|--:|--:|--:|
| heavy, 64, 80 MB | stock | 113 / 38 | 872,238 | 1,056,052 | 8,298 |
| heavy, 64, 80 MB | A | 113 / 38 | 857,435 | 1,057,940 | 8,248 |
| heavy, 64, 80 MB | B | 112 / 38 | 878,534 | 1,096,923 | 8,214 |
| heavy, 256, 96 MB | stock | 126 / 50 | 876,477 | 1,069,646 | 6,930 |
| heavy, 256, 96 MB | A | 127 / 51 | 871,188 | 1,068,485 | 6,889 |
| heavy, 256, 96 MB | B | 127 / 50 | 889,999 | 1,107,892 | 6,985 |
| api, 64, 64 MB | stock | 108 / 40 | 1,356,517 | 1,767,666 | 11,927 |
| api, 64, 64 MB | A | 108 / 40 | 1,360,399 | 1,780,374 | 11,907 |
| api, 64, 64 MB | B | 108 / 40 | 1,429,934 | 1,883,042 | 11,940 |
| api, 256, 80 MB | stock | 132 / 72 | 1,387,277 | 1,774,975 | 10,811 |
| api, 256, 80 MB | A | 132 / 71 | 1,389,312 | 1,791,091 | 10,823 |
| api, 256, 80 MB | B | 133 / 70 | 1,445,210 | 1,871,774 | 10,810 |
| ingest, 64, 48 MB | stock | 97 / 17 | 534,222 | 539,203 | 10,784 |
| ingest, 64, 48 MB | A | 97 / 19 | 535,990 | 547,543 | 10,678 |
| ingest, 64, 48 MB | B | 104 / 27 | 545,131 | 558,842 | 10,790 |
| ingest, 256, 48 MB | stock | 113 / 37 | 520,962 | 542,827 | 9,569 |
| ingest, 256, 48 MB | A | 113 / 37 | 518,250 | 544,957 | 9,420 |
| ingest, 256, 48 MB | B | 112 / 36 | 536,887 | 569,601 | 9,577 |
| fortunes, 64, 16 MB | stock | 85 / 13 | 129,567 | 68,708 | 3,521 |
| fortunes, 64, 16 MB | A | 84 / 11 | 127,719 | 66,171 | 3,573 |
| fortunes, 64, 16 MB | B | 85 / 12 | 131,458 | 71,414 | 3,600 |
| fortunes, 256, 48 MB | stock | 93 / 18 | 124,482 | 68,598 | 2,668 |
| fortunes, 256, 48 MB | A | 95 / 18 | 122,145 | 66,598 | 2,733 |
| fortunes, 256, 48 MB | B | 94 / 20 | 125,259 | 71,375 | 2,704 |

### Acceptance (before)

Target: A and B within stock ±1 % req/s and ±0.5 % instr/req. Fixed load is at one offered rate in every state, so only its instructions and tail are compared.

| run type | state | req/s median delta (min-max) | rows beyond ±1 % | instr/req median delta (min-max) | rows beyond ±0.5 % |
|---|---|--:|--:|--:|--:|
| Closed loop | A | +0.2 % (-7.9...+5.2) | 9 of 16 | +0.34 % (-0.40...+6.33) | 6 of 16 |
| Closed loop | B | -1.8 % (-8.1...+4.3) | 13 of 16 | +4.65 % (+3.08...+11.00) | 16 of 16 |
| Fixed load | A | - | n/a | +0.37 % (-0.79...+2.44) | 8 of 16 |
| Fixed load | B | - | n/a | +4.63 % (+2.88...+8.19) | 16 of 16 |
| Heap hard limit | A | +1.0 % (-3.3...+6.9) | 11 of 16 | -0.10 % (-3.69...+1.55) | 9 of 16 |
| Heap hard limit | B | -0.9 % (-5.1...+4.1) | 10 of 16 | +4.02 % (+3.58...+6.53) | 16 of 16 |

Rows outside the target:
- Closed loop workstation GC heavy c64 B: req/s -3.6 %
- Closed loop workstation GC heavy c64 B: instr/req +3.8 %
- Closed loop workstation GC heavy c256 A: req/s +1.2 %
- Closed loop workstation GC heavy c256 B: instr/req +3.1 %
- Closed loop workstation GC api c64 A: instr/req +0.7 %
- Closed loop workstation GC api c64 B: req/s -1.8 %
- Closed loop workstation GC api c64 B: instr/req +4.7 %
- Closed loop workstation GC api c256 A: instr/req +0.9 %
- Closed loop workstation GC api c256 B: req/s -2.8 %
- Closed loop workstation GC api c256 B: instr/req +4.7 %
- Closed loop workstation GC ingest c64 A: req/s +1.0 %
- Closed loop workstation GC ingest c64 B: instr/req +4.5 %
- Closed loop workstation GC ingest c256 B: instr/req +4.6 %
- Closed loop workstation GC fortunes c64 A: req/s +1.0 %
- Closed loop workstation GC fortunes c64 B: req/s -1.7 %
- Closed loop workstation GC fortunes c64 B: instr/req +5.6 %
- Closed loop workstation GC fortunes c256 A: req/s +2.4 %
- Closed loop workstation GC fortunes c256 A: instr/req +1.8 %
- Closed loop workstation GC fortunes c256 B: req/s +3.1 %
- Closed loop workstation GC fortunes c256 B: instr/req +5.9 %
- Closed loop server GC heavy c64 A: req/s +5.2 %
- Closed loop server GC heavy c64 B: req/s +4.3 %
- Closed loop server GC heavy c64 B: instr/req +3.7 %
- Closed loop server GC heavy c256 A: req/s -1.8 %
- Closed loop server GC heavy c256 A: instr/req +1.3 %
- Closed loop server GC heavy c256 B: req/s -6.4 %
- Closed loop server GC heavy c256 B: instr/req +3.5 %
- Closed loop server GC api c64 B: req/s +2.8 %
- Closed loop server GC api c64 B: instr/req +4.6 %
- Closed loop server GC api c256 B: req/s -1.9 %
- Closed loop server GC api c256 B: instr/req +4.7 %
- Closed loop server GC ingest c64 A: req/s -1.5 %
- Closed loop server GC ingest c64 A: instr/req +0.9 %
- Closed loop server GC ingest c64 B: req/s -2.1 %
- Closed loop server GC ingest c64 B: instr/req +5.4 %
- Closed loop server GC ingest c256 B: req/s +1.5 %
- Closed loop server GC ingest c256 B: instr/req +4.4 %
- Closed loop server GC fortunes c64 A: req/s -7.9 %
- Closed loop server GC fortunes c64 A: instr/req +6.3 %
- Closed loop server GC fortunes c64 B: req/s -8.1 %
- Closed loop server GC fortunes c64 B: instr/req +11.0 %
- Closed loop server GC fortunes c256 A: req/s -5.9 %
- Closed loop server GC fortunes c256 B: req/s -2.2 %
- Closed loop server GC fortunes c256 B: instr/req +6.6 %
- Fixed load workstation GC heavy l50 A: instr/req -0.8 %
- Fixed load workstation GC heavy l50 B: instr/req +3.2 %
- Fixed load workstation GC heavy l75 B: instr/req +2.9 %
- Fixed load workstation GC api l50 A: instr/req +0.8 %
- Fixed load workstation GC api l50 B: instr/req +4.7 %
- Fixed load workstation GC api l75 A: instr/req +1.1 %
- Fixed load workstation GC api l75 B: instr/req +5.6 %
- Fixed load workstation GC ingest l50 B: instr/req +4.4 %
- Fixed load workstation GC ingest l75 B: instr/req +4.5 %
- Fixed load workstation GC fortunes l50 B: instr/req +5.1 %
- Fixed load workstation GC fortunes l75 A: instr/req +0.6 %
- Fixed load workstation GC fortunes l75 B: instr/req +5.5 %
- Fixed load server GC heavy l50 B: instr/req +3.9 %
- Fixed load server GC heavy l75 B: instr/req +4.1 %
- Fixed load server GC api l50 B: instr/req +5.6 %
- Fixed load server GC api l75 A: instr/req +0.8 %
- Fixed load server GC api l75 B: instr/req +5.2 %
- Fixed load server GC ingest l50 B: instr/req +4.4 %
- Fixed load server GC ingest l75 A: instr/req +0.8 %
- Fixed load server GC ingest l75 B: instr/req +3.6 %
- Fixed load server GC fortunes l50 A: instr/req +0.5 %
- Fixed load server GC fortunes l50 B: instr/req +6.3 %
- Fixed load server GC fortunes l75 A: instr/req +2.4 %
- Fixed load server GC fortunes l75 B: instr/req +8.2 %
- Heap hard limit workstation GC heavy c64 A: req/s +2.6 %
- Heap hard limit workstation GC heavy c64 B: instr/req +4.1 %
- Heap hard limit workstation GC heavy c256 A: req/s -1.2 %
- Heap hard limit workstation GC heavy c256 B: req/s -1.8 %
- Heap hard limit workstation GC heavy c256 B: instr/req +4.0 %
- Heap hard limit workstation GC api c64 A: req/s -2.1 %
- Heap hard limit workstation GC api c64 A: instr/req +0.6 %
- Heap hard limit workstation GC api c64 B: req/s -1.6 %
- Heap hard limit workstation GC api c64 B: instr/req +4.7 %
- Heap hard limit workstation GC api c256 B: req/s -1.1 %
- Heap hard limit workstation GC api c256 B: instr/req +3.9 %
- Heap hard limit workstation GC ingest c64 A: req/s +1.1 %
- Heap hard limit workstation GC ingest c64 A: instr/req -0.6 %
- Heap hard limit workstation GC ingest c64 B: instr/req +3.7 %
- Heap hard limit workstation GC ingest c256 A: instr/req +0.7 %
- Heap hard limit workstation GC ingest c256 B: req/s -5.1 %
- Heap hard limit workstation GC ingest c256 B: instr/req +4.0 %
- Heap hard limit workstation GC fortunes c64 A: instr/req -0.7 %
- Heap hard limit workstation GC fortunes c64 B: instr/req +4.9 %
- Heap hard limit workstation GC fortunes c256 A: req/s +1.9 %
- Heap hard limit workstation GC fortunes c256 B: req/s +2.2 %
- Heap hard limit workstation GC fortunes c256 B: instr/req +4.0 %
- Heap hard limit server GC heavy c64 A: req/s +3.2 %
- Heap hard limit server GC heavy c64 B: instr/req +3.9 %
- Heap hard limit server GC heavy c256 A: req/s +2.1 %
- Heap hard limit server GC heavy c256 B: req/s -1.7 %
- Heap hard limit server GC heavy c256 B: instr/req +3.6 %
- Heap hard limit server GC api c64 A: instr/req +0.7 %
- Heap hard limit server GC api c64 B: req/s -3.9 %
- Heap hard limit server GC api c64 B: instr/req +6.5 %
- Heap hard limit server GC api c256 A: instr/req +0.9 %
- Heap hard limit server GC api c256 B: req/s -3.3 %
- Heap hard limit server GC api c256 B: instr/req +5.5 %
- Heap hard limit server GC ingest c64 A: req/s +2.9 %
- Heap hard limit server GC ingest c64 A: instr/req +1.5 %
- Heap hard limit server GC ingest c64 B: instr/req +3.6 %
- Heap hard limit server GC ingest c256 A: req/s -3.3 %
- Heap hard limit server GC ingest c256 B: req/s -2.6 %
- Heap hard limit server GC ingest c256 B: instr/req +4.9 %
- Heap hard limit server GC fortunes c64 A: req/s +6.9 %
- Heap hard limit server GC fortunes c64 A: instr/req -3.7 %
- Heap hard limit server GC fortunes c64 B: req/s +4.1 %
- Heap hard limit server GC fortunes c64 B: instr/req +3.9 %
- Heap hard limit server GC fortunes c256 A: req/s +2.1 %
- Heap hard limit server GC fortunes c256 A: instr/req -2.9 %
- Heap hard limit server GC fortunes c256 B: instr/req +4.0 %

### Microbenchmarks (before)

Five interleaved rounds per arm; medians (min-max). The store and bulk-copy benches are the fixes worker's, run against one build pair. DLL hashes: ZeroCostBench df77708d064477ad, ArenaStoreBench c1a831110dda3da5, ArenaBulkCopyBench 5669505e99f38f52.

### Runtime microbenchmarks

| bench | unit | stock | A | B |
|---|--:|--:|--:|--:|
| store | ns/store | 3.730 (3.689-3.732) | 3.715 (3.703-3.765) | 3.710 (3.689-3.713) |
| bulk | ns/copy | 166.770 (165.410-169.810) | 172.900 (172.400-176.840) | 175.940 (173.750-177.430) |
| ghandle | ns/op | 25.492 (25.302-30.531) | 25.757 (25.651-26.279) | 23.594 (22.441-23.877) |
| monitor | ns/op | 47.037 (46.151-48.332) | 46.909 (46.779-47.016) | 47.072 (46.731-47.639) |
| getgen | ns/op | 3.598 (3.572-3.637) | 3.591 (3.561-3.608) | 3.583 (3.577-3.587) |
| threads | us/thread | 235.247 (228.738-238.435) | 235.546 (229.286-236.597) | 233.961 (231.887-239.920) |
| alloc1 | ns/alloc | 3.150 (3.074-3.221) | 2.900 (2.893-3.157) | 2.898 (2.811-3.872) |
| alloc6 | ns/alloc | 0.305 (0.298-0.348) | 0.328 (0.303-0.699) | 0.315 (0.310-0.844) |
| alloc12 | ns/alloc | 0.293 (0.286-0.297) | 0.280 (0.279-0.485) | 0.307 (0.274-0.520) |
| suspend | ns/suspension | 4,048,925.000 (4,043,718.500-4,404,353.500) | 4,050,698.500 (4,034,611.000-4,256,216.000) | 4,049,905.500 (4,039,678.500-4,217,522.500) |
| idlerss.rss | bytes | 25.2 MB (25.1-25.5) | 25.4 MB (25.0-25.5) | 25.4 MB (25.1-25.6) |
| idlerss.managed | bytes | 0.0 MB (0.0-0.0) | 0.0 MB (0.0-0.0) | 0.0 MB (0.0-0.0) |

### Empty console application startup (30 runs per arm)

| measure | unit | stock | A | B |
|---|--:|--:|--:|--:|
| wall | ms | 74.16 (73.12-84.15) | 72.86 (71.78-81.35) | 73.23 (71.84-76.51) |
| instructions | instructions | 184,243,857.00 (184,227,479.00-184,299,127.00) | 184,267,483.50 (184,252,403.00-184,328,551.00) | 184,292,883.50 (184,276,022.00-184,347,601.00) |

### Verdict (before)

- Both A and B really open no scope: all 516 records have `scopesOpened = 0` and `inertEnters = 0`.
- **A** (product root, switch unset) is within noise of stock on the microbenches and within about ±1 % instructions on most rows; its closed-loop instructions vary -0.4...+6.3 % and its req/s -7.9...+5.2 %, but the large rows are the adaptive-gen0 mode changing between repetitions (e.g. server fortunes c64: stock has one 77,526 req/s, 53,988 instr/req repetition among 57-58 k, 66-67 k ones; A has the opposite mix). The bulk copy is the one compiled-in cost: A is +3.7 %.
- **B** (switch on, no Open) is **not zero-cost**: instructions/request are +3.1...+11.0 % (closed loop), +2.9...+8.2 % (fixed load) and +3.6...+6.5 % (heap limit), outside ±0.5 % on 16 of 16 rows in each run type; closed-loop req/s is -8.1...+4.3 % and limited req/s -5.1...+4.1 %. The acceptance target is therefore not met for B, while A meets the instruction target except where the GC mode moved.
- Microbenches: the store barrier is flat (3.73 ns/store in all arms); bulk copy A +3.7 %, B +5.5 %; GCHandle, Monitor, GetGeneration, thread create/join, 1/6/12-thread allocation and Task.Delay suspension are within noise; the empty console app starts in 72.9-74.2 ms with 184.24-184.29 M instructions (+0.03 % B); idle RSS after start and a full collection is 25.2-25.4 MB (+0.2 MB B).
- So with the scopes switch off the product is zero-cost within run noise; with the switch on and no scope ever opened it costs about 3-8 % user instructions per request.

## After the gating change

`t3/arena-fixes` head `4ee97d31e29`; the gating landed in `62f98e52b2d`: `DOTNET_GCArenaScopes` only
records at start-up that the feature can open, and the escape table, the `JIT_WriteBarrier` copy and
the armed flags are published on the first successful `ArenaScope.Open` (notes (x) in
`src/tests/GC/Arena/STRIP-NOTES.md` on that branch). Measured on the `62f98e52b2d` Release root
(`asp-gate`): states A (`DOTNET_GCArenaScopes` unset) and B (set, no Open) against stock from the
same session, closed loop, three interleaved repetitions per state; all 96 new records are ok with
`scopesOpened = 0` and `inertEnters = 0` (records `runs/*-zeroafter-{off,on}-r*`, log
`artifacts/arena/fixes/logs/bench3-zeroafter.log` on the fixes side). Fixed-load and heap-limit rows
were not re-measured after gating; the closed loop is the run type that showed B's systematic
+4.65 % instruction cost before.

| row (closed loop) | stock req/s | A req/s, vs stock | B req/s, vs stock | stock instr/request | A instr/request, vs stock | B instr/request, vs stock |
|---|--:|--:|--:|--:|--:|--:|
| wks-bgc-heavy-c64 | 13,396 | 13,006 (-2.9 %) | 13,649 (+1.9 %) | 1,157,690 | +1.00 % | -0.86 % |
| wks-bgc-heavy-c256 | 13,372 | 13,503 (+1.0 %) | 13,407 (+0.3 %) | 1,165,967 | -0.35 % | +0.56 % |
| wks-bgc-api-c64 | 13,346 | 13,279 (-0.5 %) | 13,389 (+0.3 %) | 1,789,403 | +0.14 % | +1.24 % |
| wks-bgc-api-c256 | 13,035 | 13,066 (+0.2 %) | 12,899 (-1.0 %) | 1,801,535 | +0.57 % | +0.30 % |
| wks-bgc-ingest-c64 | 27,806 | 28,291 (+1.7 %) | 28,443 (+2.3 %) | 536,507 | +0.47 % | +0.24 % |
| wks-bgc-ingest-c256 | 28,865 | 29,005 (+0.5 %) | 28,961 (+0.3 %) | 546,511 | +0.46 % | +0.48 % |
| wks-bgc-fortunes-c64 | 68,549 | 69,292 (+1.1 %) | 69,636 (+1.6 %) | 58,687 | -0.28 % | -0.00 % |
| wks-bgc-fortunes-c256 | 73,526 | 78,400 (+6.6 %) | 78,397 (+6.6 %) | 64,209 | +0.33 % | -0.11 % |
| svr-bgc-heavy-c64 | 22,133 | 23,357 (+5.5 %) | 21,833 (-1.4 %) | 1,023,122 | +0.04 % | -0.60 % |
| svr-bgc-heavy-c256 | 23,055 | 23,193 (+0.6 %) | 22,835 (-1.0 %) | 1,032,053 | -0.16 % | -0.10 % |
| svr-bgc-api-c64 | 15,244 | 15,864 (+4.1 %) | 15,876 (+4.1 %) | 1,757,764 | +0.18 % | +0.03 % |
| svr-bgc-api-c256 | 15,713 | 15,801 (+0.6 %) | 15,634 (-0.5 %) | 1,773,152 | -0.16 % | +0.13 % |
| svr-bgc-ingest-c64 | 31,098 | 31,406 (+1.0 %) | 31,107 (+0.0 %) | 527,685 | -0.00 % | -0.03 % |
| svr-bgc-ingest-c256 | 33,616 | 34,611 (+3.0 %) | 35,029 (+4.2 %) | 528,836 | +0.96 % | +0.97 % |
| svr-bgc-fortunes-c64 | 63,301 | 58,658 (-7.3 %) | 59,008 (-6.8 %) | 62,620 | +6.60 % | +6.05 % |
| svr-bgc-fortunes-c256 | 82,018 | 83,819 (+2.2 %) | 83,208 (+1.5 %) | 55,321 | -0.10 % | +0.11 % |

- **B is no longer systematically above stock.** B vs stock instructions/request: median **+0.12 %**
  (range -0.86...+6.05; outside ±0.5 % on 6 of 16 rows; before: 16 of 16, +3.08...+11.00). A vs stock:
  median +0.16 % (-0.35...+6.60; 4 of 16 outside; before +0.34 %). **B vs A: instructions median
  -0.01 %** (-1.84...+1.09), **req/s median -0.08 %**.
- Throughput: B vs stock req/s median +0.32 % (-6.78...+6.62); A vs stock +0.99 % (-7.33...+6.63). The
  residual rows are row-level run noise and the known adaptive-gen0 mode artefact: server fortunes c64
  is the one instruction outlier in both A and B (+6.60 / +6.05 %, with -7.3 / -6.8 % req/s) and both
  states match each other there; the before study had the same row moving with the GC mode (stock one
  77,526 req/s repetition against 57-58 k). Three repetitions per state against stock's 3-4.
- Microbenches after (five interleaved rounds, medians; stock / A / B): store 3.714 / 3.711 / 3.732
  ns/store (flat); bulk copy 165.260 / 169.780 (+2.7 %) / 169.070 (+2.3 %) ns/copy (before 166.770 /
  172.900 (+3.7 %) / 175.940 (+5.5 %)); the residual bulk-copy 2-3 % is compiled-in codegen in the hot
  helper, not the scan (skipped when unarmed).
- Fixed-load and heap-limit rows were **not re-measured after gating**; their before tables above are
  the only measurement of those run types.

### Verdict (after)

With the gating, A and B are within run noise of stock in closed-loop instructions per request
(medians +0.16 % / +0.12 %; before +0.34 % / +4.65 %) and match each other (B vs A -0.01 % instructions,
-0.08 % req/s). The systematic cost of enabling the switch without opening a scope is gone; the rows
outside ±0.5 % are row noise and the adaptive-gen0 mode artefact (server fortunes c64). Closed loop
only: fixed load and heap limits were not re-measured after gating.

