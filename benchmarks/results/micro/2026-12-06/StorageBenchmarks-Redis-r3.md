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
| Enqueue           | Redis    | 210.28 μs |  9.290 μs |  8.690 μs |
| Claim             | Redis    | 313.27 μs | 30.965 μs | 28.965 μs |
| ClaimBatch        | Redis    |  72.19 μs |  3.112 μs |  2.911 μs |
| ClaimBatchTenants | Redis    |  99.51 μs |  3.600 μs |  3.367 μs |
| Complete          | Redis    | 184.56 μs |  7.693 μs |  7.196 μs |
| ClaimAndComplete  | Redis    | 413.74 μs | 22.605 μs | 21.145 μs |
