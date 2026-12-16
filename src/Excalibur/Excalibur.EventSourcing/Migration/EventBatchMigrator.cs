// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

using Excalibur.Domain.Model;
using Excalibur.EventSourcing.Diagnostics;

using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Migration;

/// <summary>
/// Default implementation of <see cref="IEventBatchMigrator"/> over an <see cref="IEventStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// The target stream is the only checkpoint. Each run reads the source, computes the plan's whole output,
/// verifies that every event already in the target is the corresponding output event (same derived
/// identifier, type, payload bytes and metadata bytes), and appends the remainder in batches whose expected
/// versions chain from the verified target. The first append that is not confirmed stops the plan.
/// </para>
/// <para>
/// Migrated events are new events: each has a new identifier, derived deterministically from the source
/// event and the two streams, and a new position in the global stream. Both streams are read whole into
/// memory. Writers to the source should be stopped for the duration; events appended to the source after it
/// is read are picked up by a later run of the same plan.
/// </para>
/// </remarks>
public sealed partial class EventBatchMigrator : IEventBatchMigrator
{
	private readonly IEventStore _eventStore;
	private readonly ILogger<EventBatchMigrator> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="EventBatchMigrator"/> class.
	/// </summary>
	/// <param name="eventStore">The event store holding both the source and the target stream.</param>
	/// <param name="logger">The logger.</param>
	public EventBatchMigrator(
		IEventStore eventStore,
		ILogger<EventBatchMigrator> logger)
	{
		_eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}

	/// <inheritdoc />
	/// <exception cref="ArgumentException">
	/// The plan names no aggregate type, source or target, or its source and target are the same stream.
	/// </exception>
	public async Task<MigrationPlanResult> MigrateAsync(
		MigrationPlan plan,
		MigrationOptions options,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(plan);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentException.ThrowIfNullOrWhiteSpace(plan.AggregateType, nameof(plan));
		ArgumentException.ThrowIfNullOrWhiteSpace(plan.SourceAggregateId, nameof(plan));
		ArgumentException.ThrowIfNullOrWhiteSpace(plan.TargetAggregateId, nameof(plan));
		ArgumentOutOfRangeException.ThrowIfLessThan(options.BatchSize, 1, nameof(options));
		ArgumentOutOfRangeException.ThrowIfNegative(options.MaxEvents, nameof(options));

		var targetType = plan.TargetAggregateType ?? plan.AggregateType;

		// The TARGET key is refused if padded; the SOURCE is not. This operation exists to choose a new
		// key, and the new key is consumer-authored, so it is the one write path where a padded value is
		// most likely and most costly: the read at the checkpoint below and the appends after it would
		// both use the padded key, agree with each other, and report a successful migration whose output
		// sits where nothing will look for it. The source key is only read, and a padded key already in
		// the consumer's store is not ours to invalidate — refusing it would make the very history this
		// operation exists to move unmovable. ThrowIfNullOrWhiteSpace above does not catch either case:
		// it rejects a value made only of whitespace, never one that merely ends in a space.
		StreamIdentity.ThrowIfSurroundingWhitespace(plan.TargetAggregateId, nameof(plan));
		StreamIdentity.ThrowIfSurroundingWhitespace(targetType, nameof(plan));

		// A NEW category is held to the full addressability rule, not just to the padding rule above. The
		// reasoning in the comment above is the author's and is correct; what it applied to the target was
		// the weaker of the two rules this framework owns. A category reaches storage verbatim, so a
		// target of "orders/2024" is refused by the attribute and refused by the repository, and was
		// accepted here -- which made this operation the one public surface that could write a category
		// nothing else in the framework would accept, and this is the operation consumers would use to
		// REPAIR events sitting under such a category.
		//
		// ONLY WHEN A TARGET WAS ACTUALLY SUPPLIED. targetType falls back to the SOURCE category when the
		// plan does not change it, and the source is deliberately not validated for the reason above: a
		// category already in the consumer's store is not ours to invalidate, and refusing it would make
		// the history this operation exists to move unmovable. Validating the fallback would therefore
		// block the repair migration rather than enable it.
		if (plan.TargetAggregateType is not null)
		{
			StreamNameAttribute.ThrowIfNotAddressable(plan.TargetAggregateType, nameof(plan));
		}
		if (string.Equals(plan.SourceAggregateId, plan.TargetAggregateId, StringComparison.Ordinal)
			&& string.Equals(plan.AggregateType, targetType, StringComparison.Ordinal))
		{
			throw new ArgumentException(
				"The source and the target of a migration plan must differ in aggregate identifier or aggregate type.",
				nameof(plan));
		}

		cancellationToken.ThrowIfCancellationRequested();
		LogMigrationStarted(plan.SourceAggregateId, plan.TargetAggregateId, options.DryRun);

		// The whole output is computed before anything is written, so a plan that cannot be completed as
		// given (a missing payload, a transform that throws) writes nothing at all.
		var source = await _eventStore.LoadAsync(plan.SourceAggregateId, plan.AggregateType, cancellationToken)
			.ConfigureAwait(false);
		var lastSourceVersion = source.Count > 0 ? source[^1].Version : -1;
		var skipped = 0L;

		// What the target lacked once it was verified; null until then, so a run that stops earlier claims no remainder.
		long? lacking = null;
		var output = new List<EventData>(source.Count);
		foreach (var sourceEvent in source)
		{
			if (plan.EventFilter is not null && !plan.EventFilter(sourceEvent))
			{
				skipped++;
				continue;
			}

			var shaped = plan.TransformFunc is null ? sourceEvent : plan.TransformFunc(sourceEvent);

			// A stored event without a payload was erased or archived. Copying it as an empty live event would
			// invent data, so the plan stops; a filter can exclude such events deliberately.
			if (sourceEvent.EventData is null || shaped?.EventData is null)
			{
				return End(MigrationPlanOutcome.Failed, 0, 0, -1,
					$"The source event at version {sourceEvent.Version} has no payload, so it cannot be migrated. " +
					"Exclude it with the plan filter, or restore it, and run the plan again. Nothing was written.");
			}

			output.Add(new EventData(
				DeriveTargetEventId(plan.AggregateType, plan.SourceAggregateId, sourceEvent.Version,
					sourceEvent.EventId, targetType, plan.TargetAggregateId),
				shaped.EventType,
				shaped.Timestamp,
				shaped.EventData,
				shaped.Metadata is { } metadata ? metadata : null));
		}

		// The target is the checkpoint: whatever it holds must be exactly the start of the output.
		var target = await _eventStore.LoadAsync(plan.TargetAggregateId, targetType, cancellationToken)
			.ConfigureAwait(false);
		// Read from the stream, not counted: the store assigns versions and this must not assume where they start.
		var targetVersion = target.Count > 0 ? target[^1].Version : -1;
		if (target.Count > output.Count)
		{
			return End(MigrationPlanOutcome.Failed, 0, 0, targetVersion,
				$"The target stream holds {target.Count} events but the plan produces only {output.Count}. " +
				"The target was written by something other than this plan. Nothing was written.");
		}

		for (var i = 0; i < target.Count; i++)
		{
			var held = target[i];
			var expected = output[i];
			if (!string.Equals(held.EventId, expected.EventId, StringComparison.Ordinal)
				|| !string.Equals(held.EventType, expected.EventType, StringComparison.Ordinal)
				|| !held.EventData.AsSpan().SequenceEqual(expected.Data.Span)
				|| !held.Metadata.AsSpan().SequenceEqual(expected.Metadata.GetValueOrDefault().Span))
			{
				return End(MigrationPlanOutcome.Failed, 0, 0, targetVersion,
					$"The target event at version {held.Version} is not the event this plan produces at that " +
					"position: its identifier, type, payload or metadata differs. The target was written by " +
					"something else, or the plan filter or transform changed since it was. Nothing was written.");
			}
		}

		var remaining = output.Count - target.Count;
		lacking = remaining;
		var limit = options.MaxEvents > 0 ? Math.Min(remaining, options.MaxEvents) : remaining;
		var finished = limit < remaining ? MigrationPlanOutcome.Truncated : MigrationPlanOutcome.Completed;
		if (options.DryRun)
		{
			return End(finished, 0, target.Count, targetVersion, error: null);
		}

		// Each batch expects the version the previous one reported, starting from the verified target. For an
		// empty target that is -1, the atomic "must not exist"; there is no separate emptiness check.
		var appended = 0;
		while (appended < limit)
		{
			var batch = output.GetRange(target.Count + appended, Math.Min(options.BatchSize, limit - appended));
			AppendResult result;
			try
			{
				result = await _eventStore
					.AppendAsync(plan.TargetAggregateId, targetType, batch, targetVersion, cancellationToken)
					.ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				// An append that threw may or may not have been written.
				return End(MigrationPlanOutcome.Unknown, appended, target.Count, targetVersion,
					$"The append expecting version {targetVersion} threw: {ex.Message}");
			}

			if (!result.Success)
			{
				return End(
					result.Outcome == AppendOutcome.Unknown ? MigrationPlanOutcome.Unknown : MigrationPlanOutcome.Failed,
					appended, target.Count, targetVersion,
					$"The append expecting version {targetVersion} ended {result.Outcome}: {result.ErrorMessage}");
			}

			appended += batch.Count;
			if (result.NextExpectedVersion is not { } next)
			{
				return End(MigrationPlanOutcome.Failed, appended, target.Count, targetVersion + batch.Count,
					"The event store confirmed an append without reporting the next expected version, so the " +
					"following batch cannot be chained to it. Run the plan again to continue.");
			}

			targetVersion = next;
		}

		return End(finished, appended, target.Count, targetVersion, error: null);

		MigrationPlanResult End(
			MigrationPlanOutcome outcome, long eventsAppended, long alreadyInTarget, long version, string? error)
		{
			if (error is not null)
			{
				LogMigrationStopped(plan.SourceAggregateId, plan.TargetAggregateId, error);
			}

			LogMigrationEnded(outcome, eventsAppended, alreadyInTarget, skipped);
			return new MigrationPlanResult(
				plan, outcome, eventsAppended, alreadyInTarget, skipped, lastSourceVersion, version, error)
			{
				EventsRemaining = lacking - eventsAppended,
			};
		}
	}

	/// <summary>
	/// Derives the identifier of a migrated event: lowercase hex SHA-256 over the length-delimited source
	/// type, source id, source version, source event id, target type and target id.
	/// </summary>
	/// <remarks>
	/// The source identifier cannot be reused, because stores enforce event identity across streams. A random
	/// one would leave a resumed run nothing to verify the target against.
	/// </remarks>
	internal static string DeriveTargetEventId(
		string sourceAggregateType,
		string sourceAggregateId,
		long sourceVersion,
		string sourceEventId,
		string targetAggregateType,
		string targetAggregateId)
	{
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		AppendField(hash, sourceAggregateType);
		AppendField(hash, sourceAggregateId);
		Span<byte> version = stackalloc byte[sizeof(long)];
		BinaryPrimitives.WriteInt64LittleEndian(version, sourceVersion);
		hash.AppendData(version);
		AppendField(hash, sourceEventId);
		AppendField(hash, targetAggregateType);
		AppendField(hash, targetAggregateId);

		Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
		_ = hash.GetHashAndReset(digest);
		return Convert.ToHexStringLower(digest);
	}

	// Each string is preceded by its UTF-8 byte length, so no two field tuples share an encoding.
	private static void AppendField(IncrementalHash hash, string value)
	{
		var bytes = Encoding.UTF8.GetBytes(value);
		Span<byte> length = stackalloc byte[sizeof(int)];
		BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
		hash.AppendData(length);
		hash.AppendData(bytes);
	}

	[LoggerMessage(EventSourcingEventId.EventMigrationStarted, LogLevel.Information,
		"Event stream migration started: Source={SourceAggregateId}, Target={TargetAggregateId}, DryRun={DryRun}")]
	private partial void LogMigrationStarted(string sourceAggregateId, string targetAggregateId, bool dryRun);

	[LoggerMessage(EventSourcingEventId.EventMigrationCompleted, LogLevel.Information,
		"Event stream migration ended {Outcome}: {EventsAppended} appended, {EventsAlreadyInTarget} already in target, {EventsSkipped} skipped")]
	private partial void LogMigrationEnded(MigrationPlanOutcome outcome, long eventsAppended, long eventsAlreadyInTarget, long eventsSkipped);

	[LoggerMessage(EventSourcingEventId.EventMigrationFailed, LogLevel.Error,
		"Event stream migration from {SourceAggregateId} to {TargetAggregateId} stopped: {Reason}")]
	private partial void LogMigrationStopped(string sourceAggregateId, string targetAggregateId, string reason);
}
