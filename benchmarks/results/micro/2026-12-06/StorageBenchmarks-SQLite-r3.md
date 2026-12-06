```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean     | Error    | StdDev   |
|------------------ |--------- |---------:|---------:|---------:|
| Enqueue           | SQLite   | 244.7 μs |  9.73 μs |  8.63 μs |
| Claim             | SQLite   | 727.0 μs | 86.68 μs | 81.08 μs |
| ClaimBatch        | SQLite   | 163.0 μs | 12.31 μs | 10.91 μs |
| ClaimBatchTenants | SQLite   | 268.7 μs | 15.64 μs | 14.63 μs |
| Complete          | SQLite   | 239.8 μs |  8.53 μs |  7.56 μs |
| ClaimAndComplete  | SQLite   | 669.3 μs | 12.29 μs | 10.90 μs |
