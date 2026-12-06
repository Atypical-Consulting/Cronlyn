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
| Enqueue           | PostgreSQL |   357.7 μs |  29.02 μs |  27.15 μs |
| Claim             | PostgreSQL | 1,025.3 μs |  46.94 μs |  41.61 μs |
| ClaimBatch        | PostgreSQL |   116.0 μs |   5.33 μs |   4.99 μs |
| ClaimBatchTenants | PostgreSQL |   313.3 μs |  13.01 μs |  11.53 μs |
| Complete          | PostgreSQL |   719.9 μs |  12.00 μs |  10.02 μs |
| ClaimAndComplete  | PostgreSQL | 1,853.5 μs | 209.16 μs | 195.65 μs |
