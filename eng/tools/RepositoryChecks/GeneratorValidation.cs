// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace RepositoryChecks;

/// <summary>Checks generator load and execution diagnostics independently of ordinary compiler diagnostics.</summary>
internal static class GeneratorValidation
{
    /// <summary>Runs the evaluated generators against original source and refuses failures.</summary>
    /// <exception cref="InvalidOperationException">A generator cannot load or reports a warning or error.</exception>
    internal static async Task ValidateAsync(Project project, Compilation compilation, CancellationToken cancellationToken)
    {
        var generators = Discover(project);
        var generatedTrees = new List<SyntaxTree>();
        foreach (var document in await project.GetSourceGeneratedDocumentsAsync(cancellationToken).ConfigureAwait(false))
        {
            generatedTrees.Add(await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Missing generated syntax tree for {document.Name}."));
        }

        if (generators.Count == 0 && generatedTrees.Count == 0)
        {
            return;
        }

        var driver = CSharpGeneratorDriver.Create(
            generators,
            project.AnalyzerOptions.AdditionalFiles,
            (CSharpParseOptions?)project.ParseOptions,
            project.AnalyzerOptions.AnalyzerConfigOptionsProvider);
        var result = driver.RunGenerators(compilation.RemoveSyntaxTrees(generatedTrees), cancellationToken).GetRunResult();
        var diagnostics = result.Diagnostics.Where(diagnostic => diagnostic.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error).ToArray();
        if (diagnostics.Length != 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, diagnostics.Select(diagnostic => diagnostic.ToString())));
        }

        var originalOutputs = generatedTrees.Select(tree => tree.GetText(cancellationToken).ToString()).Order(StringComparer.Ordinal);
        var verifiedOutputs = result.GeneratedTrees.Select(tree => tree.GetText(cancellationToken).ToString()).Order(StringComparer.Ordinal);
        if (!originalOutputs.SequenceEqual(verifiedOutputs, StringComparer.Ordinal))
        {
            throw new InvalidOperationException("Generator validation produced different source from the compilation being audited.");
        }
    }

    /// <summary>Applies the actual consumer generator context before strict documentation diagnostics.</summary>
    internal static Compilation UpdateCompilation(Project? project, CSharpCompilation compilation, CSharpParseOptions options, out IEnumerable<Diagnostic> diagnostics)
    {
        diagnostics = [];
        if (project is null)
        {
            return compilation;
        }

        var driver = CSharpGeneratorDriver.Create(
            Discover(project), project.AnalyzerOptions.AdditionalFiles, options,
            project.AnalyzerOptions.AnalyzerConfigOptionsProvider);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var evaluated, out var generatedDiagnostics);
        diagnostics = generatedDiagnostics;
        return evaluated;
    }

    /// <summary>Loads generator instances without trusting cached discovery results.</summary>
    /// <exception cref="InvalidOperationException">A generator reference cannot be loaded.</exception>
    internal static List<ISourceGenerator> Discover(Project project)
    {
        var generators = new List<ISourceGenerator>();
        foreach (var reference in project.AnalyzerReferences)
        {
            if (reference is UnresolvedAnalyzerReference)
            {
                throw new InvalidOperationException($"Unresolved analyzer reference: {reference.FullPath}.");
            }

            var failures = new List<string>();

            // Describe the failure from every field the event carries, because Message alone is
            // routinely empty for some error codes -- and a refusal whose message is empty names
            // neither the analyzer nor the reason, so it cannot be acted on. Observed as a bare
            // "REFUSE:" with nothing after it.
            void OnLoadFailed(object? sender, AnalyzerLoadFailureEventArgs args) => failures.Add(
                string.Join(" :: ", new[]
                {
                    "analyzer load failed: " + reference.FullPath,
                    "error code " + args.ErrorCode.ToString(),
                    args.TypeName,
                    args.Message,
                    args.Exception?.GetType().Name,
                    args.Exception?.Message,
                }.Where(part => !string.IsNullOrWhiteSpace(part))));
            var freshReference = reference is AnalyzerFileReference original
                ? new AnalyzerFileReference(original.FullPath, new ExistingAnalyzerAssemblyLoader(original))
                : reference;
            var file = freshReference as AnalyzerFileReference;
            if (file is not null)
            {
                file.AnalyzerLoadFailed += OnLoadFailed;
            }

            try
            {
                generators.AddRange(freshReference.GetGenerators(project.Language));
            }
            finally
            {
                if (file is not null)
                {
                    file.AnalyzerLoadFailed -= OnLoadFailed;
                }
            }

            if (failures.Count != 0)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
            }
        }

        return generators;
    }
}
