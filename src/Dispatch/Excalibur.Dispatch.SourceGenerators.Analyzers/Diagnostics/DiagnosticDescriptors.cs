// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.CodeAnalysis;

namespace Excalibur.Dispatch.SourceGenerators.Analyzers;

/// <summary>
/// Central diagnostic descriptors for Dispatch analyzers.
/// </summary>
/// <remarks>
/// <para>
/// Diagnostic ID range: DISP001-DISP099 (reserved for analyzer diagnostics).
/// These do NOT overlap with LoggerMessage Event IDs (1-4999) or generator diagnostics (HND001+).
/// </para>
/// </remarks>
internal static class DiagnosticDescriptors
{
	/// <summary>
	/// Category for handler-related diagnostics.
	/// </summary>
	private const string HandlersCategory = "Excalibur.Dispatch.Messaging.Handlers";

	/// <summary>
	/// Category for AOT compatibility diagnostics.
	/// </summary>
	private const string CompatibilityCategory = "Excalibur.Dispatch.Compatibility";

	/// <summary>
	/// DISP001: Handler Not Discoverable.
	/// </summary>
	/// <remarks>
	/// Warning when an open generic class implements a handler interface: the generated registration
	/// cannot name it, so AddDiscoveredHandlers() does not register it.
	/// </remarks>
	public static readonly DiagnosticDescriptor HandlerNotDiscoverable = new(
		id: "DISP001",
		title: "Handler may not be discoverable",
		messageFormat: "Handler '{0}' implements {1} but may not be discovered by source generators",
		category: HandlersCategory,
		defaultSeverity: DiagnosticSeverity.Warning,
		isEnabledByDefault: true,
		description: "The source generator registers every closed handler class. An open generic handler class cannot be named in the generated registration, so AddDiscoveredHandlers() does not register it; register a closed type for each message instead.",
		helpLinkUri: "https://docs.excalibur-dispatch.dev/docs/diagnostics/DISP001");

	/// <summary>
	/// DISP003: Reflection Without AOT Annotation.
	/// </summary>
	/// <remarks>
	/// Warning when reflection-based methods are used without proper AOT annotations.
	/// This may cause issues in Native AOT deployment scenarios.
	/// </remarks>
	public static readonly DiagnosticDescriptor ReflectionWithoutAotAnnotation = new(
		id: "DISP003",
		title: "Reflection usage without AOT annotation",
		messageFormat: "Method '{0}' uses {1} without AOT annotation",
		category: CompatibilityCategory,
		defaultSeverity: DiagnosticSeverity.Warning,
		isEnabledByDefault: true,
		description: "Reflection-based operations should be annotated with [RequiresDynamicCode] or [DynamicallyAccessedMembers] to ensure proper behavior in Native AOT scenarios.",
		helpLinkUri: "https://docs.excalibur-dispatch.dev/docs/diagnostics/DISP003");

	/// <summary>
	/// DISP005: Handler Should Be Sealed.
	/// </summary>
	/// <remarks>
	/// Warning when a concrete handler class is not sealed. Sealed handlers enable JIT devirtualization
	/// and prevent accidental inheritance of framework handler types.
	/// </remarks>
	public static readonly DiagnosticDescriptor HandlerShouldBeSealed = new(
		id: "DISP005",
		title: "Handler should be sealed",
		messageFormat: "Handler '{0}' should be declared 'sealed' for optimal performance and to prevent accidental inheritance",
		category: HandlersCategory,
		defaultSeverity: DiagnosticSeverity.Warning,
		isEnabledByDefault: true,
		description: "Concrete handler classes should be sealed to enable JIT devirtualization, reduce vtable overhead, and prevent accidental inheritance. Add the 'sealed' modifier to the class declaration.",
		helpLinkUri: "https://docs.excalibur-dispatch.dev/docs/diagnostics/DISP005");

	/// <summary>
	/// DISP006: Message Type Missing Dispatch Interface.
	/// </summary>
	/// <remarks>
	/// Warning when a class used as a type argument to DispatchAsync does not implement
	/// IDispatchAction, IDispatchEvent, or IDispatchMessage.
	/// </remarks>
	public static readonly DiagnosticDescriptor MessageTypeMissingInterface = new(
		id: "DISP006",
		title: "Message type should implement a dispatch interface",
		messageFormat: "Type '{0}' is used as a dispatch message but does not implement IDispatchAction<T>, IDispatchEvent, or IDispatchMessage. The dispatcher may not be able to route this message.",
		category: HandlersCategory,
		defaultSeverity: DiagnosticSeverity.Warning,
		isEnabledByDefault: true,
		description: "Message types dispatched through IDispatcher should implement one of the dispatch marker interfaces (IDispatchAction<T>, IDispatchEvent, or IDispatchMessage) to ensure correct routing and handler resolution.",
		helpLinkUri: "https://docs.excalibur-dispatch.dev/docs/diagnostics/DISP006");

	/// <summary>
	/// DISP007: Handlers Registered By Assembly Scanning In A Trimmed Project.
	/// </summary>
	/// <remarks>
	/// Warning when a project that sets PublishAot, PublishTrimmed or IsAotCompatible registers
	/// handlers with AddHandlersFromAssembly or AddHandlersFromEntryAssembly.
	/// </remarks>
	public static readonly DiagnosticDescriptor ReflectionHandlerRegistrationInTrimmedProject = new(
		id: "DISP007",
		title: "Use the generated handler registration in a trimmed or ahead-of-time project",
		messageFormat: "'{0}' finds handlers by reflection, but this project sets {1}; a handler reached only by the scan can be trimmed away and its messages go unhandled at run time. Use dispatch.AddDiscoveredHandlers() instead.",
		category: CompatibilityCategory,
		defaultSeverity: DiagnosticSeverity.Warning,
		isEnabledByDefault: true,
		description: "AddHandlersFromAssembly and AddHandlersFromEntryAssembly discover handlers with Assembly.GetTypes(). Under trimming or Native AOT the trimmer cannot see handlers reached only that way. AddDiscoveredHandlers(), emitted by the source generator bundled in Excalibur.Dispatch, registers the same handlers by name at compile time.",
		helpLinkUri: "https://docs.excalibur-dispatch.dev/docs/diagnostics/DISP007");

	/// <summary>
	/// DISP008: Domain Event Declares No Message Name.
	/// </summary>
	/// <remarks>
	/// Warning when a concrete type implementing IDomainEvent carries no MessageName attribute in a project
	/// that references event sourcing.
	/// </remarks>
	public static readonly DiagnosticDescriptor DomainEventMissingMessageName = new(
		id: "DISP008",
		title: "A stored domain event must declare its message name",
		messageFormat: "'{0}' implements IDomainEvent but declares no [MessageName]; appending it to an event store fails at run time. Add [MessageName(\"...\")] and choose the name once, because it is permanent.",
		category: CompatibilityCategory,
		defaultSeverity: DiagnosticSeverity.Warning,
		isEnabledByDefault: true,
		description: "An event is stored under the name it declares, never under a name derived from its type, so that moving or renaming the type does not make stored events unreadable. The run-time check for a missing name enumerates an assembly's types, which a trimmed or ahead-of-time compiled application cannot do completely. This diagnostic reports the same condition at build time. It is reported only in projects that reference event sourcing.",
		helpLinkUri: "https://docs.excalibur-dispatch.dev/docs/diagnostics/DISP008");

	/// <summary>
	/// DISP009: Dispatch Inside A Handler Names No Context.
	/// </summary>
	/// <remarks>
	/// Warning when a handler that was handed its message context dispatches a follow-up message without
	/// passing a context, so the follow-up is not linked to the message being handled.
	/// </remarks>
	public static readonly DiagnosticDescriptor ContextFreeDispatchInHandler = new(
		id: "DISP009",
		title: "A dispatch inside a handler should go through the handler's context",
		messageFormat: "This dispatch names no context, so the message starts a new root unless the host registered the message context accessor. Pass '{0}.CreateChildContext()' to make it a child of the message being handled.",
		category: HandlersCategory,
		defaultSeverity: DiagnosticSeverity.Warning,
		isEnabledByDefault: true,
		description: "A handler receives the context of the message it is handling as a parameter. A follow-up message dispatched with DispatchAsync(message, cancellationToken) is linked to that message only on a host that registered the ambient context accessor; on any other host it starts a new root and loses the correlation, causation, tenant and user. Passing context.CreateChildContext() makes the link explicit and costs nothing when unused. The check is lexical: it reports every such call written inside a HandleAsync method that has an IMessageContext parameter, including calls inside lambdas and local functions, and it does not see calls made by methods the handler calls.",
		helpLinkUri: "https://docs.excalibur-dispatch.dev/docs/diagnostics/DISP009");

	/// <summary>
	/// DISP010: Aggregate Declares No Stream Name.
	/// </summary>
	/// <remarks>
	/// Warning when a concrete aggregate carries no StreamName attribute in a project that references event
	/// sourcing. The sibling of DISP008, which reports the same omission on an event.
	/// </remarks>
	public static readonly DiagnosticDescriptor AggregateMissingStreamName = new(
		id: "DISP010",
		title: "An event-sourced aggregate must declare its stream name",
		messageFormat: "'{0}' derives from AggregateRoot but declares no [StreamName]; registering a repository for it fails at startup. Add [StreamName(\"...\")] and choose the name once, because it is permanent.",
		category: CompatibilityCategory,
		defaultSeverity: DiagnosticSeverity.Warning,
		isEnabledByDefault: true,
		description: "An aggregate's events are stored under the stream category it declares, never under a name derived from its type. A derived name would make renaming the class re-address the stream, which is a refactor in every editor and would leave the existing events unreachable while the aggregate silently loaded an empty history and started again at version zero. Declaring the name is therefore required rather than defaulted, and this diagnostic reports the omission at build time instead of at the startup registration that would otherwise refuse it. It is reported only in projects that reference event sourcing, so a domain library whose aggregates are never event-sourced is not asked for a name it does not need.",
		helpLinkUri: "https://docs.excalibur-dispatch.dev/docs/diagnostics/DISP010");
}
