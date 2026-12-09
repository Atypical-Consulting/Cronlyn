```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean        | Error      | StdDev     |
|------------------ |--------- |------------:|-----------:|-----------:|
| Enqueue           | MySQL    |  5,998.2 μs | 1,398.3 μs | 1,308.0 μs |
| Claim             | MySQL    |  8,742.7 μs | 2,034.8 μs | 1,903.4 μs |
| ClaimBatch        | MySQL    |    566.4 μs |   150.1 μs |   133.1 μs |
| ClaimBatchTenants | MySQL    |    665.2 μs |   207.8 μs |   184.2 μs |
| Complete          | MySQL    |  6,227.8 μs | 1,883.2 μs | 1,761.6 μs |
| ClaimAndComplete  | MySQL    | 14,716.9 μs | 3,169.1 μs | 2,964.4 μs |
