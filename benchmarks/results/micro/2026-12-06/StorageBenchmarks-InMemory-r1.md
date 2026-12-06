```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method            | Provider | Mean         | Error       | StdDev      |
|------------------ |--------- |-------------:|------------:|------------:|
| Enqueue           | InMemory |   1,504.0 ns |    84.64 ns |    79.17 ns |
| Claim             | InMemory | 166,037.7 ns | 4,196.73 ns | 3,276.53 ns |
| ClaimBatch        | InMemory | 155,771.8 ns | 5,435.11 ns | 5,084.01 ns |
| ClaimBatchTenants | InMemory | 236,631.2 ns | 4,447.60 ns | 3,942.68 ns |
| Complete          | InMemory |     770.5 ns |    93.63 ns |    83.00 ns |
| ClaimAndComplete  | InMemory | 156,300.1 ns | 5,822.13 ns | 5,446.03 ns |
