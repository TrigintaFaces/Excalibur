// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Reflection;

namespace Excalibur.EventSourcing.Tests.Benchmarks;

internal static class BenchmarkBuild
{
    internal static void RequireOptimizedTestAssembly() =>
        Assert.SkipUnless(
            typeof(BenchmarkBuild).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled != true,
            "BenchmarkDotNet runner tests require an optimized test assembly. Run dotnet test -c Release.");
}
