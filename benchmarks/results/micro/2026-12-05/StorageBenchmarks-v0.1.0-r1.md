```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider   | Mean            | Error           | StdDev          | Median          |
|------------------ |----------- |----------------:|----------------:|----------------:|----------------:|
| **Enqueue**           | **InMemory**   |      **1,114.5 ns** |        **90.43 ns** |        **84.59 ns** |      **1,109.6 ns** |
| Claim             | InMemory   |    278,381.8 ns |   236,851.61 ns |   209,962.78 ns |    146,848.7 ns |
| ClaimBatch        | InMemory   |    137,957.9 ns |     8,119.35 ns |     7,594.85 ns |    134,644.2 ns |
| ClaimBatchTenants | InMemory   |    218,590.5 ns |     5,213.23 ns |     4,621.39 ns |    219,816.3 ns |
| Complete          | InMemory   |        587.7 ns |        93.64 ns |        83.01 ns |        560.8 ns |
| ClaimAndComplete  | InMemory   |    140,066.6 ns |     5,896.33 ns |     5,515.43 ns |    140,942.9 ns |
| **Enqueue**           | **MySQL**      |  **2,885,880.7 ns** |   **400,996.02 ns** |   **375,091.93 ns** |  **2,961,948.7 ns** |
| Claim             | MySQL      |  4,604,176.5 ns |   702,771.52 ns |   657,372.91 ns |  4,344,268.3 ns |
| ClaimBatch        | MySQL      |    391,658.0 ns |    39,623.94 ns |    35,125.59 ns |    385,130.8 ns |
| ClaimBatchTenants | MySQL      |  2,275,653.2 ns |   480,670.05 ns |   426,101.48 ns |  2,097,229.6 ns |
| Complete          | MySQL      |  3,820,402.3 ns |   360,186.31 ns |   336,918.50 ns |  3,753,043.8 ns |
| ClaimAndComplete  | MySQL      |  8,457,799.1 ns |   730,914.34 ns |   570,649.84 ns |  8,406,533.3 ns |
| **Enqueue**           | **PostgreSQL** |    **529,626.0 ns** |    **75,141.45 ns** |    **66,610.94 ns** |    **515,679.2 ns** |
| Claim             | PostgreSQL |  1,920,030.2 ns |   218,885.13 ns |   194,035.96 ns |  1,954,665.4 ns |
| ClaimBatch        | PostgreSQL |    173,948.7 ns |     6,181.98 ns |     5,162.23 ns |    173,160.4 ns |
| ClaimBatchTenants | PostgreSQL |  1,760,683.4 ns |   256,994.40 ns |   214,601.96 ns |  1,756,675.0 ns |
| Complete          | PostgreSQL |    827,443.5 ns |    91,609.22 ns |    85,691.32 ns |    801,130.8 ns |
| ClaimAndComplete  | PostgreSQL |  2,437,506.6 ns |    67,386.94 ns |    59,736.76 ns |  2,434,505.0 ns |
| **Enqueue**           | **Redis**      |    **234,127.4 ns** |     **8,711.98 ns** |     **7,274.90 ns** |    **236,135.0 ns** |
| Claim             | Redis      |    239,394.9 ns |     7,487.68 ns |     6,637.63 ns |    238,490.0 ns |
| ClaimBatch        | Redis      |     53,266.0 ns |     6,195.10 ns |     5,794.90 ns |     50,410.4 ns |
| ClaimBatchTenants | Redis      |     80,072.8 ns |     5,191.45 ns |     4,856.09 ns |     79,465.8 ns |
| Complete          | Redis      |    209,518.1 ns |    16,084.37 ns |    15,045.33 ns |    204,052.5 ns |
| ClaimAndComplete  | Redis      |    410,648.6 ns |    19,591.22 ns |    16,359.56 ns |    416,052.1 ns |
| **Enqueue**           | **SQL Server** |  **4,124,974.7 ns** |   **402,134.59 ns** |   **376,156.94 ns** |  **4,055,978.3 ns** |
| Claim             | SQL Server |  7,730,187.4 ns | 1,298,873.99 ns | 1,214,967.54 ns |  7,852,430.8 ns |
| ClaimBatch        | SQL Server |    758,967.4 ns |   153,685.08 ns |   136,237.82 ns |    711,264.2 ns |
| ClaimBatchTenants | SQL Server |  4,052,781.0 ns |   859,745.38 ns |   804,206.36 ns |  3,600,366.2 ns |
| Complete          | SQL Server |  4,431,929.1 ns |   737,303.42 ns |   689,674.08 ns |  4,622,240.0 ns |
| ClaimAndComplete  | SQL Server | 12,387,125.7 ns | 2,467,355.52 ns | 2,307,965.88 ns | 13,292,059.2 ns |
| **Enqueue**           | **SQLite**     |    **211,640.5 ns** |    **13,235.56 ns** |    **12,380.55 ns** |    **211,824.6 ns** |
| Claim             | SQLite     |    498,699.5 ns |    39,189.59 ns |    34,740.55 ns |    494,916.7 ns |
| ClaimBatch        | SQLite     |    135,372.4 ns |     7,354.15 ns |     6,519.27 ns |    134,851.2 ns |
| ClaimBatchTenants | SQLite     |    316,482.8 ns |    20,439.29 ns |    19,118.93 ns |    309,950.8 ns |
| Complete          | SQLite     |    242,220.0 ns |    16,056.69 ns |    15,019.43 ns |    241,479.2 ns |
| ClaimAndComplete  | SQLite     |    705,744.3 ns |    17,760.21 ns |    15,743.96 ns |    702,422.5 ns |
