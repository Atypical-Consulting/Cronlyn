```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider   | Mean       | Error     | StdDev    |
|------------------ |----------- |-----------:|----------:|----------:|
| Enqueue           | PostgreSQL |   446.5 μs |  57.29 μs |  53.59 μs |
| Claim             | PostgreSQL | 1,194.1 μs | 188.61 μs | 167.20 μs |
| ClaimBatch        | PostgreSQL |   116.0 μs |   4.51 μs |   4.00 μs |
| ClaimBatchTenants | PostgreSQL |   321.1 μs |   8.26 μs |   6.45 μs |
| Complete          | PostgreSQL |   754.8 μs |  31.91 μs |  26.64 μs |
| ClaimAndComplete  | PostgreSQL | 1,807.1 μs | 100.48 μs |  89.07 μs |
