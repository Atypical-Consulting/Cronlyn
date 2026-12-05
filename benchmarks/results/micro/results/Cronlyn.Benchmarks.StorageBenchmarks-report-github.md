```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider   | Mean            | Error           | StdDev        |
|------------------ |----------- |----------------:|----------------:|--------------:|
| **Enqueue**           | **InMemory**   |        **897.4 ns** |        **35.57 ns** |      **31.53 ns** |
| Claim             | InMemory   |    264,388.3 ns |   118,553.64 ns | 105,094.71 ns |
| ClaimBatch        | InMemory   |    136,557.2 ns |     6,057.53 ns |   5,666.22 ns |
| ClaimBatchTenants | InMemory   |    219,381.2 ns |     3,806.44 ns |   3,560.55 ns |
| Complete          | InMemory   |        472.8 ns |        53.75 ns |      47.65 ns |
| ClaimAndComplete  | InMemory   |    136,366.7 ns |     6,999.78 ns |   6,547.60 ns |
| **Enqueue**           | **MySQL**      |  **3,057,141.1 ns** |   **473,557.24 ns** | **395,441.74 ns** |
| Claim             | MySQL      |  4,184,654.2 ns |   277,759.75 ns | 259,816.65 ns |
| ClaimBatch        | MySQL      |    802,048.2 ns |   513,388.10 ns | 455,105.17 ns |
| ClaimBatchTenants | MySQL      |  1,842,530.6 ns |   254,189.02 ns | 237,768.57 ns |
| Complete          | MySQL      |  3,736,894.6 ns |   784,973.03 ns | 612,855.31 ns |
| ClaimAndComplete  | MySQL      |  7,754,843.1 ns |   649,827.24 ns | 607,848.80 ns |
| **Enqueue**           | **PostgreSQL** |    **423,545.2 ns** |    **20,304.40 ns** |  **16,955.10 ns** |
| Claim             | PostgreSQL |  1,348,824.9 ns |    56,760.89 ns |  50,317.05 ns |
| ClaimBatch        | PostgreSQL |    146,487.8 ns |    12,691.39 ns |  11,250.58 ns |
| ClaimBatchTenants | PostgreSQL |  1,238,777.2 ns |    96,441.29 ns |  90,211.24 ns |
| Complete          | PostgreSQL |    706,381.6 ns |    53,713.57 ns |  50,243.71 ns |
| ClaimAndComplete  | PostgreSQL |  2,417,695.6 ns |   222,610.22 ns | 208,229.74 ns |
| **Enqueue**           | **Redis**      |    **249,250.7 ns** |    **13,818.88 ns** |  **12,250.07 ns** |
| Claim             | Redis      |    265,104.6 ns |    49,843.20 ns |  46,623.36 ns |
| ClaimBatch        | Redis      |     46,609.4 ns |     1,819.64 ns |   1,613.06 ns |
| ClaimBatchTenants | Redis      |     68,743.8 ns |     1,722.48 ns |   1,344.80 ns |
| Complete          | Redis      |    172,157.9 ns |     4,801.15 ns |   4,009.18 ns |
| ClaimAndComplete  | Redis      |    385,108.5 ns |    13,990.81 ns |  12,402.48 ns |
| **Enqueue**           | **SQL Server** |  **4,276,494.2 ns** |   **411,822.97 ns** | **343,890.83 ns** |
| Claim             | SQL Server |  7,385,593.2 ns |   737,196.03 ns | 653,505.08 ns |
| ClaimBatch        | SQL Server |    820,733.2 ns |   235,832.34 ns | 209,059.22 ns |
| ClaimBatchTenants | SQL Server |  3,712,431.3 ns |   691,332.84 ns | 646,673.17 ns |
| Complete          | SQL Server |  5,090,791.3 ns |   447,855.56 ns | 418,924.37 ns |
| ClaimAndComplete  | SQL Server | 13,239,117.7 ns | 1,061,824.61 ns | 941,279.86 ns |
| **Enqueue**           | **SQLite**     |    **202,900.1 ns** |    **12,353.81 ns** |  **11,555.76 ns** |
| Claim             | SQLite     |    476,513.8 ns |    55,008.01 ns |  51,454.53 ns |
| ClaimBatch        | SQLite     |    133,210.5 ns |    12,870.62 ns |  12,039.18 ns |
| ClaimBatchTenants | SQLite     |    263,780.8 ns |     4,149.00 ns |   3,239.27 ns |
| Complete          | SQLite     |    212,943.8 ns |     6,216.80 ns |   5,815.20 ns |
| ClaimAndComplete  | SQLite     |    668,443.6 ns |    23,603.78 ns |  22,078.99 ns |
