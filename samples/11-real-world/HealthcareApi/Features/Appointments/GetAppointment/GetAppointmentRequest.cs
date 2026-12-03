// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Microsoft.AspNetCore.Mvc;

namespace HealthcareApi.Features.Appointments.GetAppointment;

public sealed class GetAppointmentRequest
{
	[FromRoute(Name = "id")]
	public Guid Id { get; init; }
}
