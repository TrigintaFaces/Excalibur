// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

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
	var result = await KafkaDeadLetterEndpointIsolationExercise.RunAsync(args[0], args[1], timeout.Token);
	if (result.Checks != 68)
	{
		throw new InvalidOperationException("The native probe did not execute the entire two-endpoint isolation exercise.");
	}
	Console.WriteLine($"PASS Kafka dead-letter endpoint isolation NativeAOT: brokers=2, checks={result.Checks}, dynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}");
	return 0;
}
catch (Exception exception)
{
	Console.Error.WriteLine(exception);
	return 1;
}
