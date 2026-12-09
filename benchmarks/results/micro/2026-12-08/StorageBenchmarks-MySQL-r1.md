```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean        | Error       | StdDev      |
|------------------ |--------- |------------:|------------:|------------:|
| Enqueue           | MySQL    |  5,763.5 μs | 1,438.33 μs | 1,345.41 μs |
| Claim             | MySQL    |  8,768.1 μs | 1,904.83 μs | 1,781.78 μs |
| ClaimBatch        | MySQL    |    463.6 μs |   109.31 μs |   102.25 μs |
| ClaimBatchTenants | MySQL    |    599.4 μs |    79.55 μs |    74.41 μs |
| Complete          | MySQL    |  6,650.5 μs | 1,879.97 μs | 1,666.54 μs |
| ClaimAndComplete  | MySQL    | 13,886.4 μs | 3,232.63 μs | 2,865.64 μs |
