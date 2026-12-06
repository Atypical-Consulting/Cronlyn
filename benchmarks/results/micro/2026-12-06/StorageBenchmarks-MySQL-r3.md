```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean       | Error       | StdDev      |
|------------------ |--------- |-----------:|------------:|------------:|
| Enqueue           | MySQL    | 2,330.4 μs |    83.95 μs |    74.42 μs |
| Claim             | MySQL    | 3,587.5 μs |   258.96 μs |   229.56 μs |
| ClaimBatch        | MySQL    |   431.4 μs |    84.85 μs |    79.37 μs |
| ClaimBatchTenants | MySQL    |   535.7 μs |    55.24 μs |    51.68 μs |
| Complete          | MySQL    | 3,504.3 μs | 1,937.66 μs | 1,512.80 μs |
| ClaimAndComplete  | MySQL    | 7,413.5 μs |   370.95 μs |   346.98 μs |
