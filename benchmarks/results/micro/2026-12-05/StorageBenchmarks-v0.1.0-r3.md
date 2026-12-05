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
| **Enqueue**           | **InMemory**   |        **923.4 ns** |        **34.66 ns** |        **30.72 ns** |
| Claim             | InMemory   |    215,842.3 ns |    51,755.87 ns |    40,407.58 ns |
| ClaimBatch        | InMemory   |    139,907.7 ns |     8,234.33 ns |     7,702.40 ns |
| ClaimBatchTenants | InMemory   |    233,068.8 ns |    11,538.82 ns |    10,793.41 ns |
| Complete          | InMemory   |        756.8 ns |       102.34 ns |        90.72 ns |
| ClaimAndComplete  | InMemory   |    142,989.0 ns |     5,794.16 ns |     5,419.86 ns |
| **Enqueue**           | **MySQL**      |  **2,836,152.0 ns** |   **204,559.06 ns** |   **181,336.28 ns** |
| Claim             | MySQL      |  4,392,962.8 ns |   457,608.24 ns |   428,047.03 ns |
| ClaimBatch        | MySQL      |    417,586.8 ns |   145,044.63 ns |   121,118.83 ns |
| ClaimBatchTenants | MySQL      |  1,566,600.7 ns |   136,447.27 ns |   120,956.95 ns |
| Complete          | MySQL      |  4,044,858.1 ns |   762,308.26 ns |   636,561.92 ns |
| ClaimAndComplete  | MySQL      | 10,658,401.1 ns | 3,914,468.08 ns | 3,470,073.99 ns |
| **Enqueue**           | **PostgreSQL** |    **436,553.1 ns** |     **9,475.22 ns** |     **7,912.23 ns** |
| Claim             | PostgreSQL |  1,454,105.6 ns |    32,732.88 ns |    27,333.43 ns |
| ClaimBatch        | PostgreSQL |    150,602.6 ns |     4,560.05 ns |     4,042.37 ns |
| ClaimBatchTenants | PostgreSQL |  1,490,108.2 ns |   208,948.86 ns |   195,450.89 ns |
| Complete          | PostgreSQL |    738,644.5 ns |    17,221.69 ns |    15,266.58 ns |
| ClaimAndComplete  | PostgreSQL |  2,502,119.1 ns |   239,825.65 ns |   224,333.06 ns |
| **Enqueue**           | **Redis**      |    **244,187.9 ns** |    **21,404.35 ns** |    **17,873.60 ns** |
| Claim             | Redis      |    233,067.0 ns |    20,567.27 ns |    18,232.35 ns |
| ClaimBatch        | Redis      |     48,883.5 ns |     2,144.69 ns |     1,901.21 ns |
| ClaimBatchTenants | Redis      |     72,855.2 ns |     5,324.91 ns |     4,720.40 ns |
| Complete          | Redis      |    179,218.8 ns |     6,555.15 ns |     5,473.85 ns |
| ClaimAndComplete  | Redis      |    436,096.9 ns |    63,653.29 ns |    56,426.98 ns |
| **Enqueue**           | **SQL Server** |  **4,272,193.6 ns** |   **444,728.50 ns** |   **394,240.23 ns** |
| Claim             | SQL Server |  7,796,367.0 ns | 1,099,666.93 ns | 1,028,629.13 ns |
| ClaimBatch        | SQL Server |    752,521.5 ns |   116,265.77 ns |    90,772.67 ns |
| ClaimBatchTenants | SQL Server |  3,662,743.6 ns |   374,904.49 ns |   313,062.23 ns |
| Complete          | SQL Server |  5,209,035.7 ns |   380,015.43 ns |   317,330.09 ns |
| ClaimAndComplete  | SQL Server | 13,245,755.1 ns | 1,110,268.77 ns |   927,124.71 ns |
| **Enqueue**           | **SQLite**     |    **206,269.9 ns** |    **13,950.85 ns** |    **13,049.63 ns** |
| Claim             | SQLite     |    431,232.4 ns |    13,679.13 ns |    11,422.70 ns |
| ClaimBatch        | SQLite     |    131,637.5 ns |     7,810.33 ns |     6,521.98 ns |
| ClaimBatchTenants | SQLite     |    288,897.4 ns |    14,809.42 ns |    13,852.74 ns |
| Complete          | SQLite     |    222,669.7 ns |     7,601.07 ns |     6,347.24 ns |
| ClaimAndComplete  | SQLite     |    706,252.1 ns |    34,498.46 ns |    28,807.78 ns |
