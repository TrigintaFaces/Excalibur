// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

using HealthcareApi.Features.Prescriptions.Shared;

namespace HealthcareApi.Features.Prescriptions.GetPrescription;

public record GetPrescriptionQuery(Guid PrescriptionId) : IDispatchAction<PrescriptionDto>;
