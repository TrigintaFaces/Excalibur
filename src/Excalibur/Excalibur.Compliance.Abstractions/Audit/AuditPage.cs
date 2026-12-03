// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance;

/// <summary>
/// One page of an audit enumeration, and the token that continues it.
/// </summary>
/// <remarks>
/// <para>
/// <b>A SHORT PAGE IS NOT THE END.</b> Only an absent <see cref="NextPageToken"/> ends an enumeration. A
/// page may hold fewer records than were asked for — or none at all — and still carry a token, because a
/// store may have examined a stretch of its range that happened to hold nothing it could return. A caller
/// that stops on a short page truncates its own export silently, which is the defect this type exists to
/// remove, so do not infer the end from <see cref="Records"/>.
/// </para>
/// <para>
/// <b>What a full enumeration guarantees.</b> Walking from an absent token to an absent token returns
/// every record that satisfied the query, lay inside the caller's own partition, and was committed before
/// the first page was read — each exactly once. Records appended after that instant are not in the set,
/// and their absence is the contract rather than a miss: that is what lets an export say what it is
/// complete as of, and lets a later enumeration return the original set plus an enumerable delta. A
/// record deleted by retention part-way through an enumeration may be returned zero times.
/// </para>
/// <para>
/// <b>The token is opaque.</b> Keep it and present it; do not parse it, and do not construct one. It
/// binds the store, the query, the direction and the caller's partition, so a token presented to a
/// different enumeration is refused rather than silently answered.
/// </para>
/// </remarks>
/// <param name="Records">The records in this page, in the order the query asked for.</param>
/// <param name="NextPageToken">
/// The token that continues this enumeration, or <see langword="null"/> when the store has established
/// that the enumeration is exhausted.
/// </param>
public sealed record AuditPage(IReadOnlyList<AuditEvent> Records, string? NextPageToken)
{
	/// <summary>
	/// Gets the token that continues this enumeration, or <see langword="null"/> when the enumeration
	/// is exhausted.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A BLANK token is normalised to <see langword="null"/>, and that normalisation is load-bearing
	/// rather than tidiness. <c>IAuditStore</c> is a pluggable provider interface, so the value arrives
	/// from a consumer's implementation, and returning an empty string to mean "no more pages" is the
	/// natural choice for anyone who does not expect a null. Without this, every drain loop spelled
	/// <c>while (token is not null)</c> — ours and theirs — treats that empty string as a position and
	/// never terminates.
	/// </para>
	/// <para>
	/// Measured, not hypothesised: a fake store returning <c>""</c> drove a drain loop to <b>68 GB</b> of
	/// working set at 92% CPU over eighty minutes, with no exception, no timeout and no diagnostic. The
	/// only symptom was a machine out of memory. Normalising at the boundary the value enters is what
	/// makes the mistake inexpressible instead of merely unlikely — a guard in each loop would leave
	/// every consumer's own loop exposed.
	/// </para>
	/// </remarks>
	/// <value>An opaque continuation token, or <see langword="null"/>.</value>
	public string? NextPageToken
	{
		get => _nextPageToken;

		// Normalising in the ACCESSOR rather than in a property initializer is deliberate: an
		// initializer runs only for the primary constructor, so `page with { NextPageToken = "" }`
		// would bypass it -- and the copy path is how every provider builds its next page. Proven by
		// an arm that stayed RED against the initializer form while the five direct-construction arms
		// had already gone green.
		init => _nextPageToken = string.IsNullOrWhiteSpace(value) ? null : value;
	}

	// The field initializer covers the PRIMARY CONSTRUCTOR path and the init accessor covers the
	// `with` path. Both are needed: an explicitly declared property is not auto-assigned from the
	// positional parameter (the compiler says so -- CS8907 "parameter is unread"), and a property
	// initializer alone does not run on a copy. Each half was established by a failure, not by
	// reasoning: the accessor-only form would not compile, the initializer-only form left the
	// `with` arm RED.
	private readonly string? _nextPageToken =
		string.IsNullOrWhiteSpace(NextPageToken) ? null : NextPageToken;

	/// <summary>Gets an empty, exhausted page.</summary>
	/// <value>A page holding no records and no continuation.</value>
	public static AuditPage Empty { get; } = new([], null);

	/// <summary>
	/// Gets a value indicating whether a further page may exist.
	/// </summary>
	/// <value>
	/// <see langword="true"/> while <see cref="NextPageToken"/> is present.
	/// </value>
	/// <remarks>
	/// Provided so a caller's loop condition reads as the contract rather than as a null check, and so
	/// that the mistake this type guards against — stopping because a page was short — has no convenient
	/// spelling.
	/// </remarks>
	public bool HasMore => NextPageToken is not null;
}
