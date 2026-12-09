```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider   | Mean       | Error     | StdDev    |
|------------------ |----------- |-----------:|----------:|----------:|
| Enqueue           | PostgreSQL |   403.1 μs |  27.14 μs |  25.39 μs |
| Claim             | PostgreSQL | 1,102.8 μs | 130.05 μs | 121.65 μs |
| ClaimBatch        | PostgreSQL |   117.0 μs |   3.32 μs |   2.77 μs |
| ClaimBatchTenants | PostgreSQL |   317.0 μs |   5.49 μs |   4.86 μs |
| Complete          | PostgreSQL |   812.8 μs |  91.34 μs |  85.44 μs |
| ClaimAndComplete  | PostgreSQL | 1,791.1 μs | 114.63 μs |  95.73 μs |
