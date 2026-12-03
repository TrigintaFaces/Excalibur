// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing.Postgres;
using Excalibur.EventSourcing.SqlServer;

namespace Excalibur.EventSourcing.Tests.Core;

/// <summary>
/// No event store offers a way to write a payload that no reader of this framework decodes. The binary
/// envelope those stores could write behind a format marker had no reader anywhere, and minted a random id
/// for any aggregate or event id that was not a Guid, so the stores no longer accept the serializer that
/// selected it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class EventStoresWriteNoEnvelopeShould
{
	[Theory]
	[InlineData(typeof(SqlServerEventStore))]
	[InlineData(typeof(PostgresEventStore))]
	public void AcceptNoEnvelopeSerializer(Type store)
	{
		var creators = store.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
			.Cast<MethodBase>()
			.Concat(store.GetMethods(BindingFlags.Static | BindingFlags.Public));

		creators.Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(ISerializer)))
			.Select(m => m.ToString()).ShouldBeEmpty();
	}

	// The stores take no serializer at all: they persist the bytes the host's encoder produced, so no
	// provider can write a payload its readers would decode differently.
	[Theory]
	[InlineData(typeof(SqlServerEventStore))]
	[InlineData(typeof(PostgresEventStore))]
	public void AcceptNoSerializerAtAll(Type store)
	{
		store.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
			.Where(c => c.GetParameters().Any(p => p.ParameterType == typeof(IPayloadSerializer)
				|| p.ParameterType == typeof(Excalibur.Dispatch.IEventSerializer)))
			.Select(c => c.ToString()).ShouldBeEmpty();
	}
}
