// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using HealthcareApi.Features.Notifications;

namespace Microsoft.Extensions.DependencyInjection;

public static class NotificationsServiceCollectionExtensions
{
	public static IServiceCollection AddNotificationsFeature(this IServiceCollection services)
	{
		services.AddSingleton<INotificationService, ConsoleNotificationService>();
		return services;
	}
}
