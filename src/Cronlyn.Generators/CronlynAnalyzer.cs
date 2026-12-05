using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Cronlyn.Generators;

/// <summary>CRN010 (invalid cron), CRN020 (CancellationToken not passed) and CRN031 (payload does not match the job). The generator reports CRN001 and CRN030.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CronlynAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic property: the name of the CancellationToken in scope.</summary>
    public const string TokenProperty = "Token";

    /// <summary>Diagnostic property: the parameter to name in the added argument, when it cannot be passed positionally.</summary>
    public const string ParameterProperty = "Parameter";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [CronlynDiagnostics.InvalidCron, CronlynDiagnostics.PassCancellationToken, CronlynDiagnostics.PayloadMismatch];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var jobBuilder = start.Compilation.GetTypeByMetadataName("Cronlyn.JobBuilder");
            var scheduler = start.Compilation.GetTypeByMetadataName("Cronlyn.IJobScheduler");
            var token = start.Compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
            if (jobBuilder is null || scheduler is null || token is null)
            {
                return; // Cronlyn is not referenced.
            }

            start.RegisterOperationAction(
                operation =>
                {
                    var invocation = (IInvocationOperation)operation.Operation;
                    CheckCron(operation, invocation, jobBuilder);
                    CheckPayload(operation, invocation, scheduler);
                    CheckCancellationToken(operation, invocation, token);
                },
                OperationKind.Invocation);
        });
    }

    private static void CheckCron(OperationAnalysisContext context, IInvocationOperation invocation, INamedTypeSymbol jobBuilder)
    {
        var method = invocation.TargetMethod;
        // RunOn(cron, ...) on JobBuilder<TPayload>, or the generic extension on any JobBuilder (its target is the static method).
        var applies = method.Name == "RunOn"
            && (InheritsFrom(method.ContainingType, jobBuilder) || method.ContainingType.ToDisplayString() == "Cronlyn.JobBuilderExtensions");
        var cron = applies ? invocation.Arguments.FirstOrDefault(a => a.Parameter?.Name == "cron") : null;
        if (cron?.Value.ConstantValue is { HasValue: true, Value: string expression } && CronCheck.Validate(expression) is { } error)
        {
            context.ReportDiagnostic(Diagnostic.Create(CronlynDiagnostics.InvalidCron, cron.Syntax.GetLocation(), error));
        }
    }

    private static void CheckPayload(OperationAnalysisContext context, IInvocationOperation invocation, INamedTypeSymbol scheduler)
    {
        var method = invocation.TargetMethod;
        if (method.Name is not ("EnqueueAsync" or "ScheduleAsync") || method.TypeArguments.Length != 1 || !Implements(method.ContainingType, scheduler)
            || method.TypeArguments[0] is not INamedTypeSymbol job)
        {
            return;
        }

        var argument = invocation.Arguments.FirstOrDefault(a => a.Parameter is { Name: "payload", Type.SpecialType: SpecialType.System_Object });
        var value = argument?.Value is IConversionOperation { IsImplicit: true } conversion ? conversion.Operand : argument?.Value;
        var expected = job.AllInterfaces
            .FirstOrDefault(i => PayloadJson.FullName(i.OriginalDefinition) is "Cronlyn.IJob`1" or "Cronlyn.IJob`2")
            ?.TypeArguments[0];
        if (value?.Type is not { } actual || expected is null || actual.SpecialType == SpecialType.System_Object
            || context.Compilation.ClassifyCommonConversion(actual, expected).IsImplicit)
        {
            return;
        }

        var name = job.GetAttributes()
            .FirstOrDefault(a => PayloadJson.FullName(a.AttributeClass) == "Cronlyn.CronlynJobAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string ?? job.Name;
        context.ReportDiagnostic(Diagnostic.Create(CronlynDiagnostics.PayloadMismatch, argument!.Syntax.GetLocation(),
            actual.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), name, expected.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static void CheckCancellationToken(OperationAnalysisContext context, IInvocationOperation invocation, INamedTypeSymbol token)
    {
        // Only inside a job, where the method running has a token to pass.
        if (context.ContainingSymbol is not IMethodSymbol member
            || !member.ContainingType.AllInterfaces.Any(i => PayloadJson.FullName(i.OriginalDefinition) is "Cronlyn.IJob" or "Cronlyn.IJob`1" or "Cronlyn.IJob`2")
            || member.Parameters.FirstOrDefault(p => SymbolEqualityComparer.Default.Equals(p.Type, token)) is not { } inScope
            || !IsAwaitable(invocation.TargetMethod.ReturnType))
        {
            return;
        }

        var method = invocation.TargetMethod;
        var properties = ImmutableDictionary<string, string?>.Empty.Add(TokenProperty, inScope.Name);
        var parameter = method.Parameters.FirstOrDefault(p => SymbolEqualityComparer.Default.Equals(p.Type, token));
        if (parameter is not null)
        {
            // The method accepts a token, and the call leaves it to its default value.
            if (invocation.Arguments.FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.Parameter, parameter)) is not { ArgumentKind: ArgumentKind.DefaultValue })
            {
                return;
            }

            var explicitArguments = invocation.Arguments.Where(a => a.ArgumentKind == ArgumentKind.Explicit).ToList();
            var positional = explicitArguments.Count == parameter.Ordinal && explicitArguments.All(a => a.Parameter!.Ordinal < parameter.Ordinal);
            if (!positional)
            {
                properties = properties.Add(ParameterProperty, parameter.Name);
            }
        }
        else if (!HasOverloadWithToken(method, token))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(CronlynDiagnostics.PassCancellationToken, invocation.Syntax.GetLocation(), properties));
    }

    /// <summary>An overload with the same parameters plus a trailing CancellationToken, such as <c>Task.Delay(int, CancellationToken)</c>.</summary>
    private static bool HasOverloadWithToken(IMethodSymbol method, INamedTypeSymbol token)
    {
        var original = method.ReducedFrom ?? method;
        return original.ContainingType.GetMembers(original.Name).OfType<IMethodSymbol>().Any(candidate =>
            candidate.IsStatic == original.IsStatic
            && candidate.Parameters.Length == original.Parameters.Length + 1
            && SymbolEqualityComparer.Default.Equals(candidate.Parameters.Last().Type, token)
            && candidate.TypeParameters.Length == original.TypeParameters.Length
            && candidate.Parameters.Zip(original.OriginalDefinition.Parameters, (a, b) => a.Type.ToDisplayString() == b.Type.ToDisplayString()).All(same => same));
    }

    private static bool IsAwaitable(ITypeSymbol type)
        => type.Name is "Task" or "ValueTask" or "IAsyncEnumerable" && type.ContainingNamespace?.ToDisplayString() is "System.Threading.Tasks" or "System.Collections.Generic";

    private static bool InheritsFrom(ITypeSymbol? type, INamedTypeSymbol baseType)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Implements(INamedTypeSymbol type, INamedTypeSymbol @interface)
        => SymbolEqualityComparer.Default.Equals(type, @interface) || type.AllInterfaces.Contains(@interface, SymbolEqualityComparer.Default);
}

/// <summary>Validates a cron expression the way Cronlyn reads it: 5 fields, or 6 with seconds first; or a macro such as <c>@daily</c>.</summary>
internal static class CronCheck
{
    private static readonly string[] Macros = ["@yearly", "@annually", "@monthly", "@weekly", "@daily", "@midnight", "@hourly", "@every_minute", "@every_second"];
    private static readonly string[] MonthNames = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];
    private static readonly string[] DayNames = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];

    /// <summary>Null when valid, else what is wrong: "hour must be 0-23".</summary>
    public static string? Validate(string expression)
    {
        var text = expression.Trim();
        if (text.StartsWith("@", System.StringComparison.Ordinal))
        {
            return Macros.Contains(text.ToLowerInvariant(), System.StringComparer.Ordinal) ? null : $"unknown macro '{text}'";
        }

        var fields = text.Split([' ', '\t'], System.StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length is not (5 or 6))
        {
            return "expected 5 fields, or 6 with seconds first";
        }

        var specs = new List<(string Name, int Min, int Max, string[]? Names)>
        {
            ("minute", 0, 59, null), ("hour", 0, 23, null), ("day of month", 1, 31, null), ("month", 1, 12, MonthNames), ("day of week", 0, 7, DayNames),
        };
        if (fields.Length == 6)
        {
            specs.Insert(0, ("second", 0, 59, null));
        }

        for (var i = 0; i < fields.Length; i++)
        {
            if (ValidateField(fields[i], specs[i]) is { } error)
            {
                return error;
            }
        }

        return null;
    }

    private static string? ValidateField(string field, (string Name, int Min, int Max, string[]? Names) spec)
    {
        var calendar = spec.Name is "day of month" or "day of week";
        foreach (var item in field.Split(','))
        {
            var parts = item.Split('/');
            if (parts.Length > 2 || (parts.Length == 2 && (!int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var step) || step <= 0)))
            {
                return $"{spec.Name} has an invalid value '{item}'";
            }

            var range = parts[0];
            if (range == "*" || (calendar && (range == "?" || range.Contains("L") || range.Contains("W") || range.Contains("#"))))
            {
                continue; // ponytail: L, W and # are left to the runtime parser.
            }

            foreach (var bound in range.Split('-'))
            {
                var value = spec.Names is not null && System.Array.IndexOf(spec.Names, bound.ToUpperInvariant()) is var index and >= 0
                    ? index + (spec.Name == "month" ? 1 : 0)
                    : int.TryParse(bound, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : (int?)null;
                if (value is null || range.Split('-').Length > 2)
                {
                    return $"{spec.Name} has an invalid value '{item}'";
                }

                if (value < spec.Min || value > spec.Max)
                {
                    return $"{spec.Name} must be {spec.Min}-{spec.Max}";
                }
            }
        }

        return null;
    }
}
