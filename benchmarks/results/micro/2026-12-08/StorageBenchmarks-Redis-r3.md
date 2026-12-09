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
| Enqueue           | Redis    | 216.87 μs |  7.597 μs |  6.734 μs |
| Claim             | Redis    | 304.18 μs | 16.567 μs | 15.497 μs |
| ClaimBatch        | Redis    |  81.24 μs |  4.691 μs |  4.388 μs |
| ClaimBatchTenants | Redis    | 102.00 μs | 10.302 μs |  9.637 μs |
| Complete          | Redis    | 186.59 μs |  9.661 μs |  8.564 μs |
| ClaimAndComplete  | Redis    | 423.18 μs | 12.221 μs | 11.432 μs |
