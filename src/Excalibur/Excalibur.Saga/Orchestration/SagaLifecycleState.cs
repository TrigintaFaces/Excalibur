// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Saga.Orchestration;

internal static class SagaLifecycleState
{
    internal static void Start(SagaState state, IServiceProvider services) =>
        state.StartedAt = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

    internal static void Complete(SagaState state, IServiceProvider services)
    {
        if (state.Completed && state.CompletedAt is null)
        {
            state.CompletedAt = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        }
    }
}
