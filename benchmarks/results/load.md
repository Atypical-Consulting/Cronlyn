| when (UTC) | label | provider | mode | nodes x workers | jobs | job | jobs/s | latency p50/p95/p99 ms | claim calls | claim avg/p99 ms | duplicates |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-04 21:33 | before | PostgreSQL | backlog | 4 x 20 | 1500 | short 10 ms | 205.8 | 5174/8113/8271 | 1500 | 19.4/110.7 | 0 |
| 2026-12-04 21:33 | after | PostgreSQL | backlog | 4 x 20 | 1500 | short 10 ms | 1659.3 | 1598/1876/1903 | 126 | 9.3/217.9 | 0 |
| 2026-12-04 21:33 | before | Redis | backlog | 4 x 20 | 1500 | short 10 ms | 3333.3 | 710/798/805 | 1500 | 0.9/5.1 | 0 |
| 2026-12-04 21:33 | after | Redis | backlog | 4 x 20 | 1500 | short 10 ms | 3151.3 | 763/849/858 | 92 | 2.2/24.4 | 0 |
| 2026-12-04 21:34 | before | SQL Server | backlog | 4 x 20 | 1500 | short 10 ms | 67.7 | 14984/22797/23405 | 1500 | 58.9/126.6 | 0 |
| 2026-12-04 21:34 | after | SQL Server | backlog | 4 x 20 | 1500 | short 10 ms | 594.5 | 3278/3819/3880 | 207 | 40.3/168.5 | 0 |
| 2026-12-04 21:34 | before | MySQL | backlog | 4 x 20 | 1500 | short 10 ms | 111.2 | 10126/14197/14511 | 1500 | 35.8/97.9 | 0 |
| 2026-12-04 21:35 | after | MySQL | backlog | 4 x 20 | 1500 | short 10 ms | 964.6 | 2363/2517/2547 | 165 | 24.7/61.9 | 0 |
