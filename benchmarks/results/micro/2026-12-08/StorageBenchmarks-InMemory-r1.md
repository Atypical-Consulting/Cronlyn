```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean         | Error         | StdDev        | Median       |
|------------------ |--------- |-------------:|--------------:|--------------:|-------------:|
| Enqueue           | InMemory |   1,459.5 ns |     167.96 ns |     148.89 ns |   1,391.2 ns |
| Claim             | InMemory | 395,118.2 ns | 365,532.46 ns | 341,919.29 ns | 259,032.1 ns |
| ClaimBatch        | InMemory | 115,417.2 ns |   8,036.47 ns |   7,517.32 ns | 115,069.2 ns |
| ClaimBatchTenants | InMemory | 273,668.5 ns |   9,586.48 ns |   8,967.20 ns | 271,741.7 ns |
| Complete          | InMemory |     947.4 ns |      76.29 ns |      63.71 ns |     945.0 ns |
| ClaimAndComplete  | InMemory | 120,188.5 ns |   5,916.69 ns |   5,244.99 ns | 122,336.7 ns |
