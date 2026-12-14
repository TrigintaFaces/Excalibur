// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;

namespace Excalibur.Dispatch.Benchmarks.Diagnostics;

public enum EnvelopeAdmissionProfile
{
	Bare,
	InboxDefault,
	LocalRouting,
}

public enum EnvelopeAdmissionScenario
{
	Accepted,
	UnhandledEvent,
	InvalidType,
	WrongTenant,
}

public enum EnvelopeAdmissionExpectation
{
	Baseline,
	Admission,
}

/// <summary>Defines the 24 primary cells and two bounded registry-population controls.</summary>
public sealed record EnvelopeAdmissionCase(
	EnvelopeAdmissionProfile Profile,
	EnvelopeAdmissionScenario Scenario,
	int PayloadBytes,
	int UnrelatedHandlerKeys = 0)
{
	public static IEnumerable<EnvelopeAdmissionCase> PrimaryCases()
	{
		foreach (var profile in Enum.GetValues<EnvelopeAdmissionProfile>())
		foreach (var scenario in Enum.GetValues<EnvelopeAdmissionScenario>())
		foreach (var bytes in new[] { 256, 65_536 })
		{
			yield return new(profile, scenario, bytes);
		}
	}

	public static IEnumerable<EnvelopeAdmissionCase> AllCases() => PrimaryCases().Concat(
	[
		new(EnvelopeAdmissionProfile.Bare, EnvelopeAdmissionScenario.UnhandledEvent, 256, 32),
		new(EnvelopeAdmissionProfile.Bare, EnvelopeAdmissionScenario.UnhandledEvent, 256, 256),
	]);

	public override string ToString() => $"{Profile}-{Scenario}-{PayloadBytes}B-H{UnrelatedHandlerKeys}";
}

[MessageName("bench.envelope-admission.accepted")]
internal sealed record AdmissionAcceptedEvent(string Data) : IDispatchEvent;

[MessageName("bench.envelope-admission.unhandled")]
internal sealed record AdmissionUnhandledEvent(string Data) : IDispatchEvent;

internal sealed record AdmissionUnrelatedEvent<TLeft, TRight> : IDispatchEvent;

[JsonSerializable(typeof(AdmissionAcceptedEvent))]
[JsonSerializable(typeof(AdmissionUnhandledEvent))]
internal sealed partial class EnvelopeAdmissionJsonContext : JsonSerializerContext;

internal sealed record EnvelopeAdmissionCounts(
	int Restores,
	int Deserializations,
	int Handled,
	int Acknowledgements,
	int DeadLetters,
	int Requeues,
	int DispatcherFactoryActivations);

internal sealed record EnvelopeAdmissionMeasurement(
	string Name,
	string Expectation,
	EnvelopeAdmissionCase Case,
	int Messages,
	int PlaintextBytes,
	int ProtectedBytes,
	int RegisteredHandlerKeys,
	bool DeclaredTypeSealed,
	double FirstSettlementMilliseconds,
	double DrainedMilliseconds,
	EnvelopeAdmissionCounts Counts);

internal enum EnvelopeAdmissionIntegrityMutation
{
	None,
	DuplicateAfterFinalSettlement,
	FaultedExecute,
	UndrainedExecute,
}

internal sealed record EnvelopeAdmissionIntegrityControl(
	string Name,
	bool InjectionReached,
	bool ReceiptRefused,
	string ExecuteTaskStatus,
	int DuplicateSettlements);

internal sealed record EnvelopeAdmissionColdReceipt(
	int Trial,
	double FixtureStartupMilliseconds,
	long ReceiveAllocatedBytes,
	EnvelopeAdmissionMeasurement Measurement,
	EnvelopeAdmissionEnvironment Environment);

internal sealed record EnvelopeAdmissionEnvironment(
	string Framework,
	string RuntimeVersion,
	string OperatingSystem,
	string Architecture,
	int ProcessId,
	string BenchmarkAssemblySha256,
	string DispatchAssemblySha256,
	string TransportAssemblySha256);
