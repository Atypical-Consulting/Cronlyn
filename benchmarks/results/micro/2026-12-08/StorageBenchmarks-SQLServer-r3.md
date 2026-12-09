```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider   | Mean        | Error       | StdDev      |
|------------------ |----------- |------------:|------------:|------------:|
| Enqueue           | SQL Server |  3,256.1 μs |   223.39 μs |   198.03 μs |
| Claim             | SQL Server |  6,314.6 μs |   627.11 μs |   555.92 μs |
| ClaimBatch        | SQL Server |    725.0 μs |    91.96 μs |    76.79 μs |
| ClaimBatchTenants | SQL Server |  1,435.7 μs |   180.25 μs |   150.52 μs |
| Complete          | SQL Server |  5,822.7 μs |   426.68 μs |   399.12 μs |
| ClaimAndComplete  | SQL Server | 12,354.9 μs | 1,333.89 μs | 1,247.73 μs |
