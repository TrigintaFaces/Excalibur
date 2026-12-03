// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.EventSourcing;

/// <summary>
/// A real reflection-based event serializer whose type registry knows exactly the event types a test names,
/// for components that resolve a stored type name and decode its payload.
/// </summary>
public static class TestEventSerializer
{
	/// <summary>Creates a serializer that resolves the declared names of <paramref name="eventTypes"/>.</summary>
	public static JsonEventSerializer For(params Type[] eventTypes) => new(new Registry(eventTypes));

	private sealed class Registry(Type[] eventTypes) : IEventTypeRegistry
	{
		public Type? ResolveType(string eventTypeName) =>
			eventTypes.FirstOrDefault(type => MessageNameHelper.GetDeclaredName(type) == eventTypeName);

		public string? GetTypeName(Type eventType) =>
			eventTypes.Contains(eventType) ? MessageNameHelper.GetDeclaredName(eventType) : null;
	}
}
