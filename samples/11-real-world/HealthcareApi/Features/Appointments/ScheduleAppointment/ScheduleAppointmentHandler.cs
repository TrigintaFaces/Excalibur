// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using HealthcareApi.Features.Appointments.Shared;

namespace HealthcareApi.Features.Appointments.ScheduleAppointment;

public sealed class ScheduleAppointmentHandler : IActionHandler<ScheduleAppointmentCommand, ScheduleAppointmentResult>
{
	private readonly IAppointmentRepository _repository;

	public ScheduleAppointmentHandler(IAppointmentRepository repository)
	{
		_repository = repository;
	}

	public ValueTask<ScheduleAppointmentResult> HandleAsync(
		ScheduleAppointmentCommand action,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		var appointmentId = Guid.NewGuid();

		_repository.Add(new AppointmentDto
		{
			Id = appointmentId,
			PatientId = action.PatientId,
			PhysicianName = action.PhysicianName,
			ScheduledAt = action.ScheduledAt,
			Reason = action.Reason,
		});

		return ValueTask.FromResult(new ScheduleAppointmentResult { AppointmentId = appointmentId });
	}
}
