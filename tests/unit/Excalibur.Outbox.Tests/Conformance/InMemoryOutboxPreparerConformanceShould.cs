// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox.InMemory;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Outbox.Tests.Conformance;

/// <summary>
/// Prepared-admission conformance for the in-memory outbox store.
/// </summary>
/// <remarks>
/// <para>
/// The in-memory store is the instructive case for this contract: it satisfies the atomic step with no
/// transaction at all — a private lock, a receipt map, a high-water expiry register and a scope salt —
/// so a green run here is evidence the kit binds the <em>contract</em> rather than one substrate's
/// mechanism for honouring it.
/// </para>
/// <para>
/// The store is resolved through <c>AddInMemoryOutboxStore()</c>, the consumer-default registration, so
/// the capability is discovered on whatever outer store a consumer actually gets. Constructing the
/// concrete store directly would both bypass any mediating decorator and omit the default
/// header-metadata context the preparation capability depends on, which is the exact composition no
/// consumer has.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
[Trait("Pattern", "PREPARER")]
public sealed class InMemoryOutboxPreparerConformanceShould : OutboxPreparerConformanceTestKit, IAsyncDisposable
{
	private ServiceProvider? _provider;

	/// <inheritdoc/>
	protected override Task<IOutboxStore> CreateStoreAsync()
	{
		var services = new ServiceCollection();
		services.AddSingleton<ILogger<InMemoryOutboxStore>>(NullLogger<InMemoryOutboxStore>.Instance);
		_ = services.AddInMemoryOutboxStore();

		_provider = services.BuildServiceProvider();

		return Task.FromResult(_provider.GetRequiredService<IOutboxStore>());
	}

	/// <inheritdoc/>
	public async ValueTask DisposeAsync()
	{
		if (_provider is not null)
		{
			await _provider.DisposeAsync().ConfigureAwait(false);
			_provider = null;
		}
	}

	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();

	[Fact]
	public Task PreparedSubmission_ShouldRetainTheAdmissionDeadlineAsUtcToTheTick_Test() =>
		PreparedSubmission_ShouldRetainTheAdmissionDeadlineAsUtcToTheTick();

	[Fact]
	public Task PreparedSubmission_ShouldFreezeTheSubmissionAgainstLaterCallerMutation_Test() =>
		PreparedSubmission_ShouldFreezeTheSubmissionAgainstLaterCallerMutation();

	[Fact]
	public Task PreparedSubmission_ShouldHandBackACallerOwnedCopyOfTheCanonicalBytes_Test() =>
		PreparedSubmission_ShouldHandBackACallerOwnedCopyOfTheCanonicalBytes();

	[Fact]
	public Task PreparedSubmission_ShouldGiveTwoDeadlinesTwoCanonicalIdentities_Test() =>
		PreparedSubmission_ShouldGiveTwoDeadlinesTwoCanonicalIdentities();

	[Fact]
	public Task Stage_ShouldAcceptOnceAndRecogniseTheRetriedSubmission_Test() =>
		Stage_ShouldAcceptOnceAndRecogniseTheRetriedSubmission();

	[Fact]
	public Task Stage_PastTheAdmissionDeadline_ShouldRefuseWithoutInserting_Test() =>
		Stage_PastTheAdmissionDeadline_ShouldRefuseWithoutInserting();

	[Fact]
	public Task Stage_ConcurrentAttemptsOnOneSubmission_ShouldInsertExactlyOneRow_Test() =>
		Stage_ConcurrentAttemptsOnOneSubmission_ShouldInsertExactlyOneRow();

	[Fact]
	public Task Stage_ADifferentSubmissionOnARetainedIdentity_ShouldNotReportAcceptance_Test() =>
		Stage_ADifferentSubmissionOnARetainedIdentity_ShouldNotReportAcceptance();
}
