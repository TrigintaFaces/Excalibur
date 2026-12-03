// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Excalibur.Dispatch.SourceGenerators.CodeFixes;

/// <summary>
/// Code fix for DISP007: replaces an assembly-scanning handler registration with the source-generated
/// <c>AddDiscoveredHandlers()</c> registration.
/// </summary>
/// <remarks>
/// The scan's arguments are dropped, because the generated registration takes none: it registers every
/// handler the generator found in the compilation. <c>using Excalibur.Dispatch.Configuration;</c>, the
/// namespace the generated method is emitted in, is added when the file does not already import it.
/// </remarks>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(UseDiscoveredHandlersCodeFixProvider))]
[Shared]
public sealed class UseDiscoveredHandlersCodeFixProvider : CodeFixProvider
{
	private const string DiagnosticId = "DISP007";
	private const string GeneratedMethodName = "AddDiscoveredHandlers";
	private const string GeneratedNamespace = "Excalibur.Dispatch.Configuration";
	private const string Title = "Use the generated AddDiscoveredHandlers() registration";

	/// <inheritdoc />
	public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(DiagnosticId);

	/// <inheritdoc />
	public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

	/// <inheritdoc />
	public override async Task RegisterCodeFixesAsync(CodeFixContext context)
	{
		var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
		if (root is null)
		{
			return;
		}

		var diagnostic = context.Diagnostics[0];
		var invocation = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true)
			.AncestorsAndSelf()
			.OfType<InvocationExpressionSyntax>()
			.FirstOrDefault();
		if (invocation?.Expression is not MemberAccessExpressionSyntax)
		{
			return;
		}

		context.RegisterCodeFix(
			CodeAction.Create(
				title: Title,
				createChangedDocument: ct => RewriteAsync(context.Document, root, invocation, ct),
				equivalenceKey: nameof(UseDiscoveredHandlersCodeFixProvider)),
			diagnostic);
	}

	private static Task<Document> RewriteAsync(
		Document document,
		SyntaxNode root,
		InvocationExpressionSyntax invocation,
		CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		var memberAccess = (MemberAccessExpressionSyntax)invocation.Expression;
		var replacement = invocation
			.WithExpression(memberAccess.WithName(
				SyntaxFactory.IdentifierName(GeneratedMethodName).WithTriviaFrom(memberAccess.Name)))
			.WithArgumentList(SyntaxFactory.ArgumentList().WithTriviaFrom(invocation.ArgumentList));

		var newRoot = root.ReplaceNode(invocation, replacement);

		if (newRoot is CompilationUnitSyntax unit
			&& !unit.Usings.Any(u => u.Name?.ToString() == GeneratedNamespace)
			&& !IsInsideNamespace(invocation, GeneratedNamespace))
		{
			// Reuse the file's own line ending so the fix does not mix CRLF into an LF file or the reverse.
			var endOfLine = unit.Usings.LastOrDefault()?.GetTrailingTrivia()
				.FirstOrDefault(t => t.IsKind(SyntaxKind.EndOfLineTrivia)) is { } existing && existing != default
				? existing
				: SyntaxFactory.ElasticCarriageReturnLineFeed;
			newRoot = unit.AddUsings(SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(GeneratedNamespace))
				.WithTrailingTrivia(endOfLine));
		}

		return Task.FromResult(document.WithSyntaxRoot(newRoot));
	}

	private static bool IsInsideNamespace(SyntaxNode node, string name) =>
		node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any(n =>
			n.Name.ToString() == name || n.Name.ToString().StartsWith(name + ".", System.StringComparison.Ordinal));
}
