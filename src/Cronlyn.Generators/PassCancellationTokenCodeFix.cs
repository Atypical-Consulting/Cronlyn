using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cronlyn.Generators;

/// <summary>CRN020: adds the job's CancellationToken to the call.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(PassCancellationTokenCodeFix)), Shared]
public sealed class PassCancellationTokenCodeFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(CronlynDiagnostics.PassCancellationToken.Id);

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        foreach (var diagnostic in context.Diagnostics)
        {
            if (root?.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true).AncestorsAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault() is not { } invocation
                || !diagnostic.Properties.TryGetValue(CronlynAnalyzer.TokenProperty, out var token) || token is null)
            {
                continue;
            }

            var argument = SyntaxFactory.Argument(SyntaxFactory.IdentifierName(token));
            if (diagnostic.Properties.TryGetValue(CronlynAnalyzer.ParameterProperty, out var parameter) && parameter is not null)
            {
                argument = argument.WithNameColon(SyntaxFactory.NameColon(parameter));
            }

            context.RegisterCodeFix(
                CodeAction.Create(
                    $"Pass '{token}'",
                    _ => Task.FromResult(context.Document.WithSyntaxRoot(
                        root.ReplaceNode(invocation, invocation.WithArgumentList(invocation.ArgumentList.AddArguments(argument))))),
                    equivalenceKey: CronlynDiagnostics.PassCancellationToken.Id),
                diagnostic);
        }
    }
}
