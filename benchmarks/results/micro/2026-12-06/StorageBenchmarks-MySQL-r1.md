```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean       | Error     | StdDev    |
|------------------ |--------- |-----------:|----------:|----------:|
| Enqueue           | MySQL    | 2,369.1 μs | 111.06 μs | 103.89 μs |
| Claim             | MySQL    | 3,503.0 μs | 369.77 μs | 327.79 μs |
| ClaimBatch        | MySQL    |   366.6 μs |  56.97 μs |  50.50 μs |
| ClaimBatchTenants | MySQL    |   511.1 μs |  41.51 μs |  36.80 μs |
| Complete          | MySQL    | 3,594.4 μs | 441.54 μs | 344.72 μs |
| ClaimAndComplete  | MySQL    | 6,923.9 μs | 565.06 μs | 471.85 μs |
