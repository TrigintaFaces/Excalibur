// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// Represents a registered handler entry in the message handler registry, containing metadata about the relationship between a message type
/// and its corresponding handler implementation. This record maintains the essential information needed for message routing and handler activation.
/// </summary>
/// <remarks>
/// Handler registry entries are used by the message dispatching infrastructure to route messages to appropriate handlers based on message
/// type. The entry includes information about whether the handler expects a response, enabling proper handling of both commands and queries
/// in the CQRS pattern implementation.
/// </remarks>
/// <param name="messageType"> The type of message that this handler can process. </param>
/// <param name="handlerType"> The type of the handler implementation that processes the message. </param>
/// <param name="expectsResponse"> Indicates whether this handler returns a response after processing. </param>
/// <param name="responseType">
/// The declared response type, when supplied by handler composition. A complete compiled invocation registration
/// can supply omitted response metadata; omission does not enable reflective invocation. A capability-only
/// response entry requires this metadata and a prebound compiled result contract before handler activation.
/// </param>
internal sealed class HandlerRegistryEntry(
	Type messageType,
	[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] Type handlerType,
	bool expectsResponse,
	Type? responseType = null) : IHandlerRegistryEntry
{
	/// <summary>
	/// Gets the type of message that this handler can process. This type is used for message routing and handler resolution during dispatch operations.
	/// </summary>
	/// <value> A <see cref="Type" /> representing the message type that the registered handler can process. </value>
	/// <remarks>
	/// The message type serves as the primary key for handler lookup during message processing. It must match the generic type parameter of
	/// the handler implementation to ensure type safety during handler invocation.
	/// </remarks>
	public Type MessageType { get; } = messageType;

	/// <summary>
	/// Gets the type of the handler implementation that processes messages of the associated message type. This type is used for handler
	/// activation and dependency injection during message processing.
	/// </summary>
	/// <value> A <see cref="Type" /> representing the handler implementation that will process the message. </value>
	/// <remarks>
	/// The handler type must implement the appropriate handler interface (IActionHandler, IEventHandler, etc.) and be registered in the
	/// dependency injection container for successful activation. This type information enables the framework to instantiate the correct
	/// handler at runtime. DynamicallyAccessedMembers annotation preserves PublicProperties for reflection-based context injection.
	/// </remarks>
	[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
	public Type HandlerType { get; } = handlerType;

	/// <summary>
	/// Gets a value indicating whether this handler returns a response after processing the message. This property distinguishes between
	/// command handlers (no response) and query handlers (with response).
	/// </summary>
	/// <value> <c> true </c> if the handler returns a response; <c> false </c> if it processes messages without returning data. </value>
	/// <remarks>
	/// Both command and query operations are awaited. A command completes without a declared typed response;
	/// a query additionally returns its response through the selected compiled result contract.
	/// </remarks>
	public bool ExpectsResponse { get; } = expectsResponse;

	/// <summary>
	/// Gets the declared response type supplied by handler composition, or <see langword="null" /> when none
	/// was supplied. A selected compiled invocation registration can carry its own response contract.
	/// </summary>
	/// <remarks>
	/// Custom invokers without a canonical invocation registration require a prebound compiled result factory
	/// for a non-null response type. A null type selects an untyped contract, which can still preserve a raw value.
	/// </remarks>
	public Type? ResponseType { get; } = responseType;
}
