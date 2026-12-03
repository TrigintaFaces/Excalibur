// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Migration;

/// <summary>
/// Describes the migration of one event stream into another: which stream is read, which stream is written,
/// and how each source event is selected and shaped on the way.
/// </summary>
/// <param name="AggregateType">The aggregate type of the source stream.</param>
/// <param name="SourceAggregateId">The aggregate identifier of the stream to read.</param>
/// <param name="TargetAggregateId">The aggregate identifier of the stream to write.</param>
/// <param name="TargetAggregateType">
/// The aggregate type of the stream to write. When <see langword="null"/>, the target uses
/// <paramref name="AggregateType"/>. The source and the target must differ in identifier or in type.
/// </param>
/// <param name="EventFilter">
/// Optional predicate selecting which source events are migrated. When <see langword="null"/>, every event
/// is migrated. It must be deterministic: a resumed run evaluates it again and compares the outcome with what
/// the target already holds.
/// </param>
/// <param name="TransformFunc">
/// Optional function shaping each selected event. It may change <see cref="StoredEvent.EventType"/>,
/// <see cref="StoredEvent.EventData"/>, <see cref="StoredEvent.Metadata"/> and
/// <see cref="StoredEvent.Timestamp"/>; the <see cref="StoredEvent.AggregateId"/>,
/// <see cref="StoredEvent.AggregateType"/>, <see cref="StoredEvent.Version"/> and
/// <see cref="StoredEvent.EventId"/> it returns are ignored. It must be deterministic for the same reason as
/// <paramref name="EventFilter"/>. When <see langword="null"/>, the stored bytes are copied unchanged.
/// </param>
public sealed record MigrationPlan(
	string AggregateType,
	string SourceAggregateId,
	string TargetAggregateId,
	string? TargetAggregateType = null,
	Func<StoredEvent, bool>? EventFilter = null,
	Func<StoredEvent, StoredEvent>? TransformFunc = null);
