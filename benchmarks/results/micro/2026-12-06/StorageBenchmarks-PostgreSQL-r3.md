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
| Enqueue           | PostgreSQL |   340.8 μs |   5.17 μs |   4.58 μs |
| Claim             | PostgreSQL | 1,039.5 μs |  56.06 μs |  49.70 μs |
| ClaimBatch        | PostgreSQL |   112.4 μs |   2.88 μs |   2.69 μs |
| ClaimBatchTenants | PostgreSQL |   307.6 μs |   9.13 μs |   7.13 μs |
| Complete          | PostgreSQL |   718.4 μs |  13.01 μs |  10.16 μs |
| ClaimAndComplete  | PostgreSQL | 1,938.0 μs | 234.98 μs | 219.80 μs |
