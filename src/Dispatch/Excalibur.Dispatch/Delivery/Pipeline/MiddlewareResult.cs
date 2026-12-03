// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Excalibur.Dispatch.Delivery.Pipeline;

/// <summary>
/// Result struct for middleware execution.
/// </summary>
/// <remarks>
/// <para>
/// A result is one of three outcomes, and each is produced by its own factory: <see cref="Continue"/>,
/// <see cref="StopWithSuccess"/> and <see cref="StopWithError"/>. There is no public constructor, so
/// combinations the outcomes do not include -- continuing after a failure, or a success that carries an
/// error -- cannot be built.
/// </para>
/// <para>
/// A struct always has a default value. <c>default(MiddlewareResult)</c> reads as a stop with an error:
/// <see cref="ContinueExecution"/> and <see cref="Success"/> are <see langword="false"/> and
/// <see cref="Error"/> states that the result was never assigned. A pipeline handed a result nobody
/// produced therefore stops instead of running past a decision that was never made.
/// </para>
/// </remarks>
[StructLayout(LayoutKind.Auto)]
public readonly struct MiddlewareResult : IEquatable<MiddlewareResult>
{
	private const string UnassignedError =
		"The middleware returned a result that was never assigned. Return MiddlewareResult.Continue(), " +
		"MiddlewareResult.StopWithSuccess() or MiddlewareResult.StopWithError(...).";

	private readonly bool _continueExecution;
	private readonly bool _success;
	private readonly string? _error;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private MiddlewareResult(bool continueExecution, bool success, string? error)
	{
		_continueExecution = continueExecution;
		_success = success;
		_error = error;
	}

	/// <summary>
	/// Gets a value indicating whether to continue executing the pipeline.
	/// </summary>
	/// <value>
	/// <see langword="true"/> only for a result produced by <see cref="Continue"/>.
	/// </value>
	public bool ContinueExecution
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => _continueExecution;
	}

	/// <summary>
	/// Gets a value indicating whether the operation was successful.
	/// </summary>
	/// <value>
	/// <see langword="true"/> for <see cref="Continue"/> and <see cref="StopWithSuccess"/>;
	/// <see langword="false"/> for <see cref="StopWithError"/> and for the default value.
	/// </value>
	public bool Success
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => _success;
	}

	/// <summary>
	/// Gets the error message if any.
	/// </summary>
	/// <value>
	/// <see langword="null"/> when <see cref="Success"/> is <see langword="true"/>; otherwise the error,
	/// which is never <see langword="null"/>. The default value reports that it was never assigned.
	/// </value>
	public string? Error
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => _success ? null : _error ?? UnassignedError;
	}

	/// <summary>
	/// Creates a result that continues execution.
	/// </summary>
	/// <returns>A successful result that lets the pipeline continue.</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static MiddlewareResult Continue() => new(continueExecution: true, success: true, error: null);

	/// <summary>
	/// Creates a result that stops execution with success.
	/// </summary>
	/// <returns>A successful result that ends the pipeline.</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static MiddlewareResult StopWithSuccess() => new(continueExecution: false, success: true, error: null);

	/// <summary>
	/// Creates a result that stops execution with an error.
	/// </summary>
	/// <param name="error">The error that stopped the pipeline.</param>
	/// <returns>A failed result that ends the pipeline.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="error"/> is null, empty or whitespace: a failure has to say what failed.
	/// </exception>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static MiddlewareResult StopWithError(string error)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(error);
		return new(continueExecution: false, success: false, error);
	}

	/// <summary>
	/// Determines whether the specified result is equal to the current result.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool Equals(MiddlewareResult other) =>
		ContinueExecution == other.ContinueExecution &&
		Success == other.Success &&
		string.Equals(Error, other.Error, StringComparison.Ordinal);

	/// <summary>
	/// Determines whether the specified object is equal to the current result.
	/// </summary>
	public override bool Equals(object? obj) => obj is MiddlewareResult other && Equals(other);

	/// <summary>
	/// Returns the hash code for this result.
	/// </summary>
	public override int GetHashCode() => HashCode.Combine(ContinueExecution, Success, Error);

	/// <summary>
	/// Determines whether two results are equal.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static bool operator ==(MiddlewareResult left, MiddlewareResult right) => left.Equals(right);

	/// <summary>
	/// Determines whether two results are not equal.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static bool operator !=(MiddlewareResult left, MiddlewareResult right) => !left.Equals(right);
}
