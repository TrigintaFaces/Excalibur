// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>
/// The result of a typed dispatch: the response value, typed, and how it was produced.
/// </summary>
/// <typeparam name="T"> The response type. </typeparam>
/// <remarks>
/// <para>
/// A value type, so a dispatch that completes successfully and synchronously allocates no result object and
/// does not box a value-type response. Failure, cache and metadata details travel on an optional
/// <see cref="IMessageResult{T}" /> that is <see langword="null" /> on the plain success path.
/// </para>
/// <para>
/// <c>default(MessageResult&lt;T&gt;)</c> is a failed result with no error message. Converting the struct to
/// <see cref="IMessageResult{T}" /> boxes it.
/// </para>
/// </remarks>
public readonly struct MessageResult<T> : IMessageResult<T>, IEquatable<MessageResult<T>>
{
	private readonly IMessageResult<T>? _details;
	private readonly T? _value;
	private readonly bool _succeeded;

	/// <summary>
	/// Initializes a successful, handled result carrying <paramref name="value" />.
	/// </summary>
	/// <param name="value"> The response value. </param>
	public MessageResult(T? value)
	{
		_value = value;
		_succeeded = true;
		_details = null;
	}

	/// <summary>
	/// Initializes a result that reports everything <paramref name="result" /> reports.
	/// </summary>
	/// <param name="result"> The result to carry. </param>
	public MessageResult(IMessageResult<T> result)
	{
		ArgumentNullException.ThrowIfNull(result);
		_details = result;
		_value = result.ReturnValue;
		_succeeded = result.Succeeded;
	}

	/// <inheritdoc />
	public T? ReturnValue => _value;

	/// <inheritdoc />
	public bool Succeeded => _succeeded;

	/// <inheritdoc />
	public string? ErrorMessage => _details?.ErrorMessage;

	/// <inheritdoc />
	public MessageDisposition Disposition => _details?.Disposition ?? MessageDisposition.Handled;

	/// <inheritdoc />
	public object? ValidationResult => _details?.ValidationResult;

	/// <inheritdoc />
	public object? AuthorizationResult => _details?.AuthorizationResult;

	/// <inheritdoc />
	public IMessageProblemDetails? ProblemDetails => _details?.ProblemDetails;

	/// <summary> Compares two results for equality. </summary>
	/// <param name="left"> The first result. </param>
	/// <param name="right"> The second result. </param>
	/// <returns> <see langword="true" /> when both results are equal. </returns>
	public static bool operator ==(MessageResult<T> left, MessageResult<T> right) => left.Equals(right);

	/// <summary> Compares two results for inequality. </summary>
	/// <param name="left"> The first result. </param>
	/// <param name="right"> The second result. </param>
	/// <returns> <see langword="true" /> when the results differ. </returns>
	public static bool operator !=(MessageResult<T> left, MessageResult<T> right) => !left.Equals(right);

	/// <inheritdoc />
	public bool Equals(MessageResult<T> other) =>
		_succeeded == other._succeeded &&
		ReferenceEquals(_details, other._details) &&
		EqualityComparer<T?>.Default.Equals(_value, other._value);

	/// <inheritdoc />
	public override bool Equals(object? obj) => obj is MessageResult<T> other && Equals(other);

	/// <inheritdoc />
	public override int GetHashCode() => HashCode.Combine(_succeeded, _details, _value);
}
