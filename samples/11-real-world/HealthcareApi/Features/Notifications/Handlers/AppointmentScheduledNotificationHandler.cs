// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using HealthcareApi.Features.Appointments.Events;

namespace HealthcareApi.Features.Notifications.Handlers;

/// <summary>
/// Cross-slice event handler: reacts to AppointmentScheduled from the Appointments slice.
/// This demonstrates how vertical slices communicate via domain events.
/// </summary>
public sealed class AppointmentScheduledNotificationHandler : IEventHandler<AppointmentScheduled>
{
	private readonly INotificationService _notifications;

	public AppointmentScheduledNotificationHandler(INotificationService notifications)
	{
		_notifications = notifications;
	}

	public async ValueTask HandleAsync(AppointmentScheduled eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		await _notifications.SendAsync(
			$"patient-{eventMessage.PatientId}",
			"Appointment Confirmed",
			$"Your appointment with {eventMessage.PhysicianName} is scheduled for {eventMessage.ScheduledAt:g}.",
			cancellationToken).ConfigureAwait(false);
	}
}
