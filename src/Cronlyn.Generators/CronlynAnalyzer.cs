using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Cronlyn.Generators;

/// <summary>CRN010 (invalid cron, in RunOn or the Cron of a RecurringSchedule), CRN020 (CancellationToken not passed) and CRN031 (payload does not match the job). The generator reports CRN001 and CRN030.</summary>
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

            // new RecurringSchedule { Cron = "..." }, and schedule with { Cron = "..." }.
            if (start.Compilation.GetTypeByMetadataName("Cronlyn.RecurringSchedule") is { } recurringSchedule)
            {
                start.RegisterOperationAction(
                    operation =>
                    {
                        var assignment = (ISimpleAssignmentOperation)operation.Operation;
                        if (assignment.Target is IPropertyReferenceOperation { Property.Name: "Cron" } property
                            && SymbolEqualityComparer.Default.Equals(property.Property.ContainingType, recurringSchedule))
                        {
                            Report(operation, assignment.Value, assignment.Value.Syntax);
                        }
                    },
                    OperationKind.SimpleAssignment);
            }
        });
    }

    private static void Report(OperationAnalysisContext context, IOperation cron, SyntaxNode location)
    {
        if (cron.ConstantValue is { HasValue: true, Value: string expression } && CronCheck.Validate(expression) is { } error)
        {
            context.ReportDiagnostic(Diagnostic.Create(CronlynDiagnostics.InvalidCron, location.GetLocation(), error));
        }
    }

    private static void CheckCron(OperationAnalysisContext context, IInvocationOperation invocation, INamedTypeSymbol jobBuilder)
    {
        var method = invocation.TargetMethod;
        // RunOn(cron, ...) on JobBuilder<TPayload>, or the generic extension on any JobBuilder (its target is the static method).
        var applies = method.Name == "RunOn"
            && (InheritsFrom(method.ContainingType, jobBuilder) || method.ContainingType.ToDisplayString() == "Cronlyn.JobBuilderExtensions");
        if ((applies ? invocation.Arguments.FirstOrDefault(a => a.Parameter?.Name == "cron") : null) is { } cron)
        {
            Report(context, cron.Value, cron.Syntax);
        }
    }

    private static void CheckPayload(OperationAnalysisContext context, IInvocationOperation invocation, INamedTypeSymbol scheduler)
    {
        var method = invocation.TargetMethod;
        // A scheduler's EnqueueAsync<TJob>, ScheduleAsync<TJob> and AddOrUpdateRecurringAsync<TJob>, JobRequest.Create<TJob> for a batch, and AddToDbContextAsync<TJob>.
        var applies = method.Name is "EnqueueAsync" or "ScheduleAsync" or "AddOrUpdateRecurringAsync"
            ? Implements(method.ContainingType, scheduler)
            : (method.Name == "Create" && method.ContainingType.ToDisplayString() == "Cronlyn.JobRequest")
                || (method.Name == "AddToDbContextAsync" && method.ContainingType.ToDisplayString() == "Cronlyn.CronlynEntityFrameworkCoreExtensions");
        if (!applies || method.TypeArguments.Length != 1 || method.TypeArguments[0] is not INamedTypeSymbol job)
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
        foreach (var item in field.Split(','))
        {
            var special = item.StartsWith("H", System.StringComparison.Ordinal) ? ValidateHash(item, spec) : ValidateDay(item, spec);
            if (special is not null)
            {
                if (special.Length > 0)
                {
                    return special;
                }

                continue;
            }

            var parts = item.Split('/');
            if (parts.Length > 2 || (parts.Length == 2 && (!TryNumber(parts[1], out var step) || step <= 0)))
            {
                return Invalid(spec, item);
            }

            var range = parts[0];
            if (range == "*")
            {
                continue;
            }

            foreach (var bound in range.Split('-'))
            {
                var value = Value(bound, spec);
                if (value is null || range.Split('-').Length > 2)
                {
                    return Invalid(spec, item);
                }

                if (value < spec.Min || value > spec.Max)
                {
                    return OutOfRange(spec);
                }
            }
        }

        return null;
    }

    /// <summary><c>H</c>, <c>H/n</c>, <c>H(a-b)</c>, <c>H(a-b)/n</c>: "" when valid, else the error.</summary>
    private static string ValidateHash(string item, (string Name, int Min, int Max, string[]? Names) spec)
    {
        var rest = item.Substring(1);
        if (rest.StartsWith("(", System.StringComparison.Ordinal))
        {
            var close = rest.IndexOf(')');
            var bounds = close < 0 ? [] : rest.Substring(1, close - 1).Split('-');
            if (bounds.Length != 2 || Value(bounds[0], spec) is not { } from || Value(bounds[1], spec) is not { } to || from > to)
            {
                return Invalid(spec, item);
            }

            if (from < spec.Min || to > spec.Max)
            {
                return OutOfRange(spec);
            }

            rest = rest.Substring(close + 1);
        }

        return rest.Length == 0 || (rest.StartsWith("/", System.StringComparison.Ordinal) && TryNumber(rest.Substring(1), out var step) && step > 0)
            ? ""
            : Invalid(spec, item);
    }

    /// <summary>
    /// The calendar forms: <c>?</c>; in the day of month <c>L</c>, <c>LW</c>, <c>L-n</c> and <c>nW</c>; in the day of week <c>nL</c> and
    /// <c>n#k</c>. "" when valid, the error when malformed, null for any other item.
    /// </summary>
    private static string? ValidateDay(string item, (string Name, int Min, int Max, string[]? Names) spec)
    {
        switch (spec.Name)
        {
            case "day of month" when item is "?" or "L" or "LW":
            case "day of week" when item == "?":
                return "";
            case "day of month" when item.StartsWith("L-", System.StringComparison.Ordinal):
                return TryNumber(item.Substring(2), out var offset) && offset is >= 0 and <= 30 ? "" : Invalid(spec, item);
            case "day of month" when item.Length > 1 && item.EndsWith("W", System.StringComparison.Ordinal):
                return InRange(item.Substring(0, item.Length - 1), spec) ? "" : Invalid(spec, item);
            case "day of week" when item.Length > 1 && item.EndsWith("L", System.StringComparison.Ordinal):
                return InRange(item.Substring(0, item.Length - 1), spec) ? "" : Invalid(spec, item);
            case "day of week" when item.IndexOf('#') is var hash and > 0:
                return InRange(item.Substring(0, hash), spec) && TryNumber(item.Substring(hash + 1), out var nth) && nth is >= 1 and <= 5 ? "" : Invalid(spec, item);
            default:
                return null;
        }
    }

    private static bool InRange(string text, (string Name, int Min, int Max, string[]? Names) spec)
        => Value(text, spec) is { } value && value >= spec.Min && value <= spec.Max;

    private static int? Value(string text, (string Name, int Min, int Max, string[]? Names) spec)
        => spec.Names is not null && System.Array.IndexOf(spec.Names, text.ToUpperInvariant()) is var index and >= 0
            ? index + (spec.Name == "month" ? 1 : 0)
            : TryNumber(text, out var number) ? number : null;

    private static bool TryNumber(string text, out int number)
        => int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out number);

    private static string Invalid((string Name, int Min, int Max, string[]? Names) spec, string item) => $"{spec.Name} has an invalid value '{item}'";

    private static string OutOfRange((string Name, int Min, int Max, string[]? Names) spec) => $"{spec.Name} must be {spec.Min}-{spec.Max}";
}
