// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery.Handlers;

using Shouldly;

namespace Excalibur.Dispatch.Tests.DependencyInjection;

/// <summary>
/// Guards the hand-written invoker registrations in <see cref="GenericHandlerInvokerRegistrations"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>This arm is DIAGNOSTIC, not detective, and the distinction is the whole reason it exists.</b> The
/// registrations cannot silently fail to run: a module initializer executes before any code in its module,
/// so no test host, discovery order or lazy type load can reach these fixtures without it having run
/// first. If the registrations are absent for any reason, two dozen arms in this assembly already fail
/// loudly at <c>BuildServiceProvider</c>, because the message bus walks the whole registry when it is
/// constructed and demands a compiled invoker for every entry.
/// </para>
/// <para>
/// What those two dozen failures do NOT do is say WHY. They report that the framework has no invoker for
/// a handler, which is a true statement that sends the reader into the framework rather than to this
/// assembly's four lines of setup. This arm converts that into one failure naming the file, the probable
/// cause, and the fact that a module initializer cannot re-run.
/// </para>
/// <para>
/// <b>The probable cause is a call somebody here is PERMITTED to make.</b>
/// <c>HandlerInvokerRegistry.ClearCache()</c> is internal and this assembly has
/// <c>InternalsVisibleTo</c>, so a well-intentioned reset in a fixture would erase these registrations
/// permanently for the rest of the process. Every current caller lives in a different test assembly, in a
/// different process, which is why this is a guard and not a bug.
/// </para>
/// </remarks>
/// <remarks>
/// <para>
/// <b>A STRONGER FIX THAN THIS ARM EXISTS, IS FULLY SPECIFIED, AND IS DELIBERATELY NOT TAKEN YET.</b>
/// This arm DETECTS a lost registration; it does not PREVENT one. The prevention is two lines, and an
/// adversarial review named them after correcting its own first answer of "one call site":
/// </para>
/// <para>
/// Call <c>GenericHandlerInvokerRegistrations.Initialize()</c> at the top of each class's existing
/// <c>NewServices</c> helper -- <c>HandlerRegistrationOverrideShould.cs:139</c> and
/// <c>AssemblyScanRegistrationShould.cs:75</c>. Those are the only two, verified: the project has no
/// <c>CollectionDefinition</c>, <c>IClassFixture</c> or <c>IAssemblyFixture</c> to hang a single call on.
/// <c>Initialize()</c> is already <c>public static</c> on an <c>internal static</c> class, so neither
/// site needs a visibility change.
/// </para>
/// <para>
/// <c>NewServices</c> rather than a constructor, because every arm in both classes already routes through
/// it, so the call covers every arm present AND every arm added later; a constructor covers only today's.
/// Ordering is satisfied by construction: <c>NewServices</c> runs at the top of each arm, before
/// <c>AddDispatch</c> and before the provider is built. Re-running is safe because registration is
/// idempotent -- <c>RegisterInvoker</c> to <c>PublishManual</c> to <c>PublishUnderLock</c> replaces the
/// cell when the response type matches the conflict check, and after a reset it lands at the new epoch.
/// </para>
/// <para>
/// <b>Why it is held rather than done:</b> the hazard has ZERO current instances. Every
/// <c>ClearCache</c> caller is in another assembly and another process, so nothing in this assembly can
/// wipe the registrations today. There is no clock on it, and the change governs whether a guard arm can
/// fail, which is the worst class of edit to make in a hurry.
/// </para>
/// <para>
/// <b>Two things for whoever takes it.</b> Keep this arm regardless -- it catches a removed
/// <c>[ModuleInitializer]</c> and a changed marker type argument, neither of which a re-run survives, and
/// it is the only thing that will explain a mid-arm <c>ClearCache</c> after the provider is built. And
/// put a one-line comment at each new call site saying why a module-initialized registration is also
/// called there: the call becomes load-bearing and invisible, since deleting one of the two breaks
/// nothing while the module initializer still works.
/// </para>
/// <para>
/// <b>Do NOT reach for the other available escape.</b> Registering a custom <c>IHandlerInvoker</c> would
/// sidestep the eager precondition entirely, and it would stop the override arms exercising the invoker
/// path every consumer actually gets. That is the same silent narrowing of coverage that
/// <c>IInvocableHandler</c> was rejected for, reached through a different door.
/// </para>
/// </remarks>
public sealed class GenericHandlerInvokerRegistrationsShould
{
	[Fact]
	public void RegisterACompiledInvokerForEveryGenericHandlerFixture()
	{
		// The THREE-argument overload, deliberately. The two-argument sibling matches on the handler type
		// alone, so it answers "does this handler have ANY message registered" -- which is true even when
		// the message type is wrong, and a guard built on it would stay green through exactly the
		// mismatch it exists to catch. This overload does an exact-key lookup on the (handler, message)
		// pair, which is the property the bus requires.
		//
		// AND IT CATCHES A TRAP IT WAS NOT WRITTEN FOR, which is the cheapest coverage this arm carries:
		// the two registration APIs take their type arguments in OPPOSITE ORDER. The generated path is
		// PrecompiledDirectDispatchRegistry.RegisterActionHandler<TMessage, THandler>; the hand-written
		// one is HandlerInvokerRegistry.RegisterInvoker<THandler, TMessage>. Copying a line from one to
		// the other, which is the obvious thing to do when adding a fixture, transposes the key and fails
		// silently -- the registration succeeds, under a pair no dispatch will ever look up. Only an
		// exact-key lookup on both terms sees it; a handler-only check cannot. Keep this overload.
		(Type Handler, Type Message)[] pairs =
		[
			(typeof(HandlerRegistrationOverrideShould.ManualOverrideHandler<HandlerRegistrationOverrideShould.OverriddenAction>),
				typeof(HandlerRegistrationOverrideShould.OverriddenAction)),
			(typeof(HandlerRegistrationOverrideShould.ManualOptOutHandler<HandlerRegistrationOverrideShould.OptOutAction>),
				typeof(HandlerRegistrationOverrideShould.OptOutAction)),
			(typeof(AssemblyScanRegistrationShould.ConsumerSingleActionHandler<AssemblyScanRegistrationShould.ScanSingleAction>),
				typeof(AssemblyScanRegistrationShould.ScanSingleAction)),
		];

		foreach (var (handler, message) in pairs)
		{
			HandlerInvokerRegistry.TryGetRegisteredInvoker(handler, message, out _)
				.ShouldBeTrue(
					$"No compiled invoker for '{handler}' and message '{message}'. These are hand-registered "
					+ "in GenericHandlerInvokerRegistrations because the handler invoker source generator "
					+ "cannot emit an invoker for a generic handler declaration, and the fixtures are generic "
					+ "on purpose so that assembly scanning cannot see them. Probable causes, in order: a "
					+ "HandlerInvokerRegistry.ClearCache() call somewhere in this assembly, which is internal "
					+ "and visible here and which a module initializer cannot recover from; the "
					+ "[ModuleInitializer] attribute removed from Initialize(); or a fixture's marker type "
					+ "argument changed without its registration being changed to match.");
		}
	}
}
