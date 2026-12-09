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
| Enqueue           | Redis    | 259.31 μs | 33.323 μs | 31.171 μs |
| Claim             | Redis    | 435.28 μs | 66.968 μs | 59.366 μs |
| ClaimBatch        | Redis    |  76.79 μs |  2.454 μs |  2.175 μs |
| ClaimBatchTenants | Redis    |  78.63 μs |  4.764 μs |  4.456 μs |
| Complete          | Redis    | 197.54 μs | 12.266 μs | 11.474 μs |
| ClaimAndComplete  | Redis    | 437.97 μs | 20.470 μs | 17.093 μs |
