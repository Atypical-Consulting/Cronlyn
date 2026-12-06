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
| Enqueue           | SQLite   | 251.3 μs | 11.01 μs | 10.30 μs |
| Claim             | SQLite   | 798.8 μs | 69.99 μs | 65.47 μs |
| ClaimBatch        | SQLite   | 153.1 μs | 12.95 μs | 12.11 μs |
| ClaimBatchTenants | SQLite   | 272.4 μs | 13.41 μs | 11.89 μs |
| Complete          | SQLite   | 270.0 μs | 19.88 μs | 18.60 μs |
| ClaimAndComplete  | SQLite   | 694.3 μs | 40.88 μs | 38.24 μs |
