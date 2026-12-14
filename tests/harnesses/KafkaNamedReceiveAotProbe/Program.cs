// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

if (args.Length != 2 || RuntimeFeature.IsDynamicCodeSupported)
{
    Console.Error.WriteLine("Run the native executable with two distinct actual Kafka bootstrap endpoints.");
    return 2;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
try
{
    var isolation = await KafkaNamedReceiveExercise.RunIsolationAsync(args[0], args[1], timeout.Token);
    if (isolation != KafkaNamedReceiveExercise.IsolationChecks)
    {
        throw new InvalidOperationException("The native probe did not execute all isolation checks.");
    }
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"PASS Kafka named receive isolation arm: brokers=2, checks={isolation}"));
    var alias = await KafkaNamedReceiveExercise.RunDefaultAliasAsync(args[0], args[1], timeout.Token);
    if (alias != KafkaNamedReceiveExercise.AliasChecks)
    {
        throw new InvalidOperationException("The native probe did not execute all raw-alias checks.");
    }
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"PASS Kafka named receive raw alias arm: checks={alias}"));
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"PASS Kafka named receive NativeAOT: brokers=2, checks={isolation + alias}, dynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}"));
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception);
    return 1;
}
