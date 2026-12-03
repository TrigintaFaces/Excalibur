// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using HealthcareApi.Features.Prescriptions.Shared;

namespace Microsoft.Extensions.DependencyInjection;

public static class PrescriptionsServiceCollectionExtensions
{
	public static IServiceCollection AddPrescriptionsFeature(this IServiceCollection services)
	{
		services.AddSingleton<IPrescriptionRepository, InMemoryPrescriptionRepository>();
		return services;
	}
}
