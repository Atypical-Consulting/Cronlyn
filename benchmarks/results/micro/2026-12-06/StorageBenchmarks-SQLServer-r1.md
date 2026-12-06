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
| Enqueue           | SQL Server | 3,129.6 μs |  93.42 μs |  78.01 μs |
| Claim             | SQL Server | 5,233.6 μs | 201.92 μs | 168.61 μs |
| ClaimBatch        | SQL Server |   639.1 μs | 112.29 μs |  99.54 μs |
| ClaimBatchTenants | SQL Server | 1,220.2 μs | 138.29 μs | 115.48 μs |
| Complete          | SQL Server | 4,644.5 μs | 268.22 μs | 237.77 μs |
| ClaimAndComplete  | SQL Server | 9,801.1 μs | 762.85 μs | 637.01 μs |
