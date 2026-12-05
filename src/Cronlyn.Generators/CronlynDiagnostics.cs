using Microsoft.CodeAnalysis;

namespace Cronlyn.Generators;

/// <summary>The diagnostics listed in docs/reference.md. Messages must match the docs and the specs exactly.</summary>
public static class CronlynDiagnostics
{
    private const string Category = "Cronlyn";

    public static readonly DiagnosticDescriptor DuplicateJobName = new(
        "CRN001", "Duplicate job name", "Duplicate job name '{0}'", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateRegistrationMethod = new(
        "CRN002", "Duplicate job registration method", "Job classes {0} would generate the same method {1}: give them different class names", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidCron = new(
        "CRN010", "Invalid cron expression", "Invalid cron expression, {0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor PassCancellationToken = new(
        "CRN020", "Pass the CancellationToken", "Pass the CancellationToken to support timeouts and cancellation", Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor PayloadNotSerializable = new(
        "CRN030", "Payload type must be JSON serializable", "Payload type must be JSON serializable", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor PayloadMismatch = new(
        "CRN031", "Payload type does not match the job", "Payload type {0} does not match job '{1}', which expects {2}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);
}
