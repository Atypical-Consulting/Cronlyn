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
| Enqueue           | InMemory |   1,259.2 ns |     33.10 ns |     29.34 ns |
| Claim             | InMemory | 170,336.0 ns | 20,160.88 ns | 15,740.29 ns |
| ClaimBatch        | InMemory | 155,142.4 ns |  7,415.16 ns |  6,936.14 ns |
| ClaimBatchTenants | InMemory | 233,750.5 ns |  3,830.84 ns |  3,395.94 ns |
| Complete          | InMemory |     678.3 ns |     62.69 ns |     55.57 ns |
| ClaimAndComplete  | InMemory | 157,682.0 ns |  6,104.39 ns |  5,710.05 ns |
