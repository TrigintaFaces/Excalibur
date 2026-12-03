// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

namespace Excalibur.Dispatch.Routing;

/// <summary>
/// Result of routing evaluation containing both transport and endpoint decisions.
/// </summary>
/// <remarks>
/// <para>
/// The routing decision encapsulates the complete outcome of message routing,
/// including which transport (message bus) to use and which endpoints (services)
/// should receive the message.
/// </para>
/// <para>
/// A decision is produced only by <see cref="Success"/>, <see cref="Failure"/> and <see cref="Local"/>.
/// A success names a transport and carries no failure reason; a failure carries a reason and names no
/// transport. There is no public constructor and no settable member, so neither an object initializer
/// nor a <c>with</c> expression can build any other combination.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Creating a successful routing decision
/// var decision = RoutingDecision.Success(
///     transport: "rabbitmq",
///     endpoints: new[] { "billing-service", "inventory-service" },
///     matchedRules: new[] { "order-transport-rule", "order-endpoint-rule" });
///
/// // Creating a failure routing decision
/// var failed = RoutingDecision.Failure("No matching routing rules found");
///
/// // Checking the result
/// if (decision.IsSuccess)
/// {
///     Console.WriteLine($"Route to {decision.Transport} -> {string.Join(", ", decision.Endpoints)}");
/// }
/// </code>
/// </example>
public sealed record RoutingDecision
{
	private RoutingDecision(
		string transport,
		IReadOnlyList<string> endpoints,
		IReadOnlyList<string> matchedRules,
		string? failureReason)
	{
		Transport = transport;
		Endpoints = endpoints;
		MatchedRules = matchedRules;
		FailureReason = failureReason;
	}

	/// <summary>
	/// Gets the selected transport (e.g., "local", "rabbitmq", "kafka").
	/// </summary>
	/// <value>
	/// The transport name. Empty string indicates routing failure.
	/// </value>
	public string Transport { get; }

	/// <summary>
	/// Gets the target endpoints (e.g., "billing-service", "inventory-service").
	/// </summary>
	/// <value>
	/// A read-only list of endpoint names. May be empty for local-only routing, and is always empty for a
	/// failure.
	/// </value>
	public IReadOnlyList<string> Endpoints { get; }

	/// <summary>
	/// Gets a value indicating whether routing succeeded.
	/// </summary>
	/// <value>
	/// <see langword="true"/> if a transport was selected, in which case <see cref="FailureReason"/> is
	/// <see langword="null"/>; otherwise, <see langword="false"/>, in which case
	/// <see cref="FailureReason"/> says why and <see cref="Transport"/> is empty.
	/// </value>
	[MemberNotNullWhen(false, nameof(FailureReason))]
	public bool IsSuccess => FailureReason is null;

	/// <summary>
	/// Gets the failure reason if routing failed.
	/// </summary>
	/// <value>
	/// A description of why routing failed, or <see langword="null"/> if routing succeeded.
	/// </value>
	public string? FailureReason { get; }

	/// <summary>
	/// Gets the names of routing rules that matched (for diagnostics).
	/// </summary>
	/// <value>
	/// A read-only list of rule names that contributed to this routing decision.
	/// </value>
	public IReadOnlyList<string> MatchedRules { get; }

	/// <summary>
	/// Creates a successful routing decision.
	/// </summary>
	/// <param name="transport">The selected transport name.</param>
	/// <param name="endpoints">The target endpoint names.</param>
	/// <param name="matchedRules">Optional list of matched rule names for diagnostics.</param>
	/// <returns>A new <see cref="RoutingDecision"/> indicating success.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="transport"/> is null or empty.
	/// </exception>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="endpoints"/> is null.
	/// </exception>
	public static RoutingDecision Success(
		string transport,
		IReadOnlyList<string> endpoints,
		IReadOnlyList<string>? matchedRules = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(transport);
		ArgumentNullException.ThrowIfNull(endpoints);

		return new RoutingDecision(transport, endpoints, matchedRules ?? [], failureReason: null);
	}

	/// <summary>
	/// Creates a failed routing decision.
	/// </summary>
	/// <param name="reason">A description of why routing failed.</param>
	/// <returns>A new <see cref="RoutingDecision"/> indicating failure.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="reason"/> is null or empty.
	/// </exception>
	public static RoutingDecision Failure(string reason)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(reason);

		return new RoutingDecision(string.Empty, [], [], reason);
	}

	/// <summary>
	/// Gets a cached singleton for local-only routing (no transport, no endpoints).
	/// </summary>
	/// <remarks>
	/// Avoids allocating a new <see cref="RoutingDecision"/> record per dispatch
	/// for the common case of local-only message handling. Follows the
	/// <see cref="Task.CompletedTask"/> / <see cref="Array.Empty{T}"/> pattern
	/// of caching frequently-used immutable values.
	/// </remarks>
	public static RoutingDecision Local { get; } = new("local", [], [], failureReason: null);
}
