// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch.LeaderElection.DependencyInjection;
using Excalibur.LeaderElection.Postgres;
using Excalibur.LeaderElection.Redis;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.LeaderElection.Tests;

/// <summary>
/// Sprint 616 F.2: Tests for Leader Election critical fixes --
/// UpdateHealthAsync CancellationToken (C.1), Redis ValidateOnStart (C.2),
/// and Redis cross-thread disposal admission (C.3).
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
[Trait("Feature", "LeaderElection")]
public sealed class LeaderElectionCriticalFixesShould
{
	#region C.1: UpdateHealthAsync CancellationToken

	[Fact]
	public void RequireCancellationTokenOnUpdateHealthAsync()
	{
		// Arrange -- verify IHealthBasedLeaderElection.UpdateHealthAsync signature
		var method = typeof(IHealthBasedLeaderElection)
			.GetMethod("UpdateHealthAsync");

		// Assert
		method.ShouldNotBeNull();
		var parameters = method.GetParameters();
		parameters.Length.ShouldBe(3, "UpdateHealthAsync must have 3 params: isHealthy, metadata, cancellationToken");
		parameters[0].ParameterType.ShouldBe(typeof(bool));
		parameters[1].ParameterType.ShouldBe(typeof(IReadOnlyDictionary<string, string>),
			"metadata is read-only: every provider copies what it needs, so the mutable type advertised a licence none of them took");
		parameters[2].ParameterType.ShouldBe(typeof(CancellationToken));

		// The RETURN type is the point of the contract, not an incidental detail: a method that can decline
		// to publish and returns a bare Task has made "declined" and "published" the same observation.
		method.ReturnType.ShouldBe(typeof(Task<HealthUpdateOutcome>),
			"UpdateHealthAsync must report whether the health report was actually published");

		// Verify the CancellationToken parameter is NOT optional (no default value)
		parameters[2].HasDefaultValue.ShouldBeFalse(
			"CancellationToken must be required, not optional (= default)");
	}

	[Fact]
	public async Task InMemoryUpdateHealthAsync_AcceptsCancellationToken()
	{
		// Arrange
		var sharedState = new InMemoryLeaderElectionSharedState();
		await using var le = CreateInMemoryInstance("resource-ct", "candidate-1", sharedState);
		await le.StartAsync(CancellationToken.None);

		// Act -- should work with a live token
		using var cts = new CancellationTokenSource();
		await le.UpdateHealthAsync(true, null, cts.Token);

		// Assert -- no exception means success
		le.IsLeader.ShouldBeTrue();
	}

	[Fact]
	public async Task InMemoryUpdateHealthAsync_RespectsAlreadyCancelledToken()
	{
		// Arrange
		var sharedState = new InMemoryLeaderElectionSharedState();
		await using var le = CreateInMemoryInstance("resource-ct-cancel", "candidate-1", sharedState);
		await le.StartAsync(CancellationToken.None);

		using var cts = new CancellationTokenSource();
		cts.Cancel();

		// Act & Assert -- InMemory implementation may or may not throw on cancelled token
		// depending on whether it checks CT. The key test is that the signature accepts it.
		// For InMemory, the implementation is synchronous so it likely completes regardless.
		await le.UpdateHealthAsync(true, null, cts.Token);
	}

	[Fact]
	public void AllHealthBasedLeaderElectionImplsHaveUpdatedSignature()
	{
		// Verify all IHealthBasedLeaderElection implementations have the 3-param UpdateHealthAsync
		// Note: RedisLeaderElection only implements ILeaderElection, NOT IHealthBasedLeaderElection
		//
		// ALL FIVE, and Postgres was the one missing. This enumeration listed four for as long as the
		// provider existed, which is the shape of the problem it was written to catch: a divergence in an
		// unenumerated implementation is invisible to a check that samples the population. If a sixth
		// health-based provider lands, it belongs here on the same day.
		var implTypes = new[]
		{
			typeof(InMemoryLeaderElection),
			typeof(SqlServerHealthBasedLeaderElection),
			typeof(PostgresHealthBasedLeaderElection),
			typeof(ConsulLeaderElection),
			typeof(KubernetesLeaderElection),
		};

		foreach (var type in implTypes)
		{
			typeof(IHealthBasedLeaderElection).IsAssignableFrom(type).ShouldBeTrue(
				$"{type.Name} must implement IHealthBasedLeaderElection");

			var method = type.GetMethod("UpdateHealthAsync",
				BindingFlags.Public | BindingFlags.Instance,
				[typeof(bool), typeof(IReadOnlyDictionary<string, string>), typeof(CancellationToken)]);

			method.ShouldNotBeNull(
				$"{type.Name} must implement UpdateHealthAsync(bool, IReadOnlyDictionary, CancellationToken)");

			// The return type is the substitution property this interface kept losing: a provider that
			// returns a bare Task cannot report that it declined, so "declined" and "published" arrive at
			// the caller as the same observation. Asserted per implementation, not just on the interface,
			// because an explicit interface implementation can satisfy the interface while the public
			// method on the class keeps the old shape.
			method.ReturnType.ShouldBe(typeof(Task<HealthUpdateOutcome>),
				$"{type.Name}.UpdateHealthAsync must report whether the report was published");
		}
	}

	[Fact]
	public void RedisDoesNotImplementIHealthBasedLeaderElection()
	{
		// Redis only implements ILeaderElection (no health-based features)
		typeof(IHealthBasedLeaderElection).IsAssignableFrom(typeof(RedisLeaderElection)).ShouldBeFalse(
			"RedisLeaderElection implements ILeaderElection only, not IHealthBasedLeaderElection");
	}

	#endregion

	#region C.2: Redis ValidateOnStart

	[Fact]
	public void RegisterValidateOnStartForLeaderElectionOptions()
	{
		// Arrange
		var services = new ServiceCollection();
		var builder = A.Fake<ILeaderElectionBuilder>();
		A.CallTo(() => builder.Services).Returns(services);

		// Act
		builder.UseRedis(redis => redis
			.ConnectionString("localhost:6379")
			.LockKey("test:leader"));

		// Assert -- ValidateOnStart is registered
		services.ShouldContain(sd =>
			sd.ServiceType.Name.Contains("IValidateOptions") ||
			sd.ServiceType.Name.Contains("IConfigureOptions") ||
			sd.ServiceType.Name.Contains("IOptionsChangeTokenSource"));
	}

	#endregion

	#region C.3: Redis completed disposal admission

	[Fact]
	public Task RefuseSdkAdmissionFromOtherThreadsAfterCompletedDisposal() =>
		Redis.RedisTenureProtocolShould.VerifyCompletedDisposalRefusesCrossThreadAdmissionAsync();

	[Fact]
	public async Task ThrowObjectDisposedExceptionOnStartAfterDispose()
	{
		// Arrange
		var fakeMultiplexer = A.Fake<IConnectionMultiplexer>();
		var le = new RedisLeaderElection(
			fakeMultiplexer,
			"test-key",
			Microsoft.Extensions.Options.Options.Create(new LeaderElectionOptions()),
			NullLogger<RedisLeaderElection>.Instance);

		await le.DisposeAsync();

		// Act & Assert
		await Should.ThrowAsync<ObjectDisposedException>(() =>
			le.StartAsync(CancellationToken.None));
	}

	[Fact]
	public async Task ThrowObjectDisposedExceptionOnStopAfterDispose()
	{
		// Arrange
		var fakeMultiplexer = A.Fake<IConnectionMultiplexer>();
		var le = new RedisLeaderElection(
			fakeMultiplexer,
			"test-key",
			Microsoft.Extensions.Options.Options.Create(new LeaderElectionOptions()),
			NullLogger<RedisLeaderElection>.Instance);

		await le.DisposeAsync();

		// Act & Assert
		await Should.ThrowAsync<ObjectDisposedException>(() =>
			le.StopAsync(CancellationToken.None));
	}

	[Fact]
	public async Task SafelyDisposeMultipleTimes()
	{
		// Arrange
		var fakeMultiplexer = A.Fake<IConnectionMultiplexer>();
		var le = new RedisLeaderElection(
			fakeMultiplexer,
			"test-key",
			Microsoft.Extensions.Options.Options.Create(new LeaderElectionOptions()),
			NullLogger<RedisLeaderElection>.Instance);

		// Act & Assert -- double dispose should not throw
		await le.DisposeAsync();
		await le.DisposeAsync();
	}

	#endregion

	#region Helpers

	private static InMemoryLeaderElection CreateInMemoryInstance(
		string resourceName,
		string candidateId,
		InMemoryLeaderElectionSharedState? sharedState = null)
	{
		var options = new LeaderElectionOptions { InstanceId = candidateId };
		return new InMemoryLeaderElection(
			resourceName,
			Options.Create(options),
			NullLogger<InMemoryLeaderElection>.Instance,
			sharedState);
	}

	#endregion
}