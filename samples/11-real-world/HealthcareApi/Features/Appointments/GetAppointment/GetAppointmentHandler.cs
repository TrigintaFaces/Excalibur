// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using HealthcareApi.Features.Appointments.Shared;

namespace HealthcareApi.Features.Appointments.GetAppointment;

public sealed class GetAppointmentHandler : IActionHandler<GetAppointmentQuery, AppointmentDto>
{
	private readonly IAppointmentRepository _repository;

	public GetAppointmentHandler(IAppointmentRepository repository)
	{
		_repository = repository;
	}

	public ValueTask<AppointmentDto> HandleAsync(GetAppointmentQuery action, IMessageContext context, CancellationToken cancellationToken)
	{
		var appointment = _repository.GetById(action.AppointmentId)
			?? throw new KeyNotFoundException($"Appointment {action.AppointmentId} not found.");

		return ValueTask.FromResult(appointment);
	}
}
