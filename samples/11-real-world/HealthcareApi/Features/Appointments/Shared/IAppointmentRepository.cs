// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

namespace HealthcareApi.Features.Appointments.Shared;

public interface IAppointmentRepository
{
	void Add(AppointmentDto appointment);
	AppointmentDto? GetById(Guid id);
	void Update(AppointmentDto appointment);
}
