// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

using HealthcareApi.Features.Appointments.Shared;

namespace HealthcareApi.Features.Appointments.ScheduleAppointment;

public record ScheduleAppointmentCommand(
	Guid PatientId,
	string PhysicianName,
	DateTimeOffset ScheduledAt,
	string Reason) : IDispatchAction<ScheduleAppointmentResult>;
