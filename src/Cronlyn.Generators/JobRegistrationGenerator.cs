using Microsoft.CodeAnalysis;

namespace Cronlyn.Generators;

/// <summary>
/// Emits one <c>Add&lt;ClassName&gt;Job(this CronlynBuilder, Action&lt;JobBuilder&lt;TPayload&gt;&gt;? configure = null)</c> per
/// <c>[CronlynJob]</c> class, calling <c>CronlynBuilder.AddJob&lt;TJob, TPayload&gt;(name, JsonTypeInfo&lt;TPayload&gt;, configure)</c>
/// with source-generated JSON metadata, and reports CRN001 for duplicate names. Skeleton: the GEN work package implements it.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class JobRegistrationGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
    }
}
