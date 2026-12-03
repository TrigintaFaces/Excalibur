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
/// Code fix for DISP009: makes a follow-up dispatch inside a handler a child of the message being handled.
/// </summary>
/// <remarks>
/// <c>context.CreateChildContext()</c> is inserted before the cancellation token, using the name of the
/// handler's own context parameter. <c>using Excalibur.Dispatch.Features;</c>, the namespace that declares
/// <c>CreateChildContext</c>, is added when the file does not already import it.
/// </remarks>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(DispatchThroughHandlerContextCodeFixProvider))]
[Shared]
public sealed class DispatchThroughHandlerContextCodeFixProvider : CodeFixProvider
{
	private const string DiagnosticId = "DISP009";
	private const string ContextParameterProperty = "ContextParameter";
	private const string ChildMethodName = "CreateChildContext";
	private const string ChildNamespace = "Excalibur.Dispatch.Features";
	private const string Title = "Dispatch as a child of the message being handled";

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
		if (!diagnostic.Properties.TryGetValue(ContextParameterProperty, out var parameterName) || parameterName is null)
		{
			return;
		}

		var invocation = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true)
			.AncestorsAndSelf()
			.OfType<InvocationExpressionSyntax>()
			.FirstOrDefault();
		if (invocation is null || invocation.ArgumentList.Arguments.Count == 0)
		{
			return;
		}

		context.RegisterCodeFix(
			CodeAction.Create(
				title: Title,
				createChangedDocument: ct => RewriteAsync(context.Document, root, invocation, parameterName, ct),
				equivalenceKey: nameof(DispatchThroughHandlerContextCodeFixProvider)),
			diagnostic);
	}

	private static Task<Document> RewriteAsync(
		Document document,
		SyntaxNode root,
		InvocationExpressionSyntax invocation,
		string parameterName,
		CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		var child = SyntaxFactory.Argument(
			SyntaxFactory.InvocationExpression(
				SyntaxFactory.MemberAccessExpression(
					SyntaxKind.SimpleMemberAccessExpression,
					SyntaxFactory.IdentifierName(parameterName),
					SyntaxFactory.IdentifierName(ChildMethodName))));

		// The cancellation token is the last argument of every form; the child context goes before it.
		var arguments = invocation.ArgumentList.Arguments;
		var last = arguments.Count - 1;
		var replacement = invocation.WithArgumentList(invocation.ArgumentList.WithArguments(
			arguments.Insert(last, child.WithLeadingTrivia(arguments[last].GetLeadingTrivia()))));

		var newRoot = root.ReplaceNode(invocation, replacement);

		if (newRoot is CompilationUnitSyntax unit
			&& !unit.Usings.Any(u => u.Name?.ToString() == ChildNamespace)
			&& !IsInsideNamespace(invocation, ChildNamespace))
		{
			// Reuse the file's own line ending so the fix does not mix CRLF into an LF file or the reverse.
			var endOfLine = unit.Usings.LastOrDefault()?.GetTrailingTrivia()
				.FirstOrDefault(t => t.IsKind(SyntaxKind.EndOfLineTrivia)) is { } existing && existing != default
				? existing
				: SyntaxFactory.ElasticCarriageReturnLineFeed;
			newRoot = unit.AddUsings(SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(ChildNamespace))
				.WithTrailingTrivia(endOfLine));
		}

		return Task.FromResult(document.WithSyntaxRoot(newRoot));
	}

	private static bool IsInsideNamespace(SyntaxNode node, string name) =>
		node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any(n =>
			n.Name.ToString() == name || n.Name.ToString().StartsWith(name + ".", System.StringComparison.Ordinal));
}
