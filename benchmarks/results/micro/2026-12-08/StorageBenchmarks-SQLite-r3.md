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
| Enqueue           | SQLite   | 287.9 μs | 26.32 μs | 24.62 μs |
| Claim             | SQLite   | 840.1 μs | 63.51 μs | 56.30 μs |
| ClaimBatch        | SQLite   | 174.7 μs | 12.24 μs | 10.85 μs |
| ClaimBatchTenants | SQLite   | 268.7 μs | 15.97 μs | 14.94 μs |
| Complete          | SQLite   | 249.0 μs | 14.74 μs | 13.79 μs |
| ClaimAndComplete  | SQLite   | 774.5 μs | 92.40 μs | 86.43 μs |
