// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RepositoryChecks;

/// <summary>Binds documentation fragments as consumer code against real assembly references.</summary>
internal static class DocumentationApiRule
{
    /// <summary>Preserves all diagnostics; callers distinguish selected failures from contextual evidence.</summary>
    internal static (Diagnostic[] Selected, Diagnostic[] Context) Analyze(DocumentationBlock block, IEnumerable<DocumentationBlock> context, IEnumerable<MetadataReference> references, Project? generatorContext = null)
    {
        var selected = Parse(block, (CSharpParseOptions?)generatorContext?.ParseOptions);
        var trees = ContextTrees(block, context, selected);
        trees.AddRange(DocumentationConsumerContext.GlobalUsings(generatorContext));
        var options = (CSharpCompilationOptions?)generatorContext?.CompilationOptions ?? new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var kind = selected.GetRoot().ChildNodes().Any(node => node is GlobalStatementSyntax)
            ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary;
        if (kind == OutputKind.DynamicallyLinkedLibrary && options.OutputKind != kind)
        {
            options = options.WithMainTypeName(null);
        }

        var compilation = CSharpCompilation.Create("DocumentationConsumer", trees, references, options.WithOutputKind(kind));
        var evaluated = GeneratorValidation.UpdateCompilation(
            generatorContext, compilation, (CSharpParseOptions)selected.Options, out var generatorDiagnostics);
        var diagnostics = evaluated.GetDiagnostics().Concat(generatorDiagnostics).Where(diagnostic => diagnostic.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error).ToArray();
        return (diagnostics.Where(diagnostic => diagnostic.Location.SourceTree == selected).ToArray(),
            diagnostics.Where(diagnostic => diagnostic.Location.SourceTree != selected).ToArray());
    }

    private static List<SyntaxTree> ContextTrees(DocumentationBlock block, IEnumerable<DocumentationBlock> context, SyntaxTree selected)
    {
        var trees = new List<SyntaxTree> { selected };
        var names = selected.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Select(node => node.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
        var partials = PartialIdentities(selected.GetRoot());

        // A name already DECLARED is not declared a second time from context. A page may legitimately
        // show the same example type at several versions -- an event-versioning page declares its event
        // once per version, because that is what the page is about -- and admitting every declaration of
        // a referenced name compiled them together as duplicates. Seeded from the selected fence, so a
        // fence declaring its own type is never displaced by a context copy of it.
        var declared = DeclaredNames(selected.GetRoot());

        var candidates = NearestFirst(block, context)
            .Select(item => Parse(item, (CSharpParseOptions)selected.Options)).ToList();
        bool added;
        do
        {
            added = false;
            foreach (var candidate in candidates.ToArray())
            {
                var unit = (CompilationUnitSyntax)candidate.GetRoot();
                if (!PartialIdentities(unit).Overlaps(partials) && !unit.DescendantNodes().Any(node => (node is BaseTypeDeclarationSyntax type && names.Contains(type.Identifier.ValueText)) || (node is DelegateDeclarationSyntax declaration && names.Contains(declaration.Identifier.ValueText))))
                {
                    continue;
                }

                // Remove executable top-level examples. Preserve declarations in their original
                // namespace/import scopes; never hoist another fence's imports into this one.
                // Drop executable top-level examples, and drop each declaration whose name a NEARER
                // fence already bound. Filtering PER MEMBER rather than per fence is load-bearing: a
                // fence that declares one new type alongside two already-bound ones would otherwise be
                // admitted whole and drag those two in as duplicates, which is exactly how an
                // event-versioning page kept colliding with itself (CS0229 on every member).
                var declarations = unit.WithMembers(SyntaxFactory.List(unit.Members
                    .Where(member => member is not GlobalStatementSyntax
                        && !AlreadyBound(member, declared, partials))));
                var contributes = DeclaredNames(declarations);

                // Nothing survived the filter, so this fence has no reference left to contribute.
                if (!declarations.Members.Any())
                {
                    candidates.Remove(candidate);
                    added = true;
                    continue;
                }

                trees.Add(CSharpSyntaxTree.Create(declarations, (CSharpParseOptions)candidate.Options, candidate.FilePath));
                names.UnionWith(declarations.DescendantNodes().OfType<SimpleNameSyntax>().Select(node => node.Identifier.ValueText));
                partials.UnionWith(PartialIdentities(declarations));
                declared.UnionWith(contributes);
                candidates.Remove(candidate);
                added = true;
            }
        }
        while (added);

        return trees;
    }

    /// <summary>
    /// The same-file fences that may contribute context, nearest to <paramref name="block" /> first and
    /// preceding before following.
    /// </summary>
    /// <remarks>
    /// A snippet means the declaration shown just above it, which is how a reader resolves the page.
    /// Plain document order would bind the OLDEST version on every versioning page and then report its
    /// newest members as missing.
    /// <para>
    /// THIS IS SELF-POLICING, which is why it costs the gate nothing: if the author meant a declaration
    /// other than the nearest, the fence does not compile against the nearest one and the gate fires.
    /// What is given up is noticing two IDENTICAL declarations, and those cannot mislead a reader.
    /// </para>
    /// </remarks>
    private static IEnumerable<DocumentationBlock> NearestFirst(
        DocumentationBlock block,
        IEnumerable<DocumentationBlock> context) =>
        context.Where(item => !ReferenceEquals(item, block)
                && !string.Equals(item.Tier, "ignore", StringComparison.Ordinal)
                && string.Equals(item.File, block.File, StringComparison.Ordinal))
            .OrderBy(item => item.StartLine > block.StartLine ? 1 : 0)
            .ThenBy(item => Math.Abs(item.StartLine - block.StartLine));

    /// <summary>
    /// Whether a nearer fence already bound every name this member declares, so admitting it would add
    /// a duplicate definition rather than a reference.
    /// </summary>
    /// <remarks>
    /// A member that declares NOTHING -- a using, an attribute list -- is never "already bound" and is
    /// kept. A partial is exempt, because it is MEANT to span fences and its identity is matched
    /// namespace-qualified rather than by simple name.
    /// </remarks>
    private static bool AlreadyBound(
        MemberDeclarationSyntax member,
        HashSet<string> declared,
        HashSet<string> partials)
    {
        var names = DeclaredNames(member);
        return names.Count > 0
            && names.IsSubsetOf(declared)
            && !PartialIdentities(member).Overlaps(partials);
    }

    /// <summary>Every type or delegate name a fence declares, at any nesting depth.</summary>
    /// <remarks>
    /// Matched on the SIMPLE name deliberately. The duplicate this exists to prevent is two fences
    /// declaring the same example type in the same scope, which is what a page showing one type at
    /// several versions produces. A genuinely different type that merely shares a name lives in its own
    /// namespace, and those are kept apart by <see cref="PartialIdentities" /> and by the
    /// namespace-qualified arms in the suite.
    /// </remarks>
    private static HashSet<string> DeclaredNames(SyntaxNode root)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        // AndSelf, not DescendantNodes: this is called on a single MEMBER as well as on a whole
        // compilation unit, and for a member the declaration being asked about IS the node.
        foreach (var node in root.DescendantNodesAndSelf())
        {
            if (node is BaseTypeDeclarationSyntax type)
            {
                names.Add(type.Identifier.ValueText);
            }
            else if (node is DelegateDeclarationSyntax declaration)
            {
                names.Add(declaration.Identifier.ValueText);
            }
        }

        return names;
    }

    /// <summary>The namespace-qualified identity of every partial type a fence declares.</summary>
    /// <remarks>
    /// AndSelf, not DescendantNodes, for the same reason as <see cref="DeclaredNames" />: this is called
    /// on a single MEMBER by <see cref="AlreadyBound" /> as well as on a whole compilation unit, and for
    /// a member the partial declaration being asked about IS the node. With DescendantNodes a member's
    /// own identity was never in the set, so the partial exemption could not fire and a partial whose
    /// name a nearer fence had already bound was dropped -- taking its base list with it.
    /// </remarks>
    private static HashSet<string> PartialIdentities(SyntaxNode root) => root.DescendantNodesAndSelf().OfType<TypeDeclarationSyntax>()
        .Where(type => type.Modifiers.Any(SyntaxKind.PartialKeyword))
        .Select(PartialIdentity)
        .ToHashSet(StringComparer.Ordinal);

    private static string PartialIdentity(TypeDeclarationSyntax type)
    {
        var namespaces = type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse()
            .Select(scope => string.Concat(scope.Name.DescendantTokens().Select(token => token.ValueText)));
        var owners = type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse()
            .Select(owner => owner.Identifier.ValueText + "`" + (owner.TypeParameterList?.Parameters.Count ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return string.Join('.', namespaces) + "/" + string.Join('/', owners);
    }

    private static SyntaxTree Parse(DocumentationBlock block, CSharpParseOptions? options = null) => CSharpSyntaxTree.ParseText(
        block.Code, options ?? new CSharpParseOptions(LanguageVersion.Latest),
        block.File + ":" + block.StartLine.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
