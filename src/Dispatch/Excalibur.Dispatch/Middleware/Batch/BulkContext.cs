// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Routing;
using Excalibur.Dispatch.Validation;

namespace Excalibur.Dispatch.Middleware.Batch;

/// <summary>
/// A context that represents a bulk collection of contexts.
/// </summary>
internal sealed class BulkContext : IMessageContext
{
	public BulkContext(IList<IMessageContext> contexts)
	{
		if (contexts.Count == 0)
		{
			throw new InvalidOperationException("Cannot create bulk context from empty context list.");
		}

		Contexts = contexts;
		Items = new Dictionary<string, object>(StringComparer.Ordinal);
		Features = new Dictionary<Type, object>();

		// Use first context as primary context for bulk-level properties
		var primaryContext = contexts[0];
		MessageId = primaryContext.MessageId;
		CorrelationId = primaryContext.CorrelationId;
		CausationId = primaryContext.CausationId;
		RequestServices = primaryContext.RequestServices;

		// Copy features from primary context
		foreach (var kvp in primaryContext.Features)
		{
			// A batch has no single caller: the first message's caller must not stand for the others.
			if (kvp.Value is Excalibur.Dispatch.Features.MessageCallerFeature)
			{
				continue;
			}

			Features[kvp.Key] = kvp.Value;
		}

		// Copy Items metadata
		SerializerVersion = primaryContext.SerializerVersion();
		MessageVersion = primaryContext.MessageVersion();
		ContractVersion = primaryContext.ContractVersion();
		DesiredVersion = int.TryParse(primaryContext.DesiredVersion(), out var version) ? version : null;
		PartitionKey = primaryContext.PartitionKey();
		ReplyTo = primaryContext.ReplyTo();
		MessageType = primaryContext.GetMessageType();
		ContentType = primaryContext.GetContentType();
		VersionMetadata = primaryContext.VersionMetadata() as IMessageVersionMetadata;
		ValidationResult = primaryContext.ValidationResult() as IValidationResult;
		AuthorizationResult = primaryContext.AuthorizationResult() as IAuthorizationResult;
		Metadata = primaryContext.Metadata() as IMessageMetadata;
	}

	public IList<IMessageContext> Contexts { get; }

	/// <inheritdoc />
	public string? MessageId { get; set; }

	/// <inheritdoc />
	public string? CorrelationId { get; set; }

	/// <inheritdoc />
	public string? CausationId { get; set; }

	/// <inheritdoc />
	public IDispatchMessage? Message { get; set; }

	/// <inheritdoc />
	public IServiceProvider RequestServices { get; set; }

	/// <inheritdoc />
	public IDictionary<string, object> Items { get; }

	/// <inheritdoc />
	public IDictionary<Type, object> Features { get; }

	// ========================================== CLASS-ONLY PROPERTIES ==========================================

	/// <summary>
	/// Gets or sets the serializer version.
	/// </summary>
	public string? SerializerVersion { get; set; }

	/// <summary>
	/// Gets or sets the message version.
	/// </summary>
	public string? MessageVersion { get; set; }

	/// <summary>
	/// Gets or sets the contract version.
	/// </summary>
	public string? ContractVersion { get; set; }

	/// <summary>
	/// Gets or sets the desired version.
	/// </summary>
	public int? DesiredVersion { get; set; }

	/// <summary>
	/// Gets or sets the message type.
	/// </summary>
	public string? MessageType { get; set; }

	/// <summary>
	/// Gets or sets the content type.
	/// </summary>
	public string? ContentType { get; set; }

	/// <summary>
	/// Gets or sets the partition key.
	/// </summary>
	public string? PartitionKey { get; set; }

	/// <summary>
	/// Gets or sets the reply-to address.
	/// </summary>
	public string? ReplyTo { get; set; }

	/// <summary>
	/// Gets or sets the version metadata.
	/// </summary>
	public IMessageVersionMetadata? VersionMetadata { get; set; }

	/// <summary>
	/// Gets or sets the validation result.
	/// </summary>
	public IValidationResult? ValidationResult { get; set; }

	/// <summary>
	/// Gets or sets the authorization result.
	/// </summary>
	public IAuthorizationResult? AuthorizationResult { get; set; }

	/// <summary>
	/// Gets or sets the routing decision.
	/// </summary>
	public RoutingDecision? RoutingDecision { get; set; } =
		RoutingDecision.Local;

	/// <summary>
	/// Gets a value indicating whether all validation, authorization, and routing checks passed.
	/// </summary>
	public bool Success =>
		(ValidationResult?.IsValid ?? true) &&
		(AuthorizationResult?.IsAuthorized ?? true) &&
		(RoutingDecision?.IsSuccess ?? true);

	/// <summary>
	/// Gets or sets the message metadata.
	/// </summary>
	public IMessageMetadata? Metadata { get; set; }
}
