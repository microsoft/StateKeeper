// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Microsoft.StateKeeper.Analyzers.Tests;

/// <summary>
/// Lightweight, 100% offline Roslyn analyzer test harness that compiles test snippets against
/// the runtime's already-loaded .NET 8 assemblies (no NuGet downloads at test time) and verifies
/// <c>{|ID:...|}</c> diagnostic spans.
/// </summary>
internal static class AnalyzerTestHarness
{
    private static readonly ImmutableArray<MetadataReference> RuntimeReferences = CreateRuntimeReferences();

    public static async Task VerifyAsync<TAnalyzer>(
        string markupSource,
        bool includeStateKeeperReference = true,
        DiagnosticSeverity expectedSeverity = DiagnosticSeverity.Error,
        string? expectedMessageSubstring = null)
        where TAnalyzer : DiagnosticAnalyzer, new()
    {
        var (source, expected) = ParseMarkup(markupSource);

        var syntaxTree = CSharpSyntaxTree.ParseText(
            source,
            CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest));

        var references = includeStateKeeperReference
            ? RuntimeReferences.Add(MetadataReference.CreateFromFile(typeof(AsyncLock<>).Assembly.Location))
            : RuntimeReferences;

        var compilation = CSharpCompilation.Create(
            assemblyName: "AnalyzerTestAssembly",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));

        // Fail fast if the test snippet itself has C# compile errors.
        var compilerErrors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        if (compilerErrors.Count > 0)
        {
            Assert.Fail("Test snippet failed to compile:\n" + string.Join("\n", compilerErrors));
        }

        var analyzer = new TAnalyzer();
        var compilationWithAnalyzers = compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(analyzer));
        var actualDiagnostics = (await compilationWithAnalyzers.GetAnalyzerDiagnosticsAsync())
            .OrderBy(d => d.Location.SourceSpan.Start)
            .ThenBy(d => d.Location.SourceSpan.End)
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToList();

        var expectedSorted = expected
            .OrderBy(e => e.Span.Start)
            .ThenBy(e => e.Span.End)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .ToList();

        if (expectedSorted.Count != actualDiagnostics.Count
            || !expectedSorted.Zip(actualDiagnostics).All(pair =>
                pair.First.Id == pair.Second.Id
                && pair.First.Span == pair.Second.Location.SourceSpan
                && pair.Second.Severity == expectedSeverity
                && (expectedMessageSubstring is null
                    || pair.Second.GetMessage(CultureInfo.InvariantCulture).Contains(expectedMessageSubstring, StringComparison.Ordinal))))
        {
            var sb = new StringBuilder();
            sb.AppendLine(CultureInfo.InvariantCulture, $"Diagnostic mismatch. Expected {expectedSorted.Count}, actual {actualDiagnostics.Count}.");
            sb.AppendLine("Expected:");
            foreach (var e in expectedSorted)
            {
                var lineSpan = syntaxTree.GetLineSpan(e.Span);
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {e.Id} ({expectedSeverity}) at {FormatLineSpan(lineSpan)}: `{source.AsSpan(e.Span.Start, e.Span.Length)}`");
            }

            sb.AppendLine("Actual:");
            foreach (var a in actualDiagnostics)
            {
                var lineSpan = a.Location.GetLineSpan();
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {a.Id} ({a.Severity}) at {FormatLineSpan(lineSpan)}: `{source.AsSpan(a.Location.SourceSpan.Start, a.Location.SourceSpan.Length)}` ({a.GetMessage(CultureInfo.InvariantCulture)})");
            }

            Assert.Fail(sb.ToString());
        }
    }

    private static (string Source, List<(string Id, TextSpan Span)> Expected) ParseMarkup(string markup)
    {
        var source = new StringBuilder(markup.Length);
        var expected = new List<(string Id, TextSpan Span)>();
        var openSpans = new Stack<(string Id, int Start)>();

        for (int i = 0; i < markup.Length; i++)
        {
            if (markup[i] == '{' && i + 1 < markup.Length && markup[i + 1] == '|')
            {
                int colon = markup.IndexOf(':', i + 2);
                if (colon > i + 2)
                {
                    var id = markup.Substring(i + 2, colon - (i + 2));
                    openSpans.Push((id, source.Length));
                    i = colon;
                    continue;
                }
            }

            if (markup[i] == '|' && i + 1 < markup.Length && markup[i + 1] == '}' && openSpans.Count > 0)
            {
                var (id, start) = openSpans.Pop();
                expected.Add((id, TextSpan.FromBounds(start, source.Length)));
                i++;
                continue;
            }

            source.Append(markup[i]);
        }

        if (openSpans.Count > 0)
        {
            Assert.Fail("Unclosed {|ID:...|} markup span in test source.");
        }

        return (source.ToString(), expected);
    }

    private static string FormatLineSpan(FileLinePositionSpan lineSpan)
    {
        var start = lineSpan.StartLinePosition;
        var end = lineSpan.EndLinePosition;
        return $"({start.Line + 1},{start.Character + 1})-({end.Line + 1},{end.Character + 1})";
    }

    private static ImmutableArray<MetadataReference> CreateRuntimeReferences()
    {
        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("TRUSTED_PLATFORM_ASSEMBLIES is not available.");

        var stateKeeperLocation = typeof(AsyncLock<>).Assembly.Location;
        var builder = ImmutableArray.CreateBuilder<MetadataReference>();

        foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(path, stateKeeperLocation, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            builder.Add(MetadataReference.CreateFromFile(path));
        }

        return builder.ToImmutable();
    }
}
