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
| Enqueue           | InMemory |   1,433.4 ns |     92.80 ns |     86.81 ns |
| Claim             | InMemory | 253,777.0 ns | 62,039.59 ns | 51,805.87 ns |
| ClaimBatch        | InMemory | 161,653.7 ns |  8,925.64 ns |  8,349.05 ns |
| ClaimBatchTenants | InMemory | 236,520.7 ns | 10,167.93 ns |  9,511.09 ns |
| Complete          | InMemory |     735.2 ns |    148.99 ns |    139.37 ns |
| ClaimAndComplete  | InMemory | 156,928.9 ns |  5,168.79 ns |  4,834.89 ns |
