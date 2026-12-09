```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean        | Error      | StdDev      |
|------------------ |--------- |------------:|-----------:|------------:|
| Enqueue           | MySQL    |  3,128.3 μs |   747.5 μs |   662.63 μs |
| Claim             | MySQL    |  8,171.1 μs | 2,099.3 μs | 1,963.70 μs |
| ClaimBatch        | MySQL    |    686.5 μs |   106.5 μs |    94.44 μs |
| ClaimBatchTenants | MySQL    |    738.8 μs |   203.9 μs |   190.77 μs |
| Complete          | MySQL    |  4,721.2 μs | 1,485.8 μs | 1,240.72 μs |
| ClaimAndComplete  | MySQL    | 13,348.4 μs | 3,388.2 μs | 3,169.31 μs |
