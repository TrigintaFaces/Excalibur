// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Compliance;
using Excalibur.Security;

using MessageEncryptionSample.Messages;

using Microsoft.Extensions.Logging;

namespace MessageEncryptionSample.Handlers;

/// <summary>
/// Handler that processes customer events and demonstrates field-level decryption.
/// </summary>
public sealed class CustomerCreatedHandler : IEventHandler<CustomerCreatedEvent>
{
	private readonly IMessageEncryptionService _encryptionService;
	private readonly ILogger<CustomerCreatedHandler> _logger;

	public CustomerCreatedHandler(
		IMessageEncryptionService encryptionService,
		ILogger<CustomerCreatedHandler> logger)
	{
		_encryptionService = encryptionService;
		_logger = logger;
	}

	public async ValueTask HandleAsync(CustomerCreatedEvent message, IMessageContext context, CancellationToken cancellationToken)
	{
		_logger.LogInformation(
			"Processing customer created event for {CustomerId}",
			message.CustomerId);

		// Create PII encryption context for decryption
		var piiContext = new EncryptionContext
		{
			Purpose = "pii-field",
			Classification = DataClassification.Confidential
		};

		// Demonstrate decryption for authorized operations only
		// In production, this would be guarded by authorization checks
		try
		{
			var decryptedEmail = await _encryptionService.DecryptMessageAsync(
				message.EncryptedEmail,
				piiContext,
				cancellationToken).ConfigureAwait(false);

			_logger.LogInformation(
				"Customer {CustomerId} email decrypted for notification service",
				message.CustomerId);

			// Simulate sending welcome email (decrypted data used temporarily)
			_logger.LogDebug("Would send welcome email to decrypted address");
		}
		catch (Exception ex)
		{
			_logger.LogError(
				ex,
				"Failed to decrypt customer data for {CustomerId}",
				message.CustomerId);
		}
	}
}
