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
| Enqueue           | SQLite   | 214.4 μs | 19.44 μs | 18.19 μs |
| Claim             | SQLite   | 852.4 μs | 70.91 μs | 66.33 μs |
| ClaimBatch        | SQLite   | 181.6 μs | 11.69 μs | 10.36 μs |
| ClaimBatchTenants | SQLite   | 256.2 μs | 15.01 μs | 13.31 μs |
| Complete          | SQLite   | 241.6 μs | 11.24 μs | 10.52 μs |
| ClaimAndComplete  | SQLite   | 726.6 μs | 63.75 μs | 59.64 μs |
