using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cronlyn.Generators;

/// <summary>CRN010, CRN020, CRN030 and CRN031. Skeleton: the GEN work package implements it.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CronlynAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(
        CronlynDiagnostics.InvalidCron,
        CronlynDiagnostics.PassCancellationToken,
        CronlynDiagnostics.PayloadNotSerializable,
        CronlynDiagnostics.PayloadMismatch);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
    }
}
