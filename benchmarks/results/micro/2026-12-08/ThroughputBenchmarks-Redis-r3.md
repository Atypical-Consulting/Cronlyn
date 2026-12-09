```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M1 Max, 1 CPU, 10 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), Arm64 RyuJIT armv8.0-a

Job=storage  Toolchain=InProcessEmitToolchain  InvocationCount=1  
IterationCount=15  UnrollFactor=1  WarmupCount=3  

```
| Method    | Provider | Mean      | Error     | StdDev    |
|---------- |--------- |----------:|----------:|----------:|
| FirstRead | Redis    | 61.191 ms | 5.5233 ms | 5.1665 ms |
| NextRead  | Redis    |  2.302 ms | 0.2646 ms | 0.2475 ms |
