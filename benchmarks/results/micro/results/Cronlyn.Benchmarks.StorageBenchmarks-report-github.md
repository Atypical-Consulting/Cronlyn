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
| **Enqueue**           | **InMemory**   |      **1,216.4 ns** |        **92.51 ns** |        **77.25 ns** |
| Claim             | InMemory   |    250,094.2 ns |    60,774.62 ns |    50,749.56 ns |
| ClaimBatch        | InMemory   |    176,914.9 ns |     5,907.33 ns |     5,525.72 ns |
| ClaimBatchTenants | InMemory   |    274,837.9 ns |    18,282.77 ns |    16,207.20 ns |
| Complete          | InMemory   |        862.0 ns |        99.57 ns |        83.15 ns |
| ClaimAndComplete  | InMemory   |    179,426.1 ns |     4,147.01 ns |     3,676.22 ns |
| **Enqueue**           | **MySQL**      |  **2,893,892.7 ns** |   **914,221.56 ns** |   **763,416.41 ns** |
| Claim             | MySQL      |  5,013,964.0 ns |   978,139.34 ns |   867,095.05 ns |
| ClaimBatch        | MySQL      |    473,726.7 ns |   101,199.03 ns |    89,710.31 ns |
| ClaimBatchTenants | MySQL      |    552,101.6 ns |    73,587.08 ns |    68,833.40 ns |
| Complete          | MySQL      |  4,462,715.8 ns | 1,000,778.53 ns |   781,342.05 ns |
| ClaimAndComplete  | MySQL      |  8,835,539.3 ns |   798,374.89 ns |   666,679.19 ns |
| **Enqueue**           | **PostgreSQL** |    **263,573.5 ns** |    **12,225.38 ns** |    **10,837.48 ns** |
| Claim             | PostgreSQL |  1,007,387.9 ns |    72,653.62 ns |    64,405.54 ns |
| ClaimBatch        | PostgreSQL |    120,732.3 ns |     6,952.63 ns |     6,503.50 ns |
| ClaimBatchTenants | PostgreSQL |    337,301.5 ns |    30,727.75 ns |    28,742.75 ns |
| Complete          | PostgreSQL |    748,856.5 ns |    37,552.52 ns |    31,358.06 ns |
| ClaimAndComplete  | PostgreSQL |  1,801,065.3 ns |    60,253.77 ns |    53,413.39 ns |
| **Enqueue**           | **Redis**      |    **218,465.0 ns** |    **25,124.44 ns** |    **23,501.42 ns** |
| Claim             | Redis      |    240,908.9 ns |     8,314.45 ns |     7,370.54 ns |
| ClaimBatch        | Redis      |     51,468.0 ns |     3,362.64 ns |     3,145.42 ns |
| ClaimBatchTenants | Redis      |     75,646.3 ns |     4,813.69 ns |     4,502.73 ns |
| Complete          | Redis      |    187,512.9 ns |     8,937.00 ns |     8,359.67 ns |
| ClaimAndComplete  | Redis      |    448,956.5 ns |    40,094.09 ns |    31,302.83 ns |
| **Enqueue**           | **SQL Server** |  **3,925,955.7 ns** |   **561,179.37 ns** |   **524,927.53 ns** |
| Claim             | SQL Server |  6,420,516.1 ns |   861,142.00 ns |   763,379.95 ns |
| ClaimBatch        | SQL Server |    652,058.0 ns |   156,292.91 ns |   138,549.59 ns |
| ClaimBatchTenants | SQL Server |  1,275,489.9 ns |    67,020.16 ns |    55,964.87 ns |
| Complete          | SQL Server |  5,262,370.9 ns |   765,102.45 ns |   715,677.31 ns |
| ClaimAndComplete  | SQL Server | 11,716,075.7 ns | 2,093,959.81 ns | 1,748,551.28 ns |
| **Enqueue**           | **SQLite**     |    **195,857.9 ns** |    **11,998.98 ns** |    **11,223.85 ns** |
| Claim             | SQLite     |    426,391.4 ns |    28,378.27 ns |    23,697.14 ns |
| ClaimBatch        | SQLite     |    142,110.7 ns |     9,289.02 ns |     8,234.47 ns |
| ClaimBatchTenants | SQLite     |    229,879.6 ns |     6,559.07 ns |     5,814.45 ns |
| Complete          | SQLite     |    222,619.4 ns |     8,974.34 ns |     7,493.98 ns |
| ClaimAndComplete  | SQLite     |    723,426.8 ns |    53,048.12 ns |    47,025.77 ns |
