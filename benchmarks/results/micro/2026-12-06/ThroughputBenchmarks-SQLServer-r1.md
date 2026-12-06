```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method    | Provider   | Mean       | Error     | StdDev    |
|---------- |----------- |-----------:|----------:|----------:|
| FirstRead | SQL Server | 221.186 ms | 16.228 ms | 14.386 ms |
| NextRead  | SQL Server |   6.992 ms |  1.838 ms |  1.719 ms |
