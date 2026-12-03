// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;
using Excalibur.A3.Governance.SeparationOfDuties;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.A3.Governance;

/// <summary>
/// Dispatch middleware that intercepts grant commands and evaluates SoD policies
/// before allowing the grant to proceed.
/// </summary>
/// <remarks>
/// <para>
/// Identifies grant commands via the <see cref="IGrantCommand"/> marker interface
/// to extract <c>UserId</c>, <c>Qualifier</c>, and <c>GrantType</c> without reflection.
/// </para>
/// <para>
/// When a SoD conflict is detected with severity at or above
/// <see cref="SoDOptions.MinimumEnforcementSeverity"/>, the middleware short-circuits
/// the pipeline with a failure result. Conflicts below the threshold are logged as warnings.
/// </para>
/// </remarks>
internal sealed partial class SoDPreventiveMiddleware(
	ISoDEvaluator evaluator,
	IOptions<SoDOptions> options,
	ILogger<SoDPreventiveMiddleware> logger) : IDispatchMiddleware
{
	/// <inheritdoc />
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Authorization;

	/// <inheritdoc />
	public async ValueTask<IMessageResult> InvokeAsync(
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		if (message is not IGrantCommand grantCommand
			|| string.IsNullOrEmpty(grantCommand.UserId)
			|| string.IsNullOrEmpty(grantCommand.Qualifier))
		{
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		var opts = options.Value;
		if (!opts.EnablePreventiveEnforcement)
		{
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		IReadOnlyList<SoDConflict> blockingConflicts;
		IReadOnlyList<SoDConflict> warnings;
		try
		{
			// The same decision the grant write makes (SoDEnforcingGrantStore): one evaluator, one severity rule.
			(blockingConflicts, warnings) = await SoDGrantEnforcement.DecideAsync(
				evaluator,
				opts,
				grantCommand.UserId,
				[new SoDProposedGrant(
					grantCommand.Qualifier,
					grantCommand.GrantType,

				// The AMBIENT tenant, and deliberately NOT TenantContextHolder.AmbientContext.TenantId,
				// which never answers null: on a tenanted host with no scope established that would hand the
				// evaluator the untenanted sentinel, and the proposed role would be expanded in the wrong
				// partition -- missing conflicts while looking like it evaluated. Null here is honest, and
				// the evaluator's documented fallback covers it. IGrantCommand carries no tenant of its own.
				TenantContextHolder.Current)],
				replacedGrantType: null,
				cancellationToken).ConfigureAwait(false);
		}
		catch (InvalidOperationException declined)
		{
			// FAIL CLOSED. A PREVENTIVE control that could not evaluate must not let the grant through --
			// that is precisely the outcome it exists to prevent. Refused cleanly, with the reason, rather
			// than letting the exception escape as an unhandled fault: the caller gets something actionable
			// and the grant does not happen.
			LogSoDNotEvaluated(logger, grantCommand.UserId, grantCommand.Qualifier, declined.Message);

			return MessageResult.Failed(
				$"Separation of duties could not be evaluated for granting '{grantCommand.Qualifier}' to "
				+ $"user '{grantCommand.UserId}', so the grant is refused rather than allowed unchecked. "
				+ declined.Message);
		}

		foreach (var conflict in warnings)
		{
			LogSoDWarning(logger, conflict.PolicyId, grantCommand.UserId,
				conflict.ConflictingItem1, conflict.ConflictingItem2);
		}

		if (blockingConflicts.Count > 0)
		{
			var firstConflict = blockingConflicts[0];
			LogSoDBlocked(logger, firstConflict.PolicyId, grantCommand.UserId,
				grantCommand.Qualifier, blockingConflicts.Count);
			return MessageResult.Failed(
				$"SoD violation: policy '{firstConflict.PolicyId}' prevents granting '{grantCommand.Qualifier}' to user '{grantCommand.UserId}'. " +
				$"{blockingConflicts.Count} conflict(s) detected.");
		}

		return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
	}

	[LoggerMessage(EventId = 3510, Level = LogLevel.Warning,
		Message = "SoD warning: policy '{PolicyId}' detects conflict for user '{UserId}' between '{Item1}' and '{Item2}' (below enforcement threshold).")]
	private static partial void LogSoDWarning(ILogger logger, string policyId, string userId, string item1, string item2);

	[LoggerMessage(EventId = 3512, Level = LogLevel.Error,
		Message = "SoD NOT EVALUATED for user '{UserId}' and '{Qualifier}': {Reason} The grant was refused.")]
	private static partial void LogSoDNotEvaluated(ILogger logger, string userId, string qualifier, string reason);

	[LoggerMessage(EventId = 3511, Level = LogLevel.Warning,
		Message = "SoD BLOCKED: policy '{PolicyId}' prevents granting '{Qualifier}' to user '{UserId}'. {ConflictCount} conflict(s).")]
	private static partial void LogSoDBlocked(ILogger logger, string policyId, string userId, string qualifier, int conflictCount);
}
