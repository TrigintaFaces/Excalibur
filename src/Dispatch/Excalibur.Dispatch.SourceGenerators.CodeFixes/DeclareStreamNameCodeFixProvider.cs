// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;
using System.Composition;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Excalibur.Dispatch.SourceGenerators.CodeFixes;

/// <summary>
/// Code fix for DISP010: declares <c>[StreamName]</c> on an aggregate that has none, suggesting a name
/// derived from the class.
/// </summary>
/// <remarks>
/// <para>
/// The suggestion is a starting point the author is expected to read, not a value the framework stands
/// behind, and the distinction is the reason a fix is offered where a DEFAULT is refused. A default would
/// be resolved from the type at run time, so renaming the class would re-address the stream and leave the
/// events already written unreachable. A fix writes a LITERAL into the source, and a literal does not
/// move when the class is renamed: the hazard is in the derivation being repeated, never in the name
/// having once been derived.
/// </para>
/// <para>
/// The derived name strips a trailing <c>Aggregate</c> and lower-cases the first letter, so
/// <c>OrderAggregate</c> is offered as <c>order</c>. Any name is as good as any other to the store, and
/// the author sees the inserted literal in their own diff.
/// </para>
/// </remarks>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(DeclareStreamNameCodeFixProvider))]
[Shared]
public sealed class DeclareStreamNameCodeFixProvider : CodeFixProvider
{
	private const string DiagnosticId = "DISP010";
	private const string AttributeName = "StreamName";
	private const string AttributeNamespace = "Excalibur.Domain.Model";
	private const string AggregateSuffix = "Aggregate";

	// Mirrors StreamNameAttribute.MaxLength. The attribute lives in Excalibur.Domain, which a Dispatch
	// code fix does not reference -- an analyzer package names consumer types by metadata string, never
	// by reference -- so the value is restated here. The arm that pins the two together is in the tests.
	private const int MaxStreamNameLength = 256;

	/// <inheritdoc />
	public override ImmutableArray<string> FixableDiagnosticIds { get; } = [DiagnosticId];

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

		var declaration = root.FindNode(context.Diagnostics[0].Location.SourceSpan, getInnermostNodeForTie: true)
			.AncestorsAndSelf()
			.OfType<ClassDeclarationSyntax>()
			.FirstOrDefault();

		if (declaration is null)
		{
			return;
		}

		var suggested = DeriveName(declaration.Identifier.ValueText);
		if (suggested is null)
		{
			// Nothing valid could be derived, so no fix is offered and the diagnostic stands. Offering a
			// name the attribute's constructor would reject turns a warning into a build error, and
			// offering an unrelated placeholder would be a name the author did not choose sitting in a
			// position where it is permanent.
			return;
		}

		context.RegisterCodeFix(
			CodeAction.Create(
				$"Declare [StreamName(\"{suggested}\")]",
				cancellationToken => DeclareAsync(context.Document, declaration, suggested, cancellationToken),
				equivalenceKey: nameof(DeclareStreamNameCodeFixProvider)),
			context.Diagnostics[0]);
	}

	/// <summary>
	/// Derives the suggested stream name from an aggregate's class name.
	/// </summary>
	/// <param name="className">The aggregate's identifier.</param>
	/// <returns>
	/// A name that satisfies the attribute's own validation, or <see langword="null"/> when none can be
	/// derived from this identifier.
	/// </returns>
	/// <remarks>
	/// Kept internal rather than private so its boundary cases are asserted directly. A suggestion the
	/// attribute's constructor would reject turns one diagnostic into a build error, which is strictly
	/// worse than the diagnostic, so the null cases matter more here than the ordinary one. A C#
	/// identifier may be entirely non-ASCII, and the attribute admits ASCII letters and digits only.
	/// </remarks>
	internal static string? DeriveName(string className)
	{
		var trimmed = className;

		// A class named exactly "Aggregate" keeps its name: stripping the suffix would leave nothing, and
		// an empty value is refused by the attribute.
		if (trimmed.Length > AggregateSuffix.Length
			&& trimmed.EndsWith(AggregateSuffix, StringComparison.Ordinal))
		{
			trimmed = trimmed.Substring(0, trimmed.Length - AggregateSuffix.Length);
		}

		var kept = new StringBuilder(trimmed.Length);
		foreach (var character in trimmed)
		{
			// A LETTER OR DIGIT THAT IS NOT ASCII ABANDONS THE DERIVATION, rather than being dropped.
			// Dropping punctuation is harmless -- Order_Line derives orderLine, which is the name the
			// author would have written. Dropping an accented or non-Latin letter MANGLES the word:
			// Uenicoede-with-diacritics would derive "ncd", which is valid, meaningless, and looks
			// plausible enough in a list of fixes to be accepted without being read. A permanent name
			// chosen that way is worse than no suggestion, so none is offered.
			if (char.IsLetterOrDigit(character))
			{
				if (character >= 128)
				{
					return null;
				}

				_ = kept.Append(character);
			}
		}

		// Empty, or longer than the attribute admits. Truncating would satisfy the length rule and hand
		// back a name whose relationship to the class is cut off mid-word, so neither is offered: the
		// author is asked for a name instead of given a bad one.
		if (kept.Length is 0 or > MaxStreamNameLength)
		{
			return null;
		}

		kept[0] = char.ToLower(kept[0], CultureInfo.InvariantCulture);
		return kept.ToString();
	}

	private static async Task<Document> DeclareAsync(
		Document document,
		ClassDeclarationSyntax declaration,
		string name,
		CancellationToken cancellationToken)
	{
		var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
		if (root is null)
		{
			return document;
		}

		var attribute = SyntaxFactory.Attribute(
			SyntaxFactory.ParseName(AttributeName),
			SyntaxFactory.AttributeArgumentList(
				SyntaxFactory.SingletonSeparatedList(
					SyntaxFactory.AttributeArgument(
						SyntaxFactory.LiteralExpression(
							SyntaxKind.StringLiteralExpression,
							SyntaxFactory.Literal(name))))));

		// The attribute list takes the declaration's own leading trivia -- its doc comment and
		// indentation -- so the attribute lands above the comment rather than between it and the class.
		var list = SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(attribute))
			.WithLeadingTrivia(declaration.GetLeadingTrivia())
			.WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed);

		var updated = declaration
			.WithAttributeLists(declaration.AttributeLists.Insert(0, list))
			.WithLeadingTrivia(SyntaxFactory.ElasticMarker);

		var newRoot = root.ReplaceNode(declaration, updated);
		newRoot = AddUsingIfMissing(newRoot);

		return document.WithSyntaxRoot(newRoot);
	}

	private static SyntaxNode AddUsingIfMissing(SyntaxNode root)
	{
		if (root is not CompilationUnitSyntax unit)
		{
			return root;
		}

		// A file-scoped or block namespace may carry the using instead of the compilation unit, so both
		// are inspected before one is added.
		var declared = unit.Usings
			.Concat(unit.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().SelectMany(ns => ns.Usings))
			.Any(u => u.Name?.ToString() == AttributeNamespace);

		if (declared)
		{
			return root;
		}

		var directive = SyntaxFactory
			.UsingDirective(SyntaxFactory.ParseName(AttributeNamespace))
			.WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed);

		return unit.AddUsings(directive);
	}
}
