```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean     | Error     | StdDev   |
|------------------ |--------- |---------:|----------:|---------:|
| Enqueue           | SQLite   | 224.2 μs |  14.85 μs | 13.89 μs |
| Claim             | SQLite   | 921.0 μs | 102.07 μs | 95.48 μs |
| ClaimBatch        | SQLite   | 172.4 μs |  10.54 μs |  9.86 μs |
| ClaimBatchTenants | SQLite   | 252.2 μs |  16.83 μs | 15.74 μs |
| Complete          | SQLite   | 244.1 μs |  10.29 μs |  9.62 μs |
| ClaimAndComplete  | SQLite   | 739.6 μs |  34.81 μs | 32.56 μs |
