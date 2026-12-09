```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider   | Mean        | Error      | StdDev   |
|------------------ |----------- |------------:|-----------:|---------:|
| Enqueue           | SQL Server |  3,148.3 μs |   505.0 μs | 472.4 μs |
| Claim             | SQL Server |  6,171.9 μs |   461.1 μs | 408.7 μs |
| ClaimBatch        | SQL Server |    925.7 μs |   266.3 μs | 249.1 μs |
| ClaimBatchTenants | SQL Server |  1,512.8 μs |   195.0 μs | 162.8 μs |
| Complete          | SQL Server |  5,730.1 μs |   415.3 μs | 388.5 μs |
| ClaimAndComplete  | SQL Server | 12,528.6 μs | 1,122.1 μs | 994.7 μs |
