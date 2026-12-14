// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Helpers;

/// <summary>Excludes unrelated fixture handlers after exercising the real assembly registration path.</summary>
internal static class HandlerCompositionIsolation
{
    internal static void RetainHandlerContracts(IServiceCollection services, params Type[] closedServiceTypes)
    {
        var subjects = services.Where(descriptor => closedServiceTypes.Contains(descriptor.ServiceType)).ToArray();
        var infrastructure = services.Where(descriptor => !IsHandlerContract(descriptor.ServiceType)).ToArray();
        for (var index = services.Count - 1; index >= 0; index--)
        {
            var serviceType = services[index].ServiceType;
            if (IsHandlerContract(serviceType) && !closedServiceTypes.Contains(serviceType))
            {
                services.RemoveAt(index);
            }
        }

        // Retain the scanner's actual subject descriptors: replacement here could hide an incorrect
        // implementation, lifetime, instance, factory, or precedence decision in the code under test.
        services.Where(descriptor => closedServiceTypes.Contains(descriptor.ServiceType)).ShouldBe(subjects);
        services.Where(descriptor => !IsHandlerContract(descriptor.ServiceType)).ShouldBe(infrastructure);
    }

    private static bool IsHandlerContract(Type serviceType)
    {
        if (!serviceType.IsGenericType)
        {
            return false;
        }

        var definition = serviceType.GetGenericTypeDefinition();
        return definition == typeof(IActionHandler<>) || definition == typeof(IActionHandler<,>)
            || definition == typeof(IEventHandler<>) || definition == typeof(IDocumentHandler<>);
    }
}
