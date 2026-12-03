// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

// The Google Cloud Storage cold event store is not supported under Native AOT. This probe checks that a native
// application is told so twice: by the publish, which must report the registration call, and at start-up,
// where registering the provider must throw and name the package instead of leaving a store that fails on
// its first storage call.

using System.Runtime.CompilerServices;

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;

using Microsoft.Extensions.DependencyInjection;

if (RuntimeFeature.IsDynamicCodeSupported)
{
    Console.WriteLine("REFUSED: dynamic code is available; publish as Native AOT and run the native executable.");
    return 2;
}

var services = new ServiceCollection();
services.AddLogging();
try
{
    services.AddExcalibur(x => x.AddEventSourcing(es => es.UseGcsColdEventStore(gcs => gcs.BucketName("native-probe"))));
}
catch (PlatformNotSupportedException exception) when (exception.Message.Contains("Excalibur.EventSourcing.Gcs", StringComparison.Ordinal))
{
    Console.WriteLine("PASS registration refused by name: " + exception.Message);
    return 0;
}

Console.WriteLine("FAIL the provider registered on a host without dynamic code.");
return 1;
