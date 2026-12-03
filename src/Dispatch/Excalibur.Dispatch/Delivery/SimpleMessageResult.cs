// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch.Routing;
using Excalibur.Dispatch.Validation;

namespace Excalibur.Dispatch.Delivery;

/// <summary>
/// Simple implementation of IMessageResult (non-generic).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Framework type available for consumer instantiation scenarios")]
internal sealed class SimpleMessageResult : IMessageResult
{
	public static readonly IMessageResult SuccessResult = new SimpleMessageResult(MessageDisposition.Handled);
	public static readonly IMessageResult SuccessFromCacheResult = new SimpleMessageResult(MessageDisposition.ServedFromCache);

	/// <summary>
	/// The result of an action carrying an untyped response: the success singleton for <see langword="null" />, otherwise a
	/// success result carrying the response.
	/// </summary>
	/// <param name="response"> The response. </param>
	/// <returns> The result. </returns>
	internal static IMessageResult FromResponse(object? response) =>
		response is null
			? SuccessResult
			: new SimpleSuccessMessageResultOfT<object?>(response, MessageDisposition.Handled);

	private SimpleMessageResult(MessageDisposition disposition)
	{
		Disposition = disposition;
	}

	/// <inheritdoc/>
	public bool Succeeded { get; } = true;

	/// <inheritdoc/>
	public IMessageProblemDetails? ProblemDetails => null;

	public static RoutingDecision? RoutingDecision => null;

	public static IValidationResult? ValidationResult => null;

	public static IAuthorizationResult? AuthorizationResult => null;

	/// <inheritdoc/>
	public MessageDisposition Disposition { get; }

	// MA0041: Property must remain instance member to implement IMessageResult interface.
#pragma warning disable MA0041

	/// <summary>
	/// Gets the error message when the operation fails, or null when successful.
	/// </summary>
	/// <value>The current <see cref="ErrorMessage"/> value.</value>
	public string? ErrorMessage => ProblemDetails?.Detail;

#pragma warning restore MA0041

	/// <summary>
	/// Kept for backward compatibility.
	/// </summary>
	public bool Success => Succeeded;

	public string? Error => ProblemDetails?.Detail;

	// Explicit interface implementations for compatibility with Excalibur.Dispatch

	/// <inheritdoc/>
	object? IMessageResult.ValidationResult => ValidationResult;

	/// <inheritdoc/>
	object? IMessageResult.AuthorizationResult => AuthorizationResult;
}
