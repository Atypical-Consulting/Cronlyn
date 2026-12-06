```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean       | Error       | StdDev      |
|------------------ |--------- |-----------:|------------:|------------:|
| Enqueue           | MySQL    | 2,190.5 μs |   224.23 μs |   198.77 μs |
| Claim             | MySQL    | 3,602.8 μs |   100.56 μs |    83.98 μs |
| ClaimBatch        | MySQL    |   416.6 μs |    86.32 μs |    72.08 μs |
| ClaimBatchTenants | MySQL    |   538.4 μs |    63.13 μs |    52.72 μs |
| Complete          | MySQL    | 3,941.3 μs | 3,060.34 μs | 2,389.32 μs |
| ClaimAndComplete  | MySQL    | 6,431.3 μs |   342.92 μs |   320.77 μs |
