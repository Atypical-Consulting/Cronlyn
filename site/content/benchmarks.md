---
title: Benchmarks
description: BenchmarkDotNet results comparing Cronlyn with Hangfire, Quartz.NET and TickerQ, with the environment and the steps to reproduce them.
---
# Benchmarks

Cronlyn against Hangfire, Quartz.NET and TickerQ, measured with [BenchmarkDotNet](https://benchmarkdotnet.org). Each result names the storage, the machine and the commit it comes from. A number without those is not on this page.

## Results

<!-- RESULTS -->

## How to read them

- The suite is designed to run every library with its documented defaults, on the same storage engine and the same machine, one library at a time. The environment section lists what each published run actually used.
- Throughput counts jobs stored per second; latency is the time from enqueue to the start of a no-op job.
- A benchmark measures one scenario. Pick the scenario closest to your workload before drawing conclusions.

## How to reproduce

<div class="callout callout--warn"><p><strong>To be confirmed.</strong> The benchmark project is being written. The commands below show the intended shape; the project path will be updated when it lands.</p></div>

```bash
git clone https://github.com/Atypical-Consulting/Cronlyn.git
cd Cronlyn
docker compose -f benchmarks/docker-compose.yml up -d   # PostgreSQL, SQL Server, Redis
dotnet run -c Release --project benchmarks/Cronlyn.Benchmarks -- --filter '*'
```

BenchmarkDotNet writes its reports to `BenchmarkDotNet.Artifacts/`. The site reads `site/data/benchmarks.json`, one row per result. Example row, illustrative values:

```json
{
  "scenario": "Enqueue 10,000 jobs",
  "library": "Cronlyn",
  "storage": "PostgreSQL",
  "metric": "Throughput",
  "value": 1000,
  "unit": "jobs/s",
  "environment": "AMD Ryzen 9 7950X, 64 GB, Ubuntu 24.04, .NET 11.0.0, PostgreSQL 17",
  "date": "2026-12-04",
  "commit": "0123456789ab"
}
```
