// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;
using Excalibur.A3.Governance.Provisioning;
using Excalibur.A3.Governance.SeparationOfDuties;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.A3.Governance;

/// <summary>
/// Completes the provisioning workflow by creating the actual grant after all
/// approval steps have passed. Performs idempotency checks before creating the grant via
/// <see cref="IGrantStore"/>; separation of duties is enforced by that write, and a refused write
/// marks the request failed.
/// </summary>
/// <remarks>
/// <para>
/// This service is framework-internal. Consumers interact with provisioning through
/// the <see cref="IProvisioningStore"/> and the approval workflow -- the completion
/// wiring is handled automatically after the last approval step.
/// </para>
/// <para>
/// A singleton over a scoped grant store: each completion resolves the store in a scope of its own.
/// </para>
/// </remarks>
internal sealed partial class ProvisioningCompletionService(
	IProvisioningStore provisioningStore,
	IServiceScopeFactory scopeFactory,
	ILogger<ProvisioningCompletionService> logger)
{
	/// <summary>
	/// Completes provisioning for the specified request by creating the grant.
	/// </summary>
	/// <param name="requestId">The provisioning request identifier.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>
	/// <see langword="true"/> if the grant was created (or already existed);
	/// <see langword="false"/> if the request was not in Approved state or provisioning failed.
	/// </returns>
	public async Task<bool> CompleteProvisioningAsync(string requestId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(requestId);

		var scope = scopeFactory.CreateAsyncScope();
		await using (scope.ConfigureAwait(false))
		{
			return await CompleteAsync(scope.ServiceProvider.GetRequiredService<IGrantStore>(), requestId, cancellationToken)
				.ConfigureAwait(false);
		}
	}

	private async Task<bool> CompleteAsync(IGrantStore grantStore, string requestId, CancellationToken cancellationToken)
	{

		LogProvisioningCompletionStarted(logger, requestId);

		// 1. Load the request
		var request = await provisioningStore.GetRequestAsync(requestId, cancellationToken)
			.ConfigureAwait(false);

		if (request is null)
		{
			LogProvisioningCompletionFailed(logger, requestId, "Request not found.");
			return false;
		}

		if (request.Status != ProvisioningRequestStatus.Approved)
		{
			LogProvisioningCompletionFailed(logger, requestId, $"Request status is {request.Status}, expected Approved.");
			return false;
		}

		// A provisioning request can only become a grant if it names the tenant the grant will belong to.
		if (string.IsNullOrEmpty(request.TenantId))
		{
			LogProvisioningCompletionFailed(logger, requestId, "Request does not specify a tenant.");
			return false;
		}

		var tenantId = request.TenantId;

		// 2. Idempotency check: does the grant already exist?
		var grantExists = await grantStore.GrantExistsAsync(
			request.UserId,
			tenantId,
			request.GrantType,
			request.GrantScope,
			cancellationToken).ConfigureAwait(false);

		if (grantExists)
		{
			LogProvisioningGrantAlreadyExists(logger, requestId, request.UserId, request.GrantScope);

			// Mark as provisioned (idempotent) and return
			var provisionedSummary = request with { Status = ProvisioningRequestStatus.Provisioned };
			await provisioningStore.SaveRequestAsync(provisionedSummary, cancellationToken)
				.ConfigureAwait(false);
			return true;
		}

		// 3. Create the grant. Separation of duties is enforced by the grant write itself, under the grant's own
		// tenant, with the same rule every other grant path gets; a refusal fails the request.
		var grant = new Grant(
			UserId: request.UserId,
			FullName: null,
			TenantId: tenantId,
			GrantType: request.GrantType,
			Qualifier: request.GrantScope,
			ExpiresOn: request.RequestedExpiry,
			GrantedBy: "ProvisioningCompletionService",
			GrantedOn: DateTimeOffset.UtcNow);

		try
		{
			await grantStore.SaveGrantAsync(grant, cancellationToken).ConfigureAwait(false);
		}
		catch (SoDViolationException refused)
		{
			LogProvisioningCompletionFailed(logger, requestId, refused.Message);

			var failedSummary = request with { Status = ProvisioningRequestStatus.Failed };
			await provisioningStore.SaveRequestAsync(failedSummary, cancellationToken)
				.ConfigureAwait(false);
			return false;
		}

		LogProvisioningGrantCreated(logger, requestId, request.UserId, request.GrantScope);

		// 4. Mark request as provisioned
		var completedSummary = request with { Status = ProvisioningRequestStatus.Provisioned };
		await provisioningStore.SaveRequestAsync(completedSummary, cancellationToken)
			.ConfigureAwait(false);

		return true;
	}

	[LoggerMessage(EventId = 3560, Level = LogLevel.Information, Message = "Provisioning completion started for request '{RequestId}'.")]
	private static partial void LogProvisioningCompletionStarted(ILogger logger, string requestId);

	[LoggerMessage(EventId = 3561, Level = LogLevel.Information, Message = "Grant already exists for provisioning request '{RequestId}' (user '{UserId}', scope '{GrantScope}'). Marking idempotent.")]
	private static partial void LogProvisioningGrantAlreadyExists(ILogger logger, string requestId, string userId, string grantScope);

	[LoggerMessage(EventId = 3562, Level = LogLevel.Information, Message = "Grant created for provisioning request '{RequestId}' (user '{UserId}', scope '{GrantScope}').")]
	private static partial void LogProvisioningGrantCreated(ILogger logger, string requestId, string userId, string grantScope);

	[LoggerMessage(EventId = 3563, Level = LogLevel.Warning, Message = "Provisioning completion failed for request '{RequestId}': {Reason}")]
	private static partial void LogProvisioningCompletionFailed(ILogger logger, string requestId, string reason);
}
