// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers.Text;
using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Excalibur.Compliance;

/// <summary>
/// Encodes and opens the opaque token that continues a paged audit enumeration.
/// </summary>
/// <remarks>
/// <para>
/// <b>Opaque to a consumer, self-describing to a store.</b> A caller receives a token as a string, keeps
/// it, and presents it to get the next page. It must not parse one: the moment a caller depends on what is
/// inside, the key shape becomes public surface and can never change. A store opens one so that it can
/// <b>refuse</b> — an audit query may tell a caller no, and may not tell it a falsehood.
/// </para>
/// <para>
/// <b>There is no "parse" without "check", by construction.</b> <see cref="TryOpen"/> takes the facts the
/// store resolved for ITSELF and returns the cursor only when every bound fact matches. A store cannot
/// read the cursor out of a token and then forget to validate it, because there is no member that returns
/// the cursor without validating. That matters most for the partition: a token is a serialized position
/// inside ONE tenant's result set, and a store that applied its cursor without checking the partition
/// against its own ambient context would have re-derived the tenant from caller input — the same fail-open
/// these stores already closed by refusing to read the tenant off the query.
/// </para>
/// <para>
/// <b>It is not signed, and does not need to be.</b> The ambient partition already bounds what the store
/// will read; the token's partition only has to MATCH the one the store resolved for itself. One
/// comparison, no key material, nothing to rotate or configure. Signing would add a key-management
/// obligation to buy a property the ambient bound already provides.
/// </para>
/// <para>
/// <b>What a token binds, and why each one matters.</b> The format version, so a future encoding is a
/// refusal rather than a misread. The store identity, so one store's token is never applied by another.
/// The predicate fingerprint, so a token cannot be carried to a different query and silently answer it —
/// and that fingerprint must be computed by the INNERMOST store, never by a decorator, because a
/// decorator that narrows the predicate serves a different query than the caller wrote. The direction, so
/// a token issued ascending cannot resume a descending walk. The partition, above. The watermark, which
/// closes the enumeration set so that records appended later are out of scope by construction rather than
/// missed. And the cursor itself.
/// </para>
/// <para>
/// <b>Encoding.</b> A version-prefixed delimited string over Base64Url, with no serializer anywhere in
/// the path. That is deliberate: this framework's differentiator is running trimmed and ahead-of-time
/// compiled, and a token needing a serializer is one more thing that must stay trim-safe forever.
/// Base64Url rather than Base64 so a token is safe in a URL or a header with no further escaping, and the
/// separator is a character Base64Url never produces, so it cannot occur inside an encoded field.
/// </para>
/// <para>
/// <b>This type exists for store implementors.</b> It is public because the audit store contract is
/// public: a third-party store must be able to issue and open tokens that behave exactly like the in-box
/// ones. An application has no reason to reference it, and a consumer that finds itself calling
/// <see cref="TryOpen"/> is doing something the contract does not ask of it.
/// </para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class AuditPageTokenCodec
{
	/// <summary>The only encoding version written, and the only one accepted.</summary>
	private const string Version = "v1";

	/// <summary>Separates encoded fields. Base64Url never produces it, so it cannot occur inside one.</summary>
	private const char Separator = '|';

	/// <summary>Stands in for an absent partition, which is distinct from a partition named empty.</summary>
	private const string NoPartition = "-";

	/// <summary>Field count of the current encoding, including the version.</summary>
	private const int FieldCount = 8;

	/// <summary>
	/// Computes a stable fingerprint of the FILTER a query describes, for binding into a token.
	/// </summary>
	/// <param name="query">The query whose filter is being fingerprinted.</param>
	/// <returns>A short, stable, opaque fingerprint.</returns>
	/// <remarks>
	/// <para>
	/// <b>Computed by the INNERMOST store, never by a decorator.</b> A decorator that narrows the filter —
	/// an authorization layer restricting which event types a role may see, for instance — serves a
	/// different query than the caller wrote. A fingerprint taken over the caller's query would therefore
	/// not match the one actually served, and a correct caller would have its own token refused on the
	/// second page. Taken at the leaf it also means a token is correctly refused when the caller's own
	/// authorization changes mid-enumeration: the enumeration they began no longer exists.
	/// </para>
	/// <para>
	/// <b>What is deliberately excluded.</b> The page size, because it is a hint a caller may legitimately
	/// change between pages; the token itself, obviously; and the direction, which the token binds
	/// separately so that a mismatch is distinguishable from a different filter. Everything that narrows
	/// WHICH records are in the enumeration is included — a field left out here is a field a token could
	/// be carried across, silently answering a different question.
	/// </para>
	/// <para>
	/// Enum collections are ordered before hashing, so two queries that differ only in the order they
	/// listed the same event types produce one fingerprint rather than refusing each other's tokens.
	/// Hashed rather than concatenated so the fingerprint stays short and reveals nothing about the
	/// filter; SHA-256 is used as a digest here and carries no security claim.
	/// </para>
	/// </remarks>
	public static string Fingerprint(AuditQuery query)
	{
		ArgumentNullException.ThrowIfNull(query);

		var builder = new StringBuilder();
		_ = builder.Append(query.StartDate?.UtcTicks.ToString(CultureInfo.InvariantCulture)).Append(Separator)
			.Append(query.EndDate?.UtcTicks.ToString(CultureInfo.InvariantCulture)).Append(Separator)
			.Append(Flatten(query.EventTypes)).Append(Separator)
			.Append(Flatten(query.Outcomes)).Append(Separator)
			.Append(query.ActorId).Append(Separator)
			.Append(query.ResourceId).Append(Separator)
			.Append(query.ResourceType).Append(Separator)
			.Append(((int?)query.MinimumClassification)?.ToString(CultureInfo.InvariantCulture)).Append(Separator)
			.Append(query.ApplicationName).Append(Separator)
			.Append(query.CorrelationId).Append(Separator)
			.Append(query.Action).Append(Separator)
			.Append(query.IpAddress);

		var digest = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
		return Base64Url.EncodeToString(digest.AsSpan(0, 16));
	}

	private static string Flatten<T>(IReadOnlyList<T>? values)
		where T : struct, Enum
	{
		if (values is null || values.Count == 0)
		{
			return string.Empty;
		}

		// Ordered so a caller listing the same set differently gets the same fingerprint. Converted via
		// the underlying integer rather than the name: no reflection, no culture, AOT-safe.
		var ordinals = new int[values.Count];
		for (var index = 0; index < values.Count; index++)
		{
			ordinals[index] = Convert.ToInt32(values[index], CultureInfo.InvariantCulture);
		}

		Array.Sort(ordinals);
		return string.Join(',', ordinals);
	}

	/// <summary>Formats the token that continues this enumeration.</summary>
	/// <param name="storeIdentity">The store issuing the token. Must be non-empty.</param>
	/// <param name="predicateFingerprint">
	/// A stable fingerprint of the query being served, computed by the innermost store.
	/// </param>
	/// <param name="descending">Whether the enumeration runs descending.</param>
	/// <param name="partition">The partition the enumeration is scoped to, or <see langword="null"/>.</param>
	/// <param name="watermark">The upper bound that closed the enumeration set at its first page.</param>
	/// <param name="lastTimestampTicks">The UTC ticks of the last record returned.</param>
	/// <param name="lastSequence">The sequence of the last record returned.</param>
	/// <remarks>
	/// <b>The cursor is the COMPOSITE, and it must be, because the sort is.</b> Records are ordered by
	/// timestamp first and sequence only as the tiebreaker, and a keyset cursor has to name the same key
	/// the sort uses or it skips records. Three records at (ts 10, seq 1), (ts 30, seq 2) and
	/// (ts 20, seq 3) sort ascending as the first, the third, the second; a page of two ends on sequence
	/// 3, and a cursor of "sequence greater than 3" then returns nothing and loses the record at ts 30
	/// entirely. The timestamp is caller-supplied, so a sequence running out of timestamp order is the
	/// ordinary case for any queued, retried or batched writer rather than an exotic one.
	/// </remarks>
	/// <returns>The opaque token to hand back to the caller.</returns>
	/// <exception cref="ArgumentException">
	/// <paramref name="storeIdentity"/> or <paramref name="predicateFingerprint"/> is null or whitespace.
	/// </exception>
	public static string Format(
		string storeIdentity,
		string predicateFingerprint,
		bool descending,
		string? partition,
		long watermark,
		long lastTimestampTicks,
		long lastSequence)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(storeIdentity);
		ArgumentException.ThrowIfNullOrWhiteSpace(predicateFingerprint);

		return string.Join(
			Separator,
			Version,
			Encode(storeIdentity),
			Encode(predicateFingerprint),
			descending ? "d" : "a",
			partition is null ? NoPartition : Encode(partition),
			watermark.ToString(CultureInfo.InvariantCulture),
			lastTimestampTicks.ToString(CultureInfo.InvariantCulture),
			lastSequence.ToString(CultureInfo.InvariantCulture));
	}

	/// <summary>
	/// Opens a token for this enumeration, yielding its cursor only when every bound fact matches.
	/// </summary>
	/// <param name="token">The token the caller presented.</param>
	/// <param name="storeIdentity">The identity of the store about to serve the page.</param>
	/// <param name="predicateFingerprint">The fingerprint of the query it is about to serve.</param>
	/// <param name="descending">The direction it is about to serve.</param>
	/// <param name="partition">
	/// The partition the store resolved from its OWN ambient context. Never a value taken from the
	/// caller: passing caller input here reintroduces the fail-open this parameter exists to close.
	/// </param>
	/// <param name="watermark">The watermark the token carried, when it was accepted.</param>
	/// <param name="lastTimestampTicks">The timestamp half of the cursor, when accepted.</param>
	/// <param name="lastSequence">The sequence half of the cursor, when accepted.</param>
	/// <returns>
	/// <see langword="true"/> when the token is well-formed AND belongs to this exact enumeration;
	/// otherwise <see langword="false"/>, with both out values zero.
	/// </returns>
	/// <remarks>
	/// A <see langword="false"/> return does not distinguish a malformed token from a well-formed one
	/// belonging elsewhere, and deliberately so: both are a caller presenting a token this enumeration
	/// cannot honour, both are answered the same way, and telling the caller which would describe the
	/// contents of a token the contract says is opaque.
	/// </remarks>
	public static bool TryOpen(
		string? token,
		string storeIdentity,
		string predicateFingerprint,
		bool descending,
		string? partition,
		out long watermark,
		out long lastTimestampTicks,
		out long lastSequence)
	{
		watermark = 0;
		lastTimestampTicks = 0;
		lastSequence = 0;

		if (string.IsNullOrWhiteSpace(token))
		{
			return false;
		}

		var parts = token.Split(Separator);
		if (parts.Length != FieldCount || !string.Equals(parts[0], Version, StringComparison.Ordinal))
		{
			return false;
		}

		if (!TryDecode(parts[1], out var tokenStore)
			|| !string.Equals(tokenStore, storeIdentity, StringComparison.Ordinal))
		{
			return false;
		}

		if (!TryDecode(parts[2], out var tokenFingerprint)
			|| !string.Equals(tokenFingerprint, predicateFingerprint, StringComparison.Ordinal))
		{
			return false;
		}

		var tokenDescending = string.Equals(parts[3], "d", StringComparison.Ordinal);
		if (!tokenDescending && !string.Equals(parts[3], "a", StringComparison.Ordinal))
		{
			return false;
		}

		if (tokenDescending != descending)
		{
			return false;
		}

		string? tokenPartition = null;
		if (!string.Equals(parts[4], NoPartition, StringComparison.Ordinal))
		{
			if (!TryDecode(parts[4], out var decoded))
			{
				return false;
			}

			tokenPartition = decoded;
		}

		// THE COMPARISON THAT MUST NEVER BE SKIPPED. It is inside this method rather than available
		// beside it so that "open the token" and "prove it is this tenant's token" are one act.
		if (!string.Equals(tokenPartition, partition, StringComparison.Ordinal))
		{
			return false;
		}

		if (!long.TryParse(parts[5], CultureInfo.InvariantCulture, out var parsedWatermark)
			|| !long.TryParse(parts[6], CultureInfo.InvariantCulture, out var parsedTicks)
			|| !long.TryParse(parts[7], CultureInfo.InvariantCulture, out var parsedSequence))
		{
			return false;
		}

		watermark = parsedWatermark;
		lastTimestampTicks = parsedTicks;
		lastSequence = parsedSequence;
		return true;
	}

	private static string Encode(string value) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(value));

	private static bool TryDecode(string value, out string decoded)
	{
		decoded = string.Empty;

		// THE IsValid GUARD IS NOT REDUNDANT WITH THE Try CALL BELOW, and removing it reintroduces a
		// thrown exception on a path whose whole contract is to return false. Base64Url.TryDecodeFromChars
		// THROWS FormatException on input that is not valid Base64Url -- measured, not assumed: a token
		// of the right shape carrying an invalid field raised it straight out of TryOpen. The Try prefix
		// covers a destination too small, not malformed input. A caller presenting a garbage token must
		// get a refusal it can act on, not an exception from a codec it is not supposed to know exists.
		if (!Base64Url.IsValid(value))
		{
			return false;
		}

		var buffer = new byte[Base64Url.GetMaxDecodedLength(value.Length)];
		if (!Base64Url.TryDecodeFromChars(value, buffer, out var written))
		{
			return false;
		}

		decoded = Encoding.UTF8.GetString(buffer, 0, written);
		return true;
	}
}
