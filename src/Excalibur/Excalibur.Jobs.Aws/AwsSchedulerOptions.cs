// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Jobs.Aws;

/// <summary>
/// Configuration options for AWS EventBridge Scheduler integration.
/// </summary>
public sealed class AwsSchedulerOptions
{
	/// <summary>
	/// Gets or sets the ARN of the target resource (e.g., Lambda function, SQS queue).
	/// </summary>
	/// <value> The target ARN for job execution. </value>
	public string? TargetArn { get; set; }

	/// <summary>
	/// Gets or sets the ARN of the IAM role that EventBridge Scheduler assumes to invoke the target.
	/// </summary>
	/// <value> The execution role ARN. </value>
	public string? ExecutionRoleArn { get; set; }

	/// <summary>
	/// Gets or sets the time zone for schedule expressions.
	/// </summary>
	/// <value> The time zone. Defaults to "UTC". </value>
	public string TimeZone { get; set; } = "UTC";

	/// <summary>
	/// Gets or sets the EventBridge Scheduler schedule group that schedules are created in and deleted from.
	/// </summary>
	/// <remarks>
	/// The group must already exist; this provider does not create it. Every account has a group named
	/// "default". A schedule is addressed by its group and name together, so a job scheduled under one group
	/// is not found for deletion under another.
	/// </remarks>
	/// <value> The schedule group name. Defaults to "default". </value>
	public string ScheduleGroup { get; set; } = "default";

	/// <summary>
	/// Gets or sets how long EventBridge Scheduler keeps retrying an invocation of the target before giving up.
	/// </summary>
	/// <remarks> Sent as the retry policy of every schedule this provider creates. </remarks>
	/// <value> The maximum age in seconds, from 60 to 86400. Defaults to 86400 (24 hours). </value>
	public int MaximumEventAgeInSeconds { get; set; } = 86400;

	/// <summary>
	/// Gets or sets the maximum number of times EventBridge Scheduler retries when the target returns an error.
	/// </summary>
	/// <remarks>
	/// Sent as the retry policy of every schedule this provider creates, in place of the service's own default.
	/// </remarks>
	/// <value> The maximum retry attempts, from 0 to 185. Defaults to 3. </value>
	public int RetryPolicyMaximumRetryAttempts { get; set; } = 3;
}
