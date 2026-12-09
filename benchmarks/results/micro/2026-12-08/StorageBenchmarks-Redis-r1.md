```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean      | Error     | StdDev    |
|------------------ |--------- |----------:|----------:|----------:|
| Enqueue           | Redis    | 217.50 μs |  9.915 μs |  8.790 μs |
| Claim             | Redis    | 322.04 μs | 27.753 μs | 24.603 μs |
| ClaimBatch        | Redis    |  87.15 μs |  6.557 μs |  5.813 μs |
| ClaimBatchTenants | Redis    |  91.18 μs |  8.641 μs |  8.083 μs |
| Complete          | Redis    | 234.44 μs | 45.600 μs | 42.654 μs |
| ClaimAndComplete  | Redis    | 426.89 μs | 17.093 μs | 15.152 μs |
