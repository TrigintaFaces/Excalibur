// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

if (args.Length != 1 || RuntimeFeature.IsDynamicCodeSupported)
{
	Console.Error.WriteLine("Run the native executable with one actual Kafka bootstrap endpoint argument.");
	return 2;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
try
{
	var ordinary = await KafkaDeadLetterConfirmationExercise.RunAsync(args[0], false, timeout.Token);
	Console.WriteLine($"Kafka dead-letter confirmation: transactionalBusiness={ordinary.TransactionalBusiness}, checks={ordinary.Checks}, fencingCode={ordinary.FencingCode?.ToString() ?? "None"}");
	var transactional = await KafkaDeadLetterConfirmationExercise.RunAsync(args[0], true, timeout.Token);
	Console.WriteLine($"Kafka dead-letter confirmation: transactionalBusiness={transactional.TransactionalBusiness}, checks={transactional.Checks}, fencingCode={transactional.FencingCode}");
	if (ordinary.TransactionalBusiness || ordinary.Checks != 19 || ordinary.FencingCode is not null
		|| !transactional.TransactionalBusiness || transactional.Checks != 26 || transactional.FencingCode is null)
	{
		throw new InvalidOperationException("The native probe did not execute both complete confirmation scenarios.");
	}
	Console.WriteLine($"PASS Kafka dead-letter confirmation NativeAOT: cases=2, checks={ordinary.Checks + transactional.Checks}, dynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}");
	return 0;
}
catch (Exception exception)
{
	Console.Error.WriteLine(exception);
	return 1;
}
