// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

if (args.Length != 1 || RuntimeFeature.IsDynamicCodeSupported)
{
    Console.Error.WriteLine("Run the native executable with one actual Kafka bootstrap endpoint argument.");
    return 2;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
try
{
    var checks = await KafkaSharedConsumerExercise.RunAsync(args[0], timeout.Token);
    Console.WriteLine($"PASS Kafka shared consumer NativeAOT: checks={checks}, dynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}");
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception);
    return 1;
}
