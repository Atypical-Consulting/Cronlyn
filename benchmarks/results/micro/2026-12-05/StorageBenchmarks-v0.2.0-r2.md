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
| **Enqueue**           | **InMemory**   |      **1,399.4 ns** |       **151.69 ns** |       **141.89 ns** |      **1,354.6 ns** |
| Claim             | InMemory   |    396,829.9 ns |   312,834.68 ns |   292,625.76 ns |    200,085.8 ns |
| ClaimBatch        | InMemory   |    172,778.3 ns |     5,674.07 ns |     5,307.53 ns |    173,330.0 ns |
| ClaimBatchTenants | InMemory   |    273,310.6 ns |     5,015.05 ns |     4,691.08 ns |    273,565.8 ns |
| Complete          | InMemory   |        713.2 ns |        46.59 ns |        41.30 ns |        728.8 ns |
| ClaimAndComplete  | InMemory   |    169,846.5 ns |     3,344.79 ns |     2,965.07 ns |    169,647.9 ns |
| **Enqueue**           | **MySQL**      |  **3,761,304.1 ns** |   **902,202.00 ns** |   **843,920.31 ns** |  **3,370,140.4 ns** |
| Claim             | MySQL      |  4,463,149.9 ns |   529,054.71 ns |   468,993.22 ns |  4,356,026.7 ns |
| ClaimBatch        | MySQL      |    414,041.5 ns |    94,008.91 ns |    87,935.99 ns |    377,955.8 ns |
| ClaimBatchTenants | MySQL      |    540,266.5 ns |    67,844.74 ns |    60,142.60 ns |    524,991.2 ns |
| Complete          | MySQL      |  3,741,275.3 ns |   650,019.55 ns |   542,795.76 ns |  3,741,556.7 ns |
| ClaimAndComplete  | MySQL      |  8,998,016.4 ns | 1,125,302.86 ns |   997,551.67 ns |  8,744,945.4 ns |
| **Enqueue**           | **PostgreSQL** |    **262,001.8 ns** |     **4,955.79 ns** |     **4,393.18 ns** |    **262,531.2 ns** |
| Claim             | PostgreSQL |  1,156,410.7 ns |   165,764.00 ns |   155,055.75 ns |  1,124,756.7 ns |
| ClaimBatch        | PostgreSQL |    137,416.4 ns |    13,732.30 ns |    12,845.20 ns |    140,567.5 ns |
| ClaimBatchTenants | PostgreSQL |    316,271.5 ns |     8,507.84 ns |     7,541.98 ns |    314,417.1 ns |
| Complete          | PostgreSQL |    811,952.9 ns |    88,015.98 ns |    82,330.20 ns |    771,324.2 ns |
| ClaimAndComplete  | PostgreSQL |  1,828,048.1 ns |   100,845.75 ns |    84,210.77 ns |  1,802,252.5 ns |
| **Enqueue**           | **Redis**      |    **209,331.2 ns** |    **14,601.44 ns** |    **13,658.20 ns** |    **205,042.5 ns** |
| Claim             | Redis      |    244,423.3 ns |     9,147.36 ns |     8,108.90 ns |    243,439.2 ns |
| ClaimBatch        | Redis      |     52,564.8 ns |     2,979.83 ns |     2,787.33 ns |     52,372.1 ns |
| ClaimBatchTenants | Redis      |     81,468.5 ns |     4,515.38 ns |     4,002.77 ns |     81,787.1 ns |
| Complete          | Redis      |    197,755.2 ns |    22,677.91 ns |    21,212.93 ns |    199,610.8 ns |
| ClaimAndComplete  | Redis      |    407,056.6 ns |     9,202.62 ns |     8,157.88 ns |    406,141.2 ns |
| **Enqueue**           | **SQL Server** |  **3,990,093.6 ns** |   **670,389.29 ns** |   **627,082.56 ns** |  **3,811,087.5 ns** |
| Claim             | SQL Server |  6,141,141.7 ns |   799,933.49 ns |   748,258.28 ns |  6,009,000.4 ns |
| ClaimBatch        | SQL Server |    943,801.6 ns |   384,682.90 ns |   359,832.63 ns |    755,473.8 ns |
| ClaimBatchTenants | SQL Server |  1,416,056.5 ns |   418,198.74 ns |   349,214.89 ns |  1,259,650.0 ns |
| Complete          | SQL Server |  5,272,689.5 ns | 1,083,602.51 ns | 1,013,602.46 ns |  4,989,934.6 ns |
| ClaimAndComplete  | SQL Server | 12,648,716.0 ns | 2,093,952.57 ns | 1,856,234.41 ns | 12,462,144.2 ns |
| **Enqueue**           | **SQLite**     |    **194,787.1 ns** |    **15,306.80 ns** |    **14,317.99 ns** |    **196,152.5 ns** |
| Claim             | SQLite     |    458,478.3 ns |    34,243.09 ns |    32,031.01 ns |    447,465.0 ns |
| ClaimBatch        | SQLite     |    129,249.5 ns |     7,281.22 ns |     6,454.62 ns |    127,512.1 ns |
| ClaimBatchTenants | SQLite     |    237,541.3 ns |    16,010.48 ns |    14,976.21 ns |    230,335.0 ns |
| Complete          | SQLite     |    225,775.8 ns |    10,065.54 ns |     8,922.84 ns |    227,253.8 ns |
| ClaimAndComplete  | SQLite     |    735,959.3 ns |    68,423.02 ns |    60,655.23 ns |    714,967.5 ns |
