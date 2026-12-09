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
| Enqueue           | InMemory |   1,524.5 ns |    233.12 ns |    218.06 ns |
| Claim             | InMemory | 129,537.8 ns | 32,460.35 ns | 25,342.91 ns |
| ClaimBatch        | InMemory | 115,997.6 ns |  5,049.99 ns |  4,723.77 ns |
| ClaimBatchTenants | InMemory | 271,498.5 ns |  6,364.75 ns |  5,953.59 ns |
| Complete          | InMemory |     619.2 ns |      7.30 ns |      6.83 ns |
| ClaimAndComplete  | InMemory | 117,748.8 ns |  6,213.05 ns |  5,811.69 ns |
