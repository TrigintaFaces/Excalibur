// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using MongoDB.Driver;

namespace Excalibur.Cdc.MongoDB;

/// <summary>
/// Detects and classifies stale CDC position errors from MongoDB exceptions.
/// </summary>
/// <remarks>
/// <para>
/// MongoDB reports stale position scenarios through specific error codes:
/// <list type="bullet">
/// <item><description>286 - ChangeStreamHistoryLost (resume point older than the oplog)</description></item>
/// <item><description>280 - ChangeStreamFatalError (resume token not found, servers before 4.4)</description></item>
/// <item><description>136 - CappedPositionLost (oplog position overwritten)</description></item>
/// </list>
/// </para>
/// </remarks>
public static class MongoDbStalePositionDetector
{
	/// <summary>
	/// MongoDB error code for ChangeStreamHistoryLost: the resume point is older than the oplog's oldest entry.
	/// </summary>
	public const int ChangeStreamHistoryLost = 286;

	/// <summary>
	/// MongoDB error code for ChangeStreamFatalError, which servers before 4.4 raise when the resume token is
	/// no longer in the oplog.
	/// </summary>
	public const int ChangeStreamFatalError = 280;

	/// <summary>
	/// MongoDB error code for CappedPositionLost: the cursor's position in the capped oplog was overwritten.
	/// </summary>
	public const int CappedPositionLost = 136;

	/// <summary>
	/// MongoDB error code for NamespaceNotFound (collection dropped). Not a lost position: a dropped watched
	/// collection is reported to a change stream as an invalidate event, which the processor handles itself.
	/// </summary>
	public const int NamespaceNotFound = 26;

	/// <summary>
	/// MongoDB error code for InvalidNamespace (collection renamed).
	/// </summary>
	public const int InvalidNamespace = 73;

	/// <summary>
	/// Gets the set of MongoDB error codes that indicate a stale CDC position.
	/// </summary>
	/// <remarks>
	/// Only codes that mean "the resume point no longer exists" belong here, because a stale position is what
	/// a recovery strategy acts on, and resuming somewhere else after a transient fault would skip changes.
	/// </remarks>
	public static IReadOnlySet<int> StalePositionErrorCodes { get; } = new HashSet<int>
	{
		ChangeStreamHistoryLost,
		ChangeStreamFatalError,
		CappedPositionLost,
	};

	/// <summary>
	/// Determines whether the specified exception indicates a stale CDC position.
	/// </summary>
	/// <param name="exception">The exception to analyze.</param>
	/// <returns>
	/// <see langword="true"/> if the exception indicates a stale position; otherwise, <see langword="false"/>.
	/// </returns>
	public static bool IsStalePositionException(Exception? exception)
	{
		if (exception == null)
		{
			return false;
		}

		return exception switch
		{
			MongoCommandException cmdEx => IsStalePositionErrorCode(cmdEx.Code),
			MongoException mongoEx => IsStalePositionByMessage(mongoEx.Message) ||
									  IsStalePositionException(mongoEx.InnerException),
			AggregateException aggEx => aggEx.InnerExceptions.Any(IsStalePositionException),
			_ => IsStalePositionException(exception.InnerException)
		};
	}

	/// <summary>
	/// Extracts the error code that indicates a stale position from the exception.
	/// </summary>
	/// <param name="exception">The exception to analyze.</param>
	/// <returns>
	/// The MongoDB error code if found; otherwise, <see langword="null"/>.
	/// </returns>
	public static int? GetStalePositionErrorCode(Exception? exception)
	{
		if (exception == null)
		{
			return null;
		}

		return exception switch
		{
			MongoCommandException cmdEx when IsStalePositionErrorCode(cmdEx.Code) => cmdEx.Code,
			MongoException mongoEx => GetStalePositionErrorCode(mongoEx.InnerException),
			AggregateException aggEx => aggEx.InnerExceptions
				.Select(GetStalePositionErrorCode)
				.FirstOrDefault(c => c.HasValue),
			_ => GetStalePositionErrorCode(exception.InnerException)
		};
	}

	/// <summary>
	/// Creates a <see cref="CdcPositionResetEventArgs"/> from an exception and context.
	/// </summary>
	/// <param name="exception">The exception that was caught.</param>
	/// <param name="processorId">The identifier of the CDC processor.</param>
	/// <param name="stalePosition">The resume token position that was detected as stale.</param>
	/// <param name="newPosition">The new position to resume from, if known.</param>
	/// <param name="databaseName">The affected database name, if known.</param>
	/// <param name="collectionName">The affected collection name, if known.</param>
	/// <returns>A populated <see cref="CdcPositionResetEventArgs"/> instance.</returns>
	public static CdcPositionResetEventArgs CreateEventArgs(
		Exception exception,
		string processorId,
		MongoDbCdcPosition? stalePosition = null,
		MongoDbCdcPosition? newPosition = null,
		string? databaseName = null,
		string? collectionName = null)
	{
		ArgumentNullException.ThrowIfNull(exception);
		ArgumentException.ThrowIfNullOrWhiteSpace(processorId);

		var errorCode = GetStalePositionErrorCode(exception);
		var reasonCode = errorCode.HasValue
			? MongoDbStalePositionReasonCodes.FromErrorCode(errorCode.Value)
			: MongoDbStalePositionReasonCodes.FromErrorMessage(exception.Message);

		// Build additional context with MongoDB-specific data
		var additionalContext = new Dictionary<string, object>();
		if (errorCode.HasValue)
		{
			additionalContext["ErrorCode"] = errorCode.Value;
		}

		if (databaseName is not null)
		{
			additionalContext["DatabaseName"] = databaseName;
		}

		if (collectionName is not null)
		{
			additionalContext["CollectionName"] = collectionName;
		}

		// Convert MongoDbCdcPosition to byte[] (using UTF-8 encoding of the JSON token string)
		var stalePositionBytes = stalePosition?.TokenString is not null
			? Encoding.UTF8.GetBytes(stalePosition.Value.TokenString)
			: null;

		var newPositionBytes = newPosition?.TokenString is not null
			? Encoding.UTF8.GetBytes(newPosition.Value.TokenString)
			: null;

		// Determine capture instance from database/collection
		var captureInstance = !string.IsNullOrEmpty(databaseName) && !string.IsNullOrEmpty(collectionName)
			? $"{databaseName}.{collectionName}"
			: databaseName ?? collectionName ?? string.Empty;

		return new CdcPositionResetEventArgs
		{
			ProcessorId = processorId,
			ProviderType = "MongoDB",
			CaptureInstance = captureInstance,
			DatabaseName = databaseName ?? string.Empty,
			ReasonCode = reasonCode,
			ReasonMessage = exception.Message,
			StalePosition = stalePositionBytes,
			NewPosition = newPositionBytes,
			OriginalException = exception,
			DetectedAt = DateTimeOffset.UtcNow,
			AdditionalContext = additionalContext.Count > 0 ? additionalContext : null
		};
	}

	/// <summary>
	/// Determines the appropriate reason code from a MongoDB exception.
	/// </summary>
	/// <param name="exception">The MongoDB exception to analyze.</param>
	/// <returns>The reason code string.</returns>
	public static string GetReasonCode(MongoException? exception)
	{
		if (exception == null)
		{
			return MongoDbStalePositionReasonCodes.Unknown;
		}

		if (exception is MongoCommandException cmdEx)
		{
			return MongoDbStalePositionReasonCodes.FromErrorCode(cmdEx.Code);
		}

		return MongoDbStalePositionReasonCodes.FromErrorMessage(exception.Message);
	}

	/// <summary>
	/// Determines if an error code indicates a stale position scenario.
	/// </summary>
	/// <param name="errorCode">The MongoDB error code.</param>
	/// <returns><see langword="true"/> if the error code indicates stale position.</returns>
	public static bool IsStalePositionErrorCode(int errorCode) =>
		StalePositionErrorCodes.Contains(errorCode);

	/// <summary>
	/// Determines if an error message indicates a stale position scenario.
	/// </summary>
	/// <param name="message">The error message to analyze.</param>
	/// <returns><see langword="true"/> if the message indicates stale position.</returns>
	private static bool IsStalePositionByMessage(string? message)
	{
		if (string.IsNullOrWhiteSpace(message))
		{
			return false;
		}

		return message.Contains("RESUME TOKEN", StringComparison.OrdinalIgnoreCase) ||
			   message.Contains("RESUMETOKEN", StringComparison.OrdinalIgnoreCase) ||
			   message.Contains("OPLOG", StringComparison.OrdinalIgnoreCase) ||
			   message.Contains("CHANGE STREAM HISTORY", StringComparison.OrdinalIgnoreCase) ||
			   (message.Contains("CHANGESTREAM", StringComparison.OrdinalIgnoreCase) &&
			   (message.Contains("INVALID", StringComparison.OrdinalIgnoreCase) ||
				message.Contains("HISTORY", StringComparison.OrdinalIgnoreCase) ||
				message.Contains("LOST", StringComparison.OrdinalIgnoreCase))) ||
			   (message.Contains("COLLECTION", StringComparison.OrdinalIgnoreCase) &&
				(message.Contains("DROPPED", StringComparison.OrdinalIgnoreCase) ||
				 message.Contains("NOT FOUND", StringComparison.OrdinalIgnoreCase)));
	}
}
