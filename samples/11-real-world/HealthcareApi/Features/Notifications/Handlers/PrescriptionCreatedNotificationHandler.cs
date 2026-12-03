// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using HealthcareApi.Features.Prescriptions.Events;

namespace HealthcareApi.Features.Notifications.Handlers;

public sealed class PrescriptionCreatedNotificationHandler : IEventHandler<PrescriptionCreated>
{
	private readonly INotificationService _notifications;

	public PrescriptionCreatedNotificationHandler(INotificationService notifications)
	{
		_notifications = notifications;
	}

	public async ValueTask HandleAsync(PrescriptionCreated eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		await _notifications.SendAsync(
			$"patient-{eventMessage.PatientId}",
			"New Prescription",
			$"A prescription for {eventMessage.Medication} has been created.",
			cancellationToken).ConfigureAwait(false);
	}
}
