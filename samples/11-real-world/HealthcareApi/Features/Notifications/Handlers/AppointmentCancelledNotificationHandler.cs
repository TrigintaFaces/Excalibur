// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using HealthcareApi.Features.Appointments.Events;

namespace HealthcareApi.Features.Notifications.Handlers;

public sealed class AppointmentCancelledNotificationHandler : IEventHandler<AppointmentCancelled>
{
	private readonly INotificationService _notifications;

	public AppointmentCancelledNotificationHandler(INotificationService notifications)
	{
		_notifications = notifications;
	}

	public async ValueTask HandleAsync(AppointmentCancelled eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		await _notifications.SendAsync(
			$"patient-{eventMessage.PatientId}",
			"Appointment Cancelled",
			$"Your appointment {eventMessage.AppointmentId} has been cancelled.",
			cancellationToken).ConfigureAwait(false);
	}
}
