// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;
using Excalibur.Integration.Tests.LeaderElection;
using Excalibur.LeaderElection.Consul;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.DependencyInjection;

using Shouldly;

namespace Excalibur.Integration.Tests.LeaderElection.Conformance;

/// <summary>
/// Binds the SHIPPED <see cref="LeaderElectionConformanceTestKit"/> to <see cref="ConsulLeaderElection"/>,
/// resolved through its own registration against a real Consul server.
/// </summary>
/// <remarks>
/// <para>
/// kbjd0b: <see cref="ConsulLeaderElection"/> declares <see cref="IHealthBasedLeaderElection"/> directly --
/// there is no separate plain/health-based split the way Postgres and SQL Server have one -- so a single
/// deriver closes the gap for this provider. Until this class existed, Consul had only a mocked unit
/// suite (<c>tests/unit/Excalibur.LeaderElection.Tests/Consul/</c>): mutual exclusion is arbitrated by a
/// real Consul session and KV <c>Acquire</c>/<c>Release</c>, which a mock cannot establish.
/// </para>
/// <para>
/// WHY A SERVICE PROVIDER PER ELECTION. <c>AddConsulLeaderElectionForResource</c> registers <see
/// cref="ILeaderElection"/> as a singleton, so one provider serves one candidate. The kit's contention arms
/// need two candidates on ONE resource with DIFFERENT identities, which a single singleton cannot express.
/// Each call therefore builds its own <see cref="ServiceProvider"/> against the SAME Consul server and
/// resolves through the real <c>AddConsulLeaderElection</c> + <c>AddConsulLeaderElectionForResource</c>
/// registration path -- the same one a consumer's host uses -- so the arms exercise the object a consumer
/// would get, not one this test constructed by hand.
/// </para>
/// <para>
/// WHY LockDelay IS FORCED TO ZERO. Consul enforces a lock-delay (default 15s) after a session is
/// invalidated -- including the explicit <c>Session.Destroy</c> that <c>StopAsync</c> performs -- before
/// the same key can be re-acquired by a new session. <see cref="ILeaderElectionConsulBuilder"/> exposes no
/// setter for it, so it is set via a second, later <c>Configure&lt;ConsulLeaderElectionOptions&gt;</c> call,
/// which composes after the builder's own (the options pipeline runs every registered configure delegate
/// in order, so the one registered second wins for the fields it touches). Left at its default, every
/// restart/takeover arm below would wait out a real 15-second delay before a new session could re-acquire
/// the same key -- several multiples of the kit's default event timeout.
/// </para>
/// </remarks>
[Collection(ConsulLeaderElectionTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Infrastructure", "Consul")]
public sealed class ConsulLeaderElectionKitConformanceShould
	: LeaderElectionConformanceTestKit, IAsyncLifetime
{
	private readonly ConsulContainerFixture _fixture;
	private readonly List<ServiceProvider> _providers = [];
	private readonly List<IAsyncDisposable> _factoryElections = [];
	private bool _useFactory;

	public ConsulLeaderElectionKitConformanceShould(ConsulContainerFixture fixture) => _fixture = fixture;

	public ValueTask InitializeAsync() => ValueTask.CompletedTask;

	/// <summary>
	/// Disposes every host this arm built, which disposes the election it owns.
	/// </summary>
	/// <remarks>
	/// The kit's own teardown is <c>(election as IDisposable)?.Dispose()</c>, and
	/// <see cref="ConsulLeaderElection"/> implements only <see cref="IAsyncDisposable"/>, so that cast
	/// yields null and the kit disposes nothing. Left alone each arm strands a live Consul session.
	/// </remarks>
	public async ValueTask DisposeAsync()
	{
		foreach (var election in _factoryElections)
		{
			await election.DisposeAsync().ConfigureAwait(false);
		}
		_factoryElections.Clear();

		foreach (var provider in _providers)
		{
			try
			{
				await provider.DisposeAsync().ConfigureAwait(false);
			}
			catch (ObjectDisposedException)
			{
				// Already disposed by an arm that owns its own teardown.
			}
		}

		_providers.Clear();
	}

	/// <inheritdoc/>
	protected override ILeaderElection CreateElection(string resourceName, string? candidateId)
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"LeaderElectionConformanceTestKit arms against ConsulLeaderElection must run against a real "
			+ "Consul server -- never skipped. " + (_fixture.InitializationError ?? "Consul container required."));

		var instanceId = candidateId ?? GenerateCandidateId()[..24];

		var services = new ServiceCollection();
		_ = services.AddLogging();

		_ = services.AddConsulLeaderElection(consul =>
		{
			consul.Address(_fixture.ConsulAddress);

			// Consul rejects any session TTL below 10s server-side ("Invalid Session TTL"); this is the
			// minimum the real server accepts, not an arbitrary test choice.
			consul.SessionTtl(TimeSpan.FromSeconds(10));

			// Shared across every candidate created against this fixture: the leader KV key is
			// {KeyPrefix}/leader/{resourceName}, so candidates contend on the prefix+resourceName pair,
			// not the prefix alone.
			consul.LockKey("le-conformance");
		});

		// See the WHY LockDelay IS FORCED TO ZERO remark on the class.
		// The real 10-second session also needs an explicit test renewal profile:
		// 1-second renewal + 2-second grace + reserved 1-second headroom < SessionTTL.
		_ = services.Configure<ConsulLeaderElectionOptions>(o =>
		{
			o.LockDelay = TimeSpan.Zero;
			o.RenewInterval = TimeSpan.FromSeconds(1);
			o.GracePeriod = TimeSpan.FromSeconds(2);
		});

		_ = services.AddConsulLeaderElectionForResource(resourceName, instanceId);

		var provider = services.BuildServiceProvider();
		_providers.Add(provider);

        if (_useFactory)
        {
            // Exercise the public concrete factory as well as the consumer's DI registration path.
            // The factory receives the same real client, options, and fencing provider as the DI path.
            var factory = ActivatorUtilities.CreateInstance<ConsulLeaderElectionFactory>(provider);
            var election = factory.CreateElection(resourceName, instanceId);
            _factoryElections.Add((IAsyncDisposable)election);
            return election;
        }

		return provider.GetRequiredService<ILeaderElection>();
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Every arm draws a fresh <see cref="LeaderElectionConformanceTestKit.GenerateResourceName"/>, which
	/// becomes a distinct KV key, so there is nothing shared across arms for a reset to remove. Consul
	/// sessions are torn down by each provider's own disposal (see <see cref="DisposeAsync"/>).
	/// </remarks>
	protected override Task CleanupAsync() => Task.CompletedTask;

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StartAsync_ShouldInitiateParticipation_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return StartAsync_ShouldInitiateParticipation();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StopAsync_ShouldRelinquishLeadership_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return StopAsync_ShouldRelinquishLeadership();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StartAsync_AfterStop_ShouldRestartElection_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return StartAsync_AfterStop_ShouldRestartElection();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StartAsync_SingleCandidate_ShouldBecomeLeader_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return StartAsync_SingleCandidate_ShouldBecomeLeader();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StartAsync_SingleCandidate_IsLeaderShouldBeTrue_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return StartAsync_SingleCandidate_IsLeaderShouldBeTrue();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StartAsync_SingleCandidate_CurrentLeaderIdShouldMatchCandidateId_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return StartAsync_SingleCandidate_CurrentLeaderIdShouldMatchCandidateId();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MultipleCandidate_OnlyOneBecomesLeader_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return MultipleCandidate_OnlyOneBecomesLeader();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MultipleCandidate_ReportedLeaderIdShouldNameTheLeader_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return MultipleCandidate_ReportedLeaderIdShouldNameTheLeader();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MultipleCandidate_IncumbentShouldExcludeLaterCandidate_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return MultipleCandidate_IncumbentShouldExcludeLaterCandidate();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConcurrentContention_ExactlyOneLeader_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return ConcurrentContention_ExactlyOneLeader();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BecameLeader_ShouldFireWhenElected_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return BecameLeader_ShouldFireWhenElected();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LostLeadership_ShouldFireWhenStopped_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return LostLeadership_ShouldFireWhenStopped();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LeaderChanged_ShouldFireOnLeadershipChange_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return LeaderChanged_ShouldFireOnLeadershipChange();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CandidateId_ShouldBeUniquePerInstance_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return CandidateId_ShouldBeUniquePerInstance();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CurrentLeadership_AfterStop_ShouldBeNull_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return CurrentLeadership_AfterStop_ShouldBeNull();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task IsLeader_AfterDispose_ShouldBeFalse_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return IsLeader_AfterDispose_ShouldBeFalse();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UpdateHealth_ShouldNeverReportUnknown_InAnyLifecycleState_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return UpdateHealth_ShouldNeverReportUnknown_InAnyLifecycleState();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UpdateHealth_AppliedShouldMeanTheReportIsObservable_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return UpdateHealth_AppliedShouldMeanTheReportIsObservable();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UpdateHealth_AfterDispose_ShouldThrowObjectDisposed_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return UpdateHealth_AfterDispose_ShouldThrowObjectDisposed();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UpdateHealth_UnhealthyCandidateShouldNotRetakeLeadershipUntilHealthy_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return UpdateHealth_UnhealthyCandidateShouldNotRetakeLeadershipUntilHealthy();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StartAsync_ShouldCompeteUnderTheConfiguredIdentity_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return StartAsync_ShouldCompeteUnderTheConfiguredIdentity();
    }

	[Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConformanceSuite_ShouldWireEveryArm_Test(bool useFactory)
    {
        _useFactory = useFactory;
        return ConformanceSuite_ShouldWireEveryArm();
    }
}
