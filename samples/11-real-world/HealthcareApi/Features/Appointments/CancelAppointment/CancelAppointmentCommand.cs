// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

namespace HealthcareApi.Features.Appointments.CancelAppointment;

public record CancelAppointmentCommand(Guid AppointmentId) : IDispatchAction;
