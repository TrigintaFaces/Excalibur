// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

namespace Excalibur.Dispatch;

/// <summary>
/// Default implementation of <see cref="ICausationId" />.
/// </summary>
public sealed class CausationId : ICausationId, IEquatable<CausationId>
{
	/// <summary>
	/// The longest identifier every shipped store can hold whole.
	/// </summary>
	/// <remarks> Matches <see cref="CorrelationId.MaxLength" />: a causation identifier is a correlation
	/// identifier belonging to the operation that caused this one, so it is stored the same way. </remarks>
	public const int MaxLength = CorrelationId.MaxLength;

	/// <summary>
	/// Initializes a new instance of the <see cref="CausationId" /> class with the specified value.
	/// </summary>
	/// <param name="value"> The causation identifier. </param>
	/// <exception cref="ArgumentException">
	/// <paramref name="value" /> is <see langword="null" />, empty, whitespace, longer than
	/// <see cref="MaxLength" /> characters, or carries a character outside printable ASCII.
	/// </exception>
	/// <remarks>
	/// This constructor throws, because a caller naming an identifier in code has made a mistake it can
	/// fix. For an identifier arriving from outside the process, use
	/// <see cref="FromInboundHeader(string?)" />.
	/// </remarks>
	public CausationId(string value)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(value);

		if (!IsWellFormed(value))
		{
			throw new ArgumentException(
				$"Causation identifier must be at most {MaxLength} characters of printable ASCII. " +
				"It is stored in a bounded column and carried in telemetry baggage, so an unbounded or " +
				"control-bearing value cannot be persisted or propagated whole.",
				nameof(value));
		}

		Value = value;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="CausationId" /> class with a generated value.
	/// </summary>
	/// <remarks>
	/// Delegates to <see cref="CorrelationId.NewValue" /> so there is one definition of what a generated
	/// identifier looks like. It generated inline here before, which is how the two drifted: this one used
	/// a random v4 identifier while the correlation path used a time-ordered one.
	/// </remarks>
	public CausationId() => Value = CorrelationId.NewValue();

	/// <summary>
	/// Gets or sets the causation identifier value.
	/// </summary>
	/// <value> The identifier linking the current operation to its cause. </value>
	public string Value { get; set; }

	/// <summary>
	/// Determines whether a value is usable as a causation identifier.
	/// </summary>
	/// <param name="value"> The candidate identifier. </param>
	/// <returns> <see langword="true" /> when the value is usable. </returns>
	public static bool IsWellFormed([NotNullWhen(true)] string? value) =>
		CorrelationId.IsWellFormed(value);

	/// <summary>
	/// Creates an identifier from a value that arrived from outside this process, or
	/// <see langword="null" /> when nothing was supplied.
	/// </summary>
	/// <param name="candidate"> The inbound value, typically a request or message header. </param>
	/// <returns>
	/// The caller's identifier when it is usable; otherwise <see langword="null" />.
	/// </returns>
	/// <remarks>
	/// <strong>Unlike <see cref="CorrelationId.FromInboundHeader(string?)" />, this returns
	/// <see langword="null" /> rather than generating.</strong> An absent correlation identifier means
	/// "this operation needs one", so generating is right. An absent causation identifier means "nothing
	/// caused this" — a generated one would assert a cause that does not exist and point at nothing.
	/// </remarks>
	public static CausationId? FromInboundHeader(string? candidate) =>
		IsWellFormed(candidate) ? new CausationId(candidate) : null;

	/// <inheritdoc />
	public override string ToString() => Value;

	/// <summary>
	/// Determines whether this identifier equals another.
	/// </summary>
	/// <param name="other"> The identifier to compare with. </param>
	/// <returns> <see langword="true" /> when both carry the same value. </returns>
	public bool Equals(CausationId? other) =>
		other is not null
		&& (ReferenceEquals(this, other) || string.Equals(Value, other.Value, StringComparison.Ordinal));

	/// <summary>
	/// Determines whether this identifier equals another object.
	/// </summary>
	/// <param name="obj"> The object to compare with. </param>
	/// <returns> <see langword="true" /> when <paramref name="obj" /> is an equal identifier. </returns>
	public override bool Equals(object? obj) => obj is CausationId other && Equals(other);

	/// <summary>
	/// Returns a hash code for this identifier.
	/// </summary>
	/// <returns> A hash code derived from the value, compared ordinally. </returns>
	public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
}
