; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
CRN001 | Cronlyn | Error | Duplicate job name
CRN002 | Cronlyn | Error | Duplicate job registration method
CRN010 | Cronlyn | Error | Invalid cron expression
CRN020 | Cronlyn | Warning | Pass the CancellationToken
CRN030 | Cronlyn | Error | Payload type must be JSON serializable
CRN031 | Cronlyn | Error | Payload type does not match the job
