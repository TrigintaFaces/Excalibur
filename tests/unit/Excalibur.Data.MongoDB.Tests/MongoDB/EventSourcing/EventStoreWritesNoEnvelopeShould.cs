// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing.MongoDB;

using Shouldly;

using Xunit;

namespace Excalibur.Data.Tests.MongoDB.EventSourcing;

/// <summary>
/// The MongoDB event store offers no way to write the binary envelope that no reader of this framework
/// decodes, and still accepts the payload serializer that is read back.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class EventStoreWritesNoEnvelopeShould
{
	[Fact]
	public void AcceptNoEnvelopeSerializer()
	{
		typeof(MongoDbEventStore).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
			.Where(c => c.GetParameters().Any(p => p.ParameterType == typeof(ISerializer)))
			.Select(c => c.ToString()).ShouldBeEmpty();
	}

	[Fact]
	public void AcceptNoSerializerAtAll()
	{
		typeof(MongoDbEventStore).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
			.Where(c => c.GetParameters().Any(p => p.ParameterType == typeof(IPayloadSerializer)
				|| p.ParameterType == typeof(Excalibur.Dispatch.IEventSerializer)))
			.Select(c => c.ToString()).ShouldBeEmpty();
	}
}
