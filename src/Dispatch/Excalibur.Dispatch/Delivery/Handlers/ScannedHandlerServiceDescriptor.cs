// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// Marks a concrete handler registration made by the framework's own assembly scan, so a registration the
/// consumer made can be told apart from one we made on their behalf.
/// </summary>
/// <remarks>
/// <para>
/// The scan registers every handler it discovers so the activator can resolve it, which a consumer who
/// names nothing depends on. It registers with <c>TryAdd</c>, yielding to anything already present — the
/// correct primitive for a default.
/// </para>
/// <para>
/// But a default can only yield to a consumer if the two are distinguishable, and they were not: a later
/// <c>AddActionHandler&lt;…&gt;(ServiceLifetime.Singleton)</c> also used <c>TryAdd</c>, found the scan's own
/// registration already there, and yielded to it — so the framework's guess silently beat the lifetime the
/// consumer asked for. Marking the scan's registration is what lets exactly that one, and nothing else, be
/// displaced.
/// </para>
/// <para>
/// This mirrors <see cref="PreservedHandlerServiceDescriptor"/>, which carries activation metadata across
/// the same boundary for the same reason: a <see cref="ServiceDescriptor"/> is the only thing that survives
/// into the built container, so anything a later registration step needs to know has to travel on one.
/// </para>
/// </remarks>
internal sealed class ScannedHandlerServiceDescriptor : ServiceDescriptor
{
	internal ScannedHandlerServiceDescriptor(
		[DynamicallyAccessedMembers(
			DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
		Type handlerType)
		: base(handlerType, handlerType, ServiceLifetime.Transient)
	{
	}
}
