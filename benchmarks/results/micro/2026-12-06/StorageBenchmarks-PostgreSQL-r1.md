```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider   | Mean       | Error     | StdDev   |
|------------------ |----------- |-----------:|----------:|---------:|
| Enqueue           | PostgreSQL |   395.7 μs |  45.91 μs | 40.70 μs |
| Claim             | PostgreSQL | 1,044.2 μs |  74.66 μs | 62.34 μs |
| ClaimBatch        | PostgreSQL |   118.3 μs |   6.87 μs |  6.43 μs |
| ClaimBatchTenants | PostgreSQL |   310.9 μs |   6.40 μs |  5.98 μs |
| Complete          | PostgreSQL |   721.9 μs |   9.51 μs |  8.90 μs |
| ClaimAndComplete  | PostgreSQL | 1,740.3 μs | 102.41 μs | 85.52 μs |
