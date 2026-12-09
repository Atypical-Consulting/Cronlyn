```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider   | Mean        | Error    | StdDev   |
|------------------ |----------- |------------:|---------:|---------:|
| Enqueue           | SQL Server |  3,376.2 μs | 260.2 μs | 243.4 μs |
| Claim             | SQL Server |  6,508.0 μs | 562.9 μs | 526.5 μs |
| ClaimBatch        | SQL Server |    915.7 μs | 189.7 μs | 168.2 μs |
| ClaimBatchTenants | SQL Server |  1,549.7 μs | 424.0 μs | 354.1 μs |
| Complete          | SQL Server |  5,582.2 μs | 337.1 μs | 281.5 μs |
| ClaimAndComplete  | SQL Server | 12,420.3 μs | 751.5 μs | 703.0 μs |
