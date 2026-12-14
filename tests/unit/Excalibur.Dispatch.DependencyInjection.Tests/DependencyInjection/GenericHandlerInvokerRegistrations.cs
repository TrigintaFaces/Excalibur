// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Delivery.Handlers;

namespace Excalibur.Dispatch.Tests.DependencyInjection;

/// <summary>
/// Registers compiled invokers for the GENERIC handler fixtures in this assembly, which the handler
/// invoker source generator deliberately does not emit.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why these registrations are hand-written rather than generated.</b> The generator skips any
/// generic type declaration, because a typed invoker cannot be emitted for a type parameter it has
/// not seen closed. Several fixtures here are generic ON PURPOSE: a generic handler is not reachable
/// by assembly scanning, which is what lets an override test prove a manual registration won because
/// the override was honoured rather than because it happened to win on scan order. Making those
/// fixtures non-generic would delete the property they exist to assert.
/// </para>
/// <para>
/// <b>So this file is the documented escape hatch, used exactly as a consumer would use it.</b> The
/// refusal a missing invoker produces names this API in its own message, and the registration is
/// AOT-safe: every type argument is closed at the call site, so there is no reflection, no
/// <c>MakeGenericMethod</c>, and nothing for the trimmer to remove. A consumer with a generic handler
/// writes the same four lines.
/// </para>
/// <para>
/// <b>Module initializer, not a fixture hook, and that placement is deliberate.</b> The generated
/// registrations run at assembly load, before any test executes, so hand-written ones must too — a
/// per-test or per-collection hook would register after the first service provider is built and would
/// leave the first arm to run failing while every later arm passed.
/// </para>
/// </remarks>
internal static class GenericHandlerInvokerRegistrations
{
	[ModuleInitializer]
	public static void Initialize()
	{
		HandlerInvokerRegistry.RegisterInvoker<
			HandlerRegistrationOverrideShould.ManualOverrideHandler<HandlerRegistrationOverrideShould.OverriddenAction>,
			HandlerRegistrationOverrideShould.OverriddenAction>(
			static (handler, action, context, cancellationToken) => handler.HandleAsync(action, context, cancellationToken));

		HandlerInvokerRegistry.RegisterInvoker<
			HandlerRegistrationOverrideShould.ManualOptOutHandler<HandlerRegistrationOverrideShould.OptOutAction>,
			HandlerRegistrationOverrideShould.OptOutAction>(
			static (handler, action, context, cancellationToken) => handler.HandleAsync(action, context, cancellationToken));

		HandlerInvokerRegistry.RegisterInvoker<
			AssemblyScanRegistrationShould.ConsumerSingleActionHandler<AssemblyScanRegistrationShould.ScanSingleAction>,
			AssemblyScanRegistrationShould.ScanSingleAction>(
			static (handler, action, context, cancellationToken) => handler.HandleAsync(action, context, cancellationToken));

		// Not generic -- nested. The generator emits a TOP-LEVEL file, so it can only name types that are
		// accessible across the assembly; this one was `private sealed` and is now `internal sealed` for
		// exactly that reason. It is the response overload, so the result type is a third type argument and
		// must match the action's declared response exactly.
		HandlerInvokerRegistry.RegisterInvoker<
			HandlerRegistrationShould.TestQueryHandler,
			HandlerRegistrationShould.TestQuery,
			HandlerRegistrationShould.TestQueryResult>(
			static (handler, action, context, cancellationToken) => handler.HandleAsync(action, context, cancellationToken));
	}
}
