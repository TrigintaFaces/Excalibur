// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

namespace HealthcareApi.Features.Appointments.Events;

/// <summary>
/// Published when an appointment is scheduled. The Notifications slice reacts to this.
/// </summary>
public record AppointmentScheduled(
	Guid AppointmentId,
	Guid PatientId,
	string PhysicianName,
	DateTimeOffset ScheduledAt) : IDispatchEvent;
