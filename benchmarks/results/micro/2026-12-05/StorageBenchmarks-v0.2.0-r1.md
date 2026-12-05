```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider   | Mean            | Error          | StdDev          | Median          |
|------------------ |----------- |----------------:|---------------:|----------------:|----------------:|
| **Enqueue**           | **InMemory**   |      **1,517.0 ns** |       **177.8 ns** |       **166.32 ns** |      **1,468.8 ns** |
| Claim             | InMemory   |    246,936.4 ns |   123,307.8 ns |   109,309.15 ns |    184,584.6 ns |
| ClaimBatch        | InMemory   |    178,361.6 ns |     4,360.2 ns |     4,078.53 ns |    177,251.7 ns |
| ClaimBatchTenants | InMemory   |    274,191.6 ns |     9,128.7 ns |     8,538.99 ns |    274,690.0 ns |
| Complete          | InMemory   |        804.1 ns |       106.2 ns |        94.16 ns |        823.7 ns |
| ClaimAndComplete  | InMemory   |    175,336.1 ns |     8,375.7 ns |     7,834.64 ns |    173,361.7 ns |
| **Enqueue**           | **MySQL**      |  **2,650,327.8 ns** |   **295,921.2 ns** |   **276,804.87 ns** |  **2,577,831.3 ns** |
| Claim             | MySQL      |  4,151,281.8 ns |   247,525.7 ns |   219,425.06 ns |  4,149,221.2 ns |
| ClaimBatch        | MySQL      |    401,220.6 ns |    68,406.4 ns |    60,640.51 ns |    411,410.0 ns |
| ClaimBatchTenants | MySQL      |    522,183.6 ns |    41,169.5 ns |    36,495.65 ns |    513,060.4 ns |
| Complete          | MySQL      |  3,981,278.4 ns |   545,261.7 ns |   425,704.50 ns |  3,980,538.8 ns |
| ClaimAndComplete  | MySQL      |  9,516,186.3 ns | 1,037,524.2 ns |   810,030.66 ns |  9,400,143.3 ns |
| **Enqueue**           | **PostgreSQL** |    **272,667.0 ns** |    **24,576.1 ns** |    **20,522.13 ns** |    **268,351.2 ns** |
| Claim             | PostgreSQL |  1,074,337.7 ns |    98,208.9 ns |    87,059.64 ns |  1,099,259.2 ns |
| ClaimBatch        | PostgreSQL |    135,544.4 ns |    11,168.8 ns |     9,326.45 ns |    136,554.1 ns |
| ClaimBatchTenants | PostgreSQL |    324,715.8 ns |     7,387.4 ns |     6,548.78 ns |    324,999.6 ns |
| Complete          | PostgreSQL |    852,205.1 ns |   109,839.6 ns |   102,744.00 ns |    796,184.2 ns |
| ClaimAndComplete  | PostgreSQL |  1,869,624.2 ns |    78,396.5 ns |    65,464.64 ns |  1,850,139.2 ns |
| **Enqueue**           | **Redis**      |    **235,122.8 ns** |    **18,398.2 ns** |    **17,209.65 ns** |    **241,088.8 ns** |
| Claim             | Redis      |    271,853.6 ns |    26,231.1 ns |    23,253.15 ns |    262,340.4 ns |
| ClaimBatch        | Redis      |     51,228.6 ns |     3,013.5 ns |     2,671.38 ns |     50,802.9 ns |
| ClaimBatchTenants | Redis      |     75,689.0 ns |     3,431.2 ns |     2,865.23 ns |     76,455.0 ns |
| Complete          | Redis      |    200,796.7 ns |     6,319.4 ns |     5,911.19 ns |    199,822.5 ns |
| ClaimAndComplete  | Redis      |    458,545.6 ns |    13,146.1 ns |    12,296.91 ns |    452,446.7 ns |
| **Enqueue**           | **SQL Server** |  **3,857,809.1 ns** |   **825,313.0 ns** |   **771,998.28 ns** |  **3,767,535.0 ns** |
| Claim             | SQL Server |  5,254,065.6 ns | 1,281,026.8 ns | 1,198,273.26 ns |  5,797,684.6 ns |
| ClaimBatch        | SQL Server |    933,851.6 ns |   358,664.8 ns |   317,947.04 ns |    831,010.4 ns |
| ClaimBatchTenants | SQL Server |  1,599,629.4 ns |   502,311.7 ns |   419,453.02 ns |  1,521,380.0 ns |
| Complete          | SQL Server |  5,062,366.0 ns | 1,094,603.1 ns | 1,023,892.43 ns |  5,009,635.0 ns |
| ClaimAndComplete  | SQL Server | 11,339,985.8 ns | 2,190,002.2 ns | 1,941,379.90 ns | 11,756,880.4 ns |
| **Enqueue**           | **SQLite**     |    **199,133.5 ns** |    **12,680.2 ns** |    **11,240.68 ns** |    **200,975.4 ns** |
| Claim             | SQLite     |    431,219.4 ns |    22,843.5 ns |    21,367.82 ns |    429,514.6 ns |
| ClaimBatch        | SQLite     |    133,754.6 ns |     5,726.3 ns |     5,076.18 ns |    133,794.2 ns |
| ClaimBatchTenants | SQLite     |    237,057.1 ns |    12,608.4 ns |    11,177.06 ns |    235,009.6 ns |
| Complete          | SQLite     |    234,378.8 ns |    10,718.5 ns |    10,026.11 ns |    233,397.5 ns |
| ClaimAndComplete  | SQLite     |    719,869.1 ns |    23,624.3 ns |    22,098.16 ns |    721,340.8 ns |
