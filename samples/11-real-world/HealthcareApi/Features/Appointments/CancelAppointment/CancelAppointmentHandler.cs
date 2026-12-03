// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using HealthcareApi.Features.Appointments.Shared;

namespace HealthcareApi.Features.Appointments.CancelAppointment;

public sealed class CancelAppointmentHandler : IActionHandler<CancelAppointmentCommand>
{
	private readonly IAppointmentRepository _repository;

	public CancelAppointmentHandler(IAppointmentRepository repository)
	{
		_repository = repository;
	}

	public ValueTask HandleAsync(CancelAppointmentCommand action, IMessageContext context, CancellationToken cancellationToken)
	{
		var appointment = _repository.GetById(action.AppointmentId)
			?? throw new KeyNotFoundException($"Appointment {action.AppointmentId} not found.");

		var cancelled = new AppointmentDto
		{
			Id = appointment.Id,
			PatientId = appointment.PatientId,
			PhysicianName = appointment.PhysicianName,
			ScheduledAt = appointment.ScheduledAt,
			Reason = appointment.Reason,
			IsCancelled = true,
		};

		_repository.Update(cancelled);
		return ValueTask.CompletedTask;
	}
}
