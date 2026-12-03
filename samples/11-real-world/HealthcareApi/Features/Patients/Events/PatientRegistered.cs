// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

namespace HealthcareApi.Features.Patients.Events;

/// <summary>
/// Domain event published when a new patient is registered.
/// The Notifications slice subscribes to this event to send a welcome message.
/// </summary>
public record PatientRegistered(Guid PatientId, string Email) : IDispatchEvent;
