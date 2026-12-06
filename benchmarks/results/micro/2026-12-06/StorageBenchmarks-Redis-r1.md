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
| Enqueue           | Redis    | 212.83 μs | 12.317 μs | 11.521 μs |
| Claim             | Redis    | 290.35 μs |  9.937 μs |  8.298 μs |
| ClaimBatch        | Redis    |  77.47 μs |  4.194 μs |  3.923 μs |
| ClaimBatchTenants | Redis    |  87.45 μs | 11.520 μs | 10.776 μs |
| Complete          | Redis    | 178.49 μs |  5.721 μs |  5.351 μs |
| ClaimAndComplete  | Redis    | 412.68 μs | 21.389 μs | 20.007 μs |
