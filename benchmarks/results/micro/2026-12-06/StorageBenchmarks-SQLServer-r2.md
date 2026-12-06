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
| Enqueue           | SQL Server |  3,051.1 μs | 122.8 μs | 102.5 μs |
| Claim             | SQL Server |  5,418.6 μs | 374.9 μs | 332.3 μs |
| ClaimBatch        | SQL Server |    691.9 μs | 159.0 μs | 141.0 μs |
| ClaimBatchTenants | SQL Server |  1,960.9 μs | 771.0 μs | 721.2 μs |
| Complete          | SQL Server |  4,466.2 μs | 460.0 μs | 430.3 μs |
| ClaimAndComplete  | SQL Server | 10,307.9 μs | 517.4 μs | 484.0 μs |
