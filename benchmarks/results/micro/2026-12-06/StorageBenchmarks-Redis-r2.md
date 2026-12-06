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
| Enqueue           | Redis    | 204.28 μs |  4.461 μs |  4.173 μs |
| Claim             | Redis    | 298.14 μs | 11.395 μs |  9.515 μs |
| ClaimBatch        | Redis    |  78.59 μs |  4.463 μs |  3.956 μs |
| ClaimBatchTenants | Redis    |  97.18 μs |  4.217 μs |  3.521 μs |
| Complete          | Redis    | 184.36 μs |  9.979 μs |  8.846 μs |
| ClaimAndComplete  | Redis    | 411.46 μs | 21.561 μs | 19.113 μs |
