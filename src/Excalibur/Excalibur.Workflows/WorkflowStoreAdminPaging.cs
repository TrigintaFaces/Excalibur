// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>The page size an admin query uses: the filter's, defaulted when not positive and capped.</summary>
internal static class WorkflowStoreAdminPaging
{
    internal const int DefaultTake = 50;
    internal const int MaxTake = 1000;

    internal static int Take(WorkflowQueryFilter filter) => filter.Take <= 0 ? DefaultTake : Math.Min(filter.Take, MaxTake);
}
