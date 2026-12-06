```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider   | Mean        | Error    | StdDev    |
|------------------ |----------- |------------:|---------:|----------:|
| Enqueue           | SQL Server |  3,120.1 μs | 151.8 μs | 134.52 μs |
| Claim             | SQL Server |  5,187.8 μs | 731.0 μs | 683.75 μs |
| ClaimBatch        | SQL Server |    748.6 μs | 212.7 μs | 188.52 μs |
| ClaimBatchTenants | SQL Server |  1,292.9 μs | 119.9 μs |  93.59 μs |
| Complete          | SQL Server |  4,601.7 μs | 196.7 μs | 153.60 μs |
| ClaimAndComplete  | SQL Server | 10,534.3 μs | 426.7 μs | 399.16 μs |
