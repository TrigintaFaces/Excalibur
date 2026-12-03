// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;

using Microsoft.Azure.Cosmos;

namespace Tests.Shared.Fixtures;

/// <summary>
/// Shared transient-failure policy for Cosmos DB fixtures, so which retry semantics a fixture gets is not
/// decided by accident of authorship.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect this deletes is structural, not two missing call sites.</b> One fixture had a correct
/// predicate written as a <c>private static</c> member of itself, so the knowledge existed in the tree and
/// was structurally unavailable to the eight other fixtures that needed it. Measured: of nine fixtures
/// calling <c>CreateDatabaseIfNotExistsAsync</c> during initialization, exactly ONE wrapped it in a retry
/// that treats a 503 as transient.
/// </para>
/// <para>
/// <b>Why <c>WithThrottlingRetryOptions</c> is not enough, which is the part that makes the gap invisible.</b>
/// Every fixture sets it, and it reads like a retry policy that covers startup. It is a <c>429</c> policy --
/// request throttling -- and it does not cover <c>503 ServiceUnavailable</c>. A cold emulator container
/// answers 503 with "still starting" while it comes up, so a bare call fails initialization, which fails
/// the fixture, which fails every test in the class. A fixture author who set the throttling options has
/// every reason to believe they handled this.
/// </para>
/// <para>
/// <b>Scope of the verification behind this, stated because it is incomplete.</b> The predicate and the
/// backoff are locked by arms. The behaviour that matters -- a COLD container start succeeding where it
/// previously failed -- is not verified here and cannot be from a warm emulator: a warm one never answers
/// 503, so a green against it is not evidence about the failing condition. Treat the cold-start claim as
/// owed, not demonstrated.
/// </para>
/// </remarks>
public static class CosmosTransientFailure
{
	/// <summary>
	/// Determines whether a failure is one a cold or throttled Cosmos endpoint is expected to produce.
	/// </summary>
	/// <param name="exception">The failure to classify.</param>
	/// <returns><see langword="true"/> when retrying could succeed; otherwise <see langword="false"/>.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
	/// <remarks>
	/// <para>
	/// <b><see cref="HttpStatusCode.ServiceUnavailable"/> is the member that matters</b> and the one the
	/// eight unwrapped fixtures lacked any policy for. The other codes are retained from the original
	/// predicate rather than added: a request timeout and a throttle are both retryable, and the
	/// <c>WithThrottlingRetryOptions</c> policy can be exhausted and then surface as a 429 here.
	/// </para>
	/// <para>
	/// Unwraps <see cref="Exception.InnerException"/>, because the SDK and the HTTP stack both wrap: a
	/// predicate that inspected only the outermost exception would answer <see langword="false"/> for the
	/// commonest cold-start shape.
	/// </para>
	/// </remarks>
	public static bool IsTransient(Exception exception)
	{
		ArgumentNullException.ThrowIfNull(exception);

		if (exception is CosmosException cosmosException)
		{
			return cosmosException.StatusCode is HttpStatusCode.RequestTimeout
				or HttpStatusCode.TooManyRequests
				or HttpStatusCode.ServiceUnavailable;
		}

		if (exception is TimeoutException or TaskCanceledException or HttpRequestException)
		{
			return true;
		}

		return exception.InnerException is not null && IsTransient(exception.InnerException);
	}

	/// <summary>
	/// Runs an operation, retrying the failures a cold or throttled Cosmos endpoint produces.
	/// </summary>
	/// <typeparam name="T">The operation's result.</typeparam>
	/// <param name="operation">The operation to run.</param>
	/// <param name="maxAttempts">The total number of attempts, including the first.</param>
	/// <param name="initialDelay">The first backoff interval; doubles per attempt, capped at two seconds.</param>
	/// <returns>The operation's result.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="operation"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentOutOfRangeException"><paramref name="maxAttempts"/> is less than one.</exception>
	/// <remarks>
	/// <b>A NON-transient failure is rethrown immediately and is not retried.</b> That is deliberate: a
	/// fixture that retried a genuine configuration error would turn a clear failure into a slow one, and
	/// the arms lock it so a later "retry everything" simplification cannot quietly remove it.
	/// </remarks>
	public static async Task<T> ExecuteAsync<T>(
		Func<Task<T>> operation, int maxAttempts = 4, TimeSpan? initialDelay = null)
	{
		ArgumentNullException.ThrowIfNull(operation);
		ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

		var delay = initialDelay ?? TimeSpan.FromMilliseconds(250);
		Exception? lastException = null;

		for (var attempt = 1; attempt <= maxAttempts; attempt++)
		{
			try
			{
				return await operation().ConfigureAwait(false);
			}
			catch (Exception ex) when (IsTransient(ex) && attempt < maxAttempts)
			{
				lastException = ex;
				await Task.Delay(delay).ConfigureAwait(false);
				delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 2000));
			}
			catch (Exception ex) when (IsTransient(ex))
			{
				lastException = ex;
				break;
			}
		}

		throw lastException ?? new InvalidOperationException("Transient retry failed without a captured exception.");
	}

	/// <summary>
	/// Runs an operation with no result, retrying the failures a cold or throttled Cosmos endpoint produces.
	/// </summary>
	/// <param name="operation">The operation to run.</param>
	/// <param name="maxAttempts">The total number of attempts, including the first.</param>
	/// <param name="initialDelay">The first backoff interval.</param>
	/// <returns>A task that completes when the operation has succeeded or its attempts are exhausted.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="operation"/> is <see langword="null"/>.</exception>
	public static Task ExecuteAsync(
		Func<Task> operation, int maxAttempts = 4, TimeSpan? initialDelay = null)
	{
		ArgumentNullException.ThrowIfNull(operation);

		return ExecuteAsync<object?>(
			async () =>
			{
				await operation().ConfigureAwait(false);
				return null;
			},
			maxAttempts,
			initialDelay);
	}
}
