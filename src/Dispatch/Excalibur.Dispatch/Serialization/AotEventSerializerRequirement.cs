// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Excalibur.Dispatch.Serialization;

/// <summary>
/// Registers the requirement that an application without runtime code generation supply its own event
/// serializer before anything uses one.
/// </summary>
/// <remarks>
/// There is no ahead-of-time default event serializer, and there cannot be one: the source-generated
/// serializer reads and writes through a <c>JsonSerializerContext</c> generated in the consumer's own
/// assembly over the consumer's own event types, which the framework cannot synthesize. The reflection
/// based default is therefore not registered where reflection cannot run, and this type replaces it with
/// a deterministic failure that names the call which fixes it.
/// <para>
/// Dispatching messages does not use an event serializer, so a composition that never resolves one starts
/// and runs without registering one. The packages that do need one -- event sourcing, for example -- resolve
/// it in their own startup validation, so a composition that uses them without registering a serializer
/// still fails when the host starts, with this message, rather than at the first append.
/// </para>
/// </remarks>
internal static class AotEventSerializerRequirement
{
	/// <summary>
	/// The message reported when an application without runtime code generation resolves or validates an
	/// event serializer it never registered.
	/// </summary>
	internal const string Message =
		"No event serializer is registered. This application does not support runtime code generation, so the "
		+ "reflection-based default event serializer is not registered -- it cannot run here, and the framework "
		+ "cannot supply a replacement because the source-generated serializer needs a JsonSerializerContext "
		+ "declared over your own event types. Register one at composition: "
		+ "services.AddAotEventSerializer(MyJsonContext.Default).";

	/// <summary>
	/// Registers the failing placeholder.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	internal static void Register(IServiceCollection services)
	{
		var placeholder = ServiceDescriptor.Singleton<IEventSerializer>(
			static _ => throw new InvalidOperationException(Message));

		// TryAdd, not Add: AddAotEventSerializer replaces the IEventSerializer descriptor and may run
		// either side of this call. Whichever order the consumer writes, their registration survives.
		services.TryAdd(placeholder);
	}
}
