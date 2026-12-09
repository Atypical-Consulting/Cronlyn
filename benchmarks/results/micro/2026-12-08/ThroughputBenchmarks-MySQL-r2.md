```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method    | Provider | Mean       | Error      | StdDev     |
|---------- |--------- |-----------:|-----------:|-----------:|
| FirstRead | MySQL    | 216.561 ms | 13.1715 ms | 10.9988 ms |
| NextRead  | MySQL    |   6.229 ms |  0.6284 ms |  0.5247 ms |
