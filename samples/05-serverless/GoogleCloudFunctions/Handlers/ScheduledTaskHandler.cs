// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using GoogleCloudFunctionsSample.Messages;

using Microsoft.Extensions.Logging;

namespace GoogleCloudFunctionsSample.Handlers;

/// <summary>
/// Handles scheduled task events.
/// </summary>
public sealed class ScheduledTaskHandler : IEventHandler<ScheduledTaskEvent>
{
	private readonly ILogger<ScheduledTaskHandler> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="ScheduledTaskHandler"/> class.
	/// </summary>
	/// <param name="logger">The logger instance.</param>
	public ScheduledTaskHandler(ILogger<ScheduledTaskHandler> logger)
	{
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}

	/// <inheritdoc/>
	public ValueTask HandleAsync(ScheduledTaskEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(eventMessage);

		_logger.LogInformation(
			"Scheduled task {TaskId} '{TaskName}' executed at {ExecutedAt}",
			eventMessage.TaskId,
			eventMessage.TaskName,
			eventMessage.ExecutedAt);

		// In a real application, you might:
		// 1. Generate reports stored in Cloud Storage
		// 2. Clean up expired data in Firestore
		// 3. Trigger batch processing in Dataflow

		return ValueTask.CompletedTask;
	}
}
