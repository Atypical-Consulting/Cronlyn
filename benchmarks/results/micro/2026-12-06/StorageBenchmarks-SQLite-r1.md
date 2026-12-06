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
| Enqueue           | SQLite   | 211.5 μs | 18.75 μs | 17.53 μs |
| Claim             | SQLite   | 817.5 μs | 40.47 μs | 37.86 μs |
| ClaimBatch        | SQLite   | 176.5 μs | 11.25 μs | 10.52 μs |
| ClaimBatchTenants | SQLite   | 259.9 μs | 12.70 μs | 11.26 μs |
| Complete          | SQLite   | 249.1 μs | 12.82 μs | 11.37 μs |
| ClaimAndComplete  | SQLite   | 665.7 μs | 15.78 μs | 13.99 μs |
