```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean         | Error        | StdDev       |
|------------------ |--------- |-------------:|-------------:|-------------:|
| Enqueue           | InMemory |   1,372.5 ns |     57.37 ns |     53.66 ns |
| Claim             | InMemory | 125,940.8 ns | 32,065.71 ns | 25,034.80 ns |
| ClaimBatch        | InMemory | 116,040.3 ns |  5,412.94 ns |  5,063.26 ns |
| ClaimBatchTenants | InMemory | 267,326.8 ns |  5,630.00 ns |  4,990.85 ns |
| Complete          | InMemory |     640.6 ns |     42.16 ns |     37.37 ns |
| ClaimAndComplete  | InMemory | 114,809.9 ns |  3,904.36 ns |  3,652.14 ns |
