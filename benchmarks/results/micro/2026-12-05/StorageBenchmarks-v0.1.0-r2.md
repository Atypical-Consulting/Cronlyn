```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider   | Mean            | Error           | StdDev          |
|------------------ |----------- |----------------:|----------------:|----------------:|
| **Enqueue**           | **InMemory**   |      **1,003.7 ns** |       **109.51 ns** |        **97.08 ns** |
| Claim             | InMemory   |    224,092.9 ns |    54,219.16 ns |    42,330.76 ns |
| ClaimBatch        | InMemory   |    141,420.6 ns |     8,275.83 ns |     7,741.21 ns |
| ClaimBatchTenants | InMemory   |    225,364.2 ns |     5,322.22 ns |     4,978.40 ns |
| Complete          | InMemory   |        548.6 ns |        79.00 ns |        70.03 ns |
| ClaimAndComplete  | InMemory   |    138,901.3 ns |     7,794.21 ns |     6,909.36 ns |
| **Enqueue**           | **MySQL**      |  **2,772,918.7 ns** |   **285,353.39 ns** |   **266,919.73 ns** |
| Claim             | MySQL      |  4,571,176.7 ns |   628,125.71 ns |   587,549.18 ns |
| ClaimBatch        | MySQL      |    368,492.9 ns |    40,047.50 ns |    33,441.48 ns |
| ClaimBatchTenants | MySQL      |  1,576,186.1 ns |   167,789.06 ns |   156,949.99 ns |
| Complete          | MySQL      |  3,896,987.4 ns |   513,511.25 ns |   428,805.15 ns |
| ClaimAndComplete  | MySQL      |  8,238,131.1 ns |   481,374.30 ns |   450,277.82 ns |
| **Enqueue**           | **PostgreSQL** |    **435,465.9 ns** |    **17,764.18 ns** |    **15,747.48 ns** |
| Claim             | PostgreSQL |  1,792,588.5 ns |   259,326.69 ns |   242,574.34 ns |
| ClaimBatch        | PostgreSQL |    174,494.3 ns |    16,297.91 ns |    13,609.49 ns |
| ClaimBatchTenants | PostgreSQL |  1,432,564.2 ns |   171,823.02 ns |   160,723.36 ns |
| Complete          | PostgreSQL |    751,731.9 ns |    21,928.73 ns |    18,311.48 ns |
| ClaimAndComplete  | PostgreSQL |  2,403,735.8 ns |    84,758.66 ns |    70,777.32 ns |
| **Enqueue**           | **Redis**      |    **238,903.2 ns** |    **17,653.18 ns** |    **16,512.80 ns** |
| Claim             | Redis      |    231,024.1 ns |    10,577.24 ns |     9,376.44 ns |
| ClaimBatch        | Redis      |     60,048.3 ns |     5,277.94 ns |     4,407.32 ns |
| ClaimBatchTenants | Redis      |     78,561.6 ns |     6,044.66 ns |     5,654.17 ns |
| Complete          | Redis      |    183,192.4 ns |    10,870.14 ns |     9,636.09 ns |
| ClaimAndComplete  | Redis      |    724,188.0 ns |   274,208.87 ns |   256,495.15 ns |
| **Enqueue**           | **SQL Server** |  **4,758,133.0 ns** |   **527,499.37 ns** |   **493,423.24 ns** |
| Claim             | SQL Server |  7,097,913.8 ns | 1,132,571.08 ns | 1,059,407.69 ns |
| ClaimBatch        | SQL Server |    793,582.3 ns |   195,476.81 ns |   173,285.10 ns |
| ClaimBatchTenants | SQL Server |  3,404,378.8 ns |   475,446.92 ns |   397,019.71 ns |
| Complete          | SQL Server |  5,362,772.7 ns |   448,233.90 ns |   374,295.61 ns |
| ClaimAndComplete  | SQL Server | 13,702,006.9 ns | 1,200,483.63 ns | 1,122,933.14 ns |
| **Enqueue**           | **SQLite**     |    **204,109.4 ns** |    **14,295.87 ns** |    **13,372.37 ns** |
| Claim             | SQLite     |    451,055.4 ns |    34,596.74 ns |    30,669.11 ns |
| ClaimBatch        | SQLite     |    149,956.3 ns |     3,617.38 ns |     3,020.68 ns |
| ClaimBatchTenants | SQLite     |    288,669.2 ns |    12,286.66 ns |    10,891.80 ns |
| Complete          | SQLite     |    226,838.8 ns |    15,697.00 ns |    14,682.98 ns |
| ClaimAndComplete  | SQLite     |    694,432.9 ns |    19,553.74 ns |    16,328.25 ns |
