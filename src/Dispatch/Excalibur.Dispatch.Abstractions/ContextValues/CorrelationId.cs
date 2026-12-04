// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Messaging;


namespace Excalibur.Dispatch;

/// <summary>
/// Default implementation of <see cref="ICorrelationId" />.
/// </summary>
public sealed class CorrelationId : ICorrelationId, IEquatable<CorrelationId>
{
	/// <summary>
	/// The longest identifier every shipped store can hold whole.
	/// </summary>
	/// <remarks>
	/// Matches the narrowest column that persists a correlation identifier, so a value admitted here
	/// cannot be silently truncated by a provider later. Checked rather than trimmed: a truncated
	/// identifier reads downstream as though it were whole, and nothing there can tell that it is not.
	/// </remarks>
	public const int MaxLength = 64;

	/// <summary>
	/// Initializes a new instance of the <see cref="CorrelationId" /> class with the specified value.
	/// </summary>
	/// <param name="value"> The correlation identifier. </param>
	/// <exception cref="ArgumentException">
	/// <paramref name="value" /> is <see langword="null" />, empty, whitespace, longer than
	/// <see cref="MaxLength" /> characters, or carries a character outside printable ASCII.
	/// </exception>
	/// <remarks>
	/// This constructor throws, because a caller naming an identifier in code has made a mistake it can
	/// fix. For an identifier arriving from outside the process, use
	/// <see cref="FromInboundHeader(string?)" />, which cannot throw on a caller's input.
	/// </remarks>
	public CorrelationId(string value)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(value);

		if (!IsWellFormed(value))
		{
			throw new ArgumentException(
				$"Correlation identifier must be at most {MaxLength} characters of printable ASCII. " +
				"It is stored in a bounded column and carried in telemetry baggage, so an unbounded or " +
				"control-bearing value cannot be persisted or propagated whole.",
				nameof(value));
		}

		Value = value;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="CorrelationId" /> class with a generated value.
	/// </summary>
	public CorrelationId() => Value = NewValue();

	/// <summary>
	/// Generates an identifier for an operation that arrived without one.
	/// </summary>
	/// <returns> A fresh identifier, time-ordered. </returns>
	/// <remarks>
	/// UUIDv7 rather than <see cref="Guid.NewGuid" />: it is time-ordered, so identifiers generated in
	/// sequence land near each other in an index instead of scattering across it. One definition, so
	/// every generating path produces the same shape.
	/// </remarks>
	public static string NewValue() => Uuid7Extensions.GenerateGuid().ToString();

	/// <summary>
	/// Gets or sets the correlation identifier value.
	/// </summary>
	/// <value> The identifier correlating related operations. </value>
	public string Value { get; set; }

	/// <summary>
	/// Determines whether a value is usable as a correlation identifier.
	/// </summary>
	/// <param name="value"> The candidate identifier. </param>
	/// <returns>
	/// <see langword="true" /> when <paramref name="value" /> names something, is at most
	/// <see cref="MaxLength" /> characters, and is entirely printable ASCII.
	/// </returns>
	public static bool IsWellFormed([NotNullWhen(true)] string? value)
	{
		if (string.IsNullOrWhiteSpace(value) || value.Length > MaxLength)
		{
			return false;
		}

		foreach (var c in value)
		{
			// Printable ASCII only. A control character would be written into a log line and into
			// telemetry baggage, where it can terminate or reshape the surrounding record.
			if (c is < ' ' or > '~')
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Creates an identifier from a value that arrived from outside this process, preserving what the
	/// caller supplied and generating one only when there is nothing to preserve.
	/// </summary>
	/// <param name="candidate"> The inbound value, typically a request or message header. </param>
	/// <returns> The caller's identifier when it is usable; otherwise a generated one. </returns>
	/// <remarks>
	/// <para>
	/// <strong>This is the one definition of the trust-boundary policy, and every inbound producer uses
	/// it.</strong> Two web entry points previously implemented it separately and both got it wrong the
	/// same way: each parsed the header as a <see cref="Guid" /> and, on failure, returned a freshly
	/// generated one — so a caller's <c>order-abc-123</c> was replaced by an unrelated identifier with
	/// no error and no log, and the correlation chain broke at the edge.
	/// </para>
	/// <para>
	/// It does not throw. The input is untrusted and correlation is not a security decision, so an
	/// unusable value is ignored rather than failing the caller's request — throwing here would let
	/// anyone break an endpoint with a header. It is not truncated either, for the reason given on
	/// <see cref="MaxLength" />.
	/// </para>
	/// </remarks>
	public static CorrelationId FromInboundHeader(string? candidate) =>
		IsWellFormed(candidate) ? new CorrelationId(candidate) : new CorrelationId();

	/// <inheritdoc />
	public override string ToString() => Value;

	/// <summary>
	/// Determines whether this identifier equals another.
	/// </summary>
	/// <param name="other"> The identifier to compare with. </param>
	/// <returns> <see langword="true" /> when both carry the same value. </returns>
	public bool Equals(CorrelationId? other) =>
		other is not null
		&& (ReferenceEquals(this, other) || string.Equals(Value, other.Value, StringComparison.Ordinal));

	/// <summary>
	/// Determines whether this identifier equals another object.
	/// </summary>
	/// <param name="obj"> The object to compare with. </param>
	/// <returns> <see langword="true" /> when <paramref name="obj" /> is an equal identifier. </returns>
	public override bool Equals(object? obj) => obj is CorrelationId other && Equals(other);

	/// <summary>
	/// Returns a hash code for this identifier.
	/// </summary>
	/// <returns> A hash code derived from the value, compared ordinally. </returns>
	public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
}
