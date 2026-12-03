// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.SqlServer.DependencyInjection;

/// <summary>
/// Configuration options for SQL Server event sourcing infrastructure.
/// </summary>
/// <remarks>
/// <para>
/// This options class configures the SQL Server implementations of:
/// <list type="bullet">
/// <item><see cref="SqlServerEventStore"/></item>
/// <item><see cref="SqlServerSnapshotStore"/></item>
/// <item><c>SqlServerEventSourcedOutboxStore</c></item>
/// </list>
/// </para>
/// <para>
/// <b>Usage:</b>
/// <code>
/// services.AddSqlServerEventSourcing(options =>
/// {
///     options.ConnectionString = "Server=...";
///     options.EventStoreSchema = "dbo";
///     options.EventStoreTable = "Events";
/// });
/// </code>
/// </para>
/// </remarks>
public sealed class SqlServerEventSourcingOptions
{
	/// <summary>
	/// Gets or sets the SQL Server connection string.
	/// </summary>
	/// <remarks>
	/// Not required when using <see cref="ISqlServerEventSourcingBuilder.ConnectionFactory"/>,
	/// <see cref="ISqlServerEventSourcingBuilder.ConnectionStringName"/>, or
	/// <see cref="ISqlServerEventSourcingBuilder.BindConfiguration"/>.
	/// Connection validation is handled by <c>SqlServerEventSourcingOptionsValidator</c>.
	/// </remarks>
	public string? ConnectionString { get; set; }

	/// <summary>
	/// Gets or sets the schema name for event store tables. Default: "dbo".
	/// </summary>
	public string EventStoreSchema { get; set; } = "dbo";

	/// <summary>
	/// Gets or sets the event store table name. Default: "EventStoreEvents".
	/// </summary>
	public string EventStoreTable { get; set; } = "EventStoreEvents";

	/// <summary>
	/// Gets or sets the schema name for snapshot store tables. Default: "dbo".
	/// </summary>
	public string SnapshotStoreSchema { get; set; } = "dbo";

	/// <summary>
	/// Gets or sets the snapshot store table name. Default: "EventStoreSnapshots".
	/// </summary>
	public string SnapshotStoreTable { get; set; } = "EventStoreSnapshots";

	/// <summary>
	/// Gets or sets the health check configuration options.
	/// </summary>
	/// <value>Health check options including registration flag and custom names.</value>
	public SqlServerEventSourcingHealthCheckOptions HealthChecks { get; set; } = new();

	/// <summary>
	/// Gets or sets a source-generated JSON type-info resolver for the runtime types of the values the snapshot
	/// store writes into snapshot metadata, so snapshot metadata is written without reflection under trimming
	/// and native AOT.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This setting does not affect events. Event payloads and event metadata are serialized above the store,
	/// by the host's <see cref="Excalibur.Dispatch.IEventSerializer"/> and the type-info resolver registered with
	/// <c>AddAotEventSerializer</c>, and the event store persists those bytes exactly as given.
	/// </para>
	/// <para>
	/// Left unset, it is filled from the resolver registered with <c>AddAotEventSerializer</c>. Metadata values
	/// are typed <see cref="object"/> and are written as their runtime type, so declare each closed value type
	/// actually stored -- <c>string</c>, <c>int</c>, <c>bool</c> and so on.
	/// </para>
	/// </remarks>
	/// <value>The snapshot metadata type-info resolver, or <see langword="null"/> to serialize snapshot metadata
	/// through reflection.</value>
	public System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver? EventTypeInfoResolver { get; set; }
}
