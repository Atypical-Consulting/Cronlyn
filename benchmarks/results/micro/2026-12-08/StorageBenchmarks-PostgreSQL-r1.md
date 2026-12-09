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
| Enqueue           | PostgreSQL |   457.1 μs |  62.02 μs |  58.01 μs |
| Claim             | PostgreSQL | 1,136.6 μs | 250.62 μs | 234.43 μs |
| ClaimBatch        | PostgreSQL |   118.2 μs |   6.39 μs |   5.34 μs |
| ClaimBatchTenants | PostgreSQL |   320.1 μs |  11.39 μs |  10.10 μs |
| Complete          | PostgreSQL |   739.1 μs |  17.34 μs |  14.48 μs |
| ClaimAndComplete  | PostgreSQL | 1,773.0 μs | 139.44 μs | 116.44 μs |
