// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;
using Excalibur.Dispatch;
using Excalibur.Testing;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Tests.Testing.Conformance;

[Trait("Category", "Unit")]
[Trait("Component", "A3")]
[Trait("Pattern", "Store")]
public sealed class InMemoryActivityGroupStoreConformanceShould : ActivityGroupStoreConformanceTestKit
{
	protected override void ConfigureProvider(IServiceCollection services) => services.AddExcaliburA3Core();
	protected override CancellationToken TestCancellationToken => TestContext.Current.CancellationToken;

	[Fact]
	public override Task ActivityGroupExistsAsync_ShouldRespectTenantAndName() => base.ActivityGroupExistsAsync_ShouldRespectTenantAndName();

	[Fact]
	public override Task CreateActivityGroupAsync_DuplicateTripleShouldReturnZero() => base.CreateActivityGroupAsync_DuplicateTripleShouldReturnZero();

	[Fact]
	public override Task ConformanceSuite_ShouldWireEveryArm() => base.ConformanceSuite_ShouldWireEveryArm();
}

/// <summary>Proves the shipped arms reject independently planted contract faults and dispose their scopes.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "A3")]
[Trait("Pattern", "Store")]
public sealed class ActivityGroupStoreConformanceShould
{
	[Theory]
	[InlineData("omit-tenant", "foreign tenant")]
	[InlineData("always-absent", "owner must find")]
	[InlineData("ignore-name", "reverse-direction foreign")]
	public async Task RejectAnExistenceFault(string fault, string diagnostic)
	{
		var fixture = new DetectorKit(fault);
		var failure = await Should.ThrowAsync<TestFixtureAssertionException>(fixture.ActivityGroupExistsAsync_ShouldRespectTenantAndName);
		failure.Message.ShouldContain(diagnostic, Case.Insensitive);
		fixture.Resolutions.ShouldBe(1);
		fixture.Disposals.ShouldBe(1, "the scoped store is disposed even when an arm rejects it");
	}

	[Theory]
	[InlineData("inert-create", "first triple")]
	[InlineData("duplicate-count", "return zero")]
	[InlineData("duplicate-row", "exactly the two")]
	public async Task RejectADuplicateInsertionFault(string fault, string diagnostic)
	{
		var fixture = new DetectorKit(fault);
		var failure = await Should.ThrowAsync<TestFixtureAssertionException>(fixture.CreateActivityGroupAsync_DuplicateTripleShouldReturnZero);
		failure.Message.ShouldContain(diagnostic, Case.Insensitive);
		fixture.Resolutions.ShouldBe(1);
		fixture.Disposals.ShouldBe(1);
	}

	[Fact]
	public async Task RejectAProviderThatThrowsForAnExistingTriple()
	{
		var fixture = new DetectorKit("duplicate-throws");
		var failure = await Should.ThrowAsync<InvalidOperationException>(fixture.CreateActivityGroupAsync_DuplicateTripleShouldReturnZero);
		failure.Message.ShouldBe("planted duplicate failure");
		fixture.Disposals.ShouldBe(1);
	}

	[Fact]
	public async Task AcceptTheCorrectDetectorAndDisposeEachIndependentArm()
	{
		var fixture = new DetectorKit("correct");
		await fixture.ActivityGroupExistsAsync_ShouldRespectTenantAndName();
		await fixture.CreateActivityGroupAsync_DuplicateTripleShouldReturnZero();
		fixture.Resolutions.ShouldBe(2);
		fixture.Disposals.ShouldBe(2);
	}

	private sealed class DetectorKit(string fault) : ActivityGroupStoreConformanceTestKit
	{
		internal int Resolutions { get; private set; }
		internal int Disposals { get; private set; }
		protected override void ConfigureProvider(IServiceCollection services) =>
			services.AddScoped<IActivityGroupStore>(_ =>
			{
				Resolutions++;
				return new DetectorStore(fault, () => Disposals++);
			});
	}

	private sealed class DetectorStore(string fault, Action disposed) : IActivityGroupStore, IAsyncDisposable
	{
		private readonly List<(string Tenant, string Group, string Activity)> _rows = [];
		public Task<bool> ActivityGroupExistsAsync(string tenantId, string activityGroupName, CancellationToken cancellationToken) =>
			Task.FromResult(fault != "always-absent" && _rows.Exists(row =>
				(fault == "omit-tenant" || row.Tenant == tenantId) && (fault == "ignore-name" || row.Group == activityGroupName)));

		public Task<int> CreateActivityGroupAsync(string tenantId, string name, string activityName, CancellationToken cancellationToken)
		{
			if (fault == "inert-create") return Task.FromResult(0);
			var row = (tenantId, name, activityName);
			if (!_rows.Contains(row)) { _rows.Add(row); return Task.FromResult(1); }
			if (fault == "duplicate-throws") throw new InvalidOperationException("planted duplicate failure");
			if (fault == "duplicate-row") _rows.Add(row);
			return Task.FromResult(fault == "duplicate-count" ? 1 : 0);
		}

		public Task<IReadOnlyDictionary<string, IReadOnlyCollection<string>>> FindActivityGroupsAsync(string tenantId, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyDictionary<string, IReadOnlyCollection<string>>>(_rows.Where(row => row.Tenant == tenantId)
				.GroupBy(static row => SegmentedKey.Compose(row.Tenant, row.Group))
				.ToDictionary(static group => group.Key, static group => (IReadOnlyCollection<string>)group.Select(static row => row.Activity).ToArray()));

		public Task<int> DeleteActivityGroupsForTenantAsync(string tenantId, CancellationToken cancellationToken) => throw new NotSupportedException();
		public Task<IReadOnlyCollection<string>> ReplaceAllActivityGroupsAsync(ActivityGroupCatalogue catalogue, CancellationToken cancellationToken) => throw new NotSupportedException();
		public object? GetService(Type serviceType) => null;
		public ValueTask DisposeAsync() { disposed(); return ValueTask.CompletedTask; }
	}
}
