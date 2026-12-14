// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox.SqlServer;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.DependencyInjection;

using Shouldly;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Prepared-admission conformance for <see cref="SqlServerOutboxStore"/> against a live SQL Server.
/// </summary>
/// <remarks>
/// <para>
/// <b>These arms need real infrastructure and are never skipped.</b> Admission is authorized by the
/// provider's own clock and the atomic step is a conditional write under a serializable transaction, so
/// no part of this contract is observable without a server. When Docker is unavailable the fixture
/// assertion FAILS: an arm that returned early at a gate would report a pass and leave the arm count
/// unchanged, which is indistinguishable from having verified the contract.
/// </para>
/// <para>
/// The schema is the one the package ships, applied by the shared fixture in the order a consumer
/// applies it — including the submission-receipt table and its expiry control row, which preparation
/// requires and which the store does not self-create.
/// </para>
/// <para>
/// <b>The store is resolved from a real container through <c>AddSqlServerOutboxStore(configure)</c>, and
/// which construction route is used is load-bearing rather than incidental.</b> This provider has two,
/// and only one of them prepares: the registration that names no metadata takes the generated route with
/// the framework's default header metadata and offers the capability, while the constructor that takes
/// only options and a logger takes the legacy reflection route, which deliberately declines preparation
/// and is also the one route here that cannot be published with Native AOT. A suite that constructed the
/// store directly would therefore be testing a composition in which this contract does not exist.
/// </para>
/// <para>
/// Every arm uses a fresh message identity, so these arms add receipt rows and never remove them. That
/// is deliberate: the shared fixture's cleanup must NOT delete the receipt estate, because an emptied
/// receipt estate beside a populated message estate is the one state this design treats as unsafe to
/// start from.
/// </para>
/// </remarks>
[Collection(SqlServerOutboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Outbox")]
[Trait("Database", "SqlServer")]
[Trait("Pattern", "PREPARER")]
public sealed class SqlServerOutboxPreparerConformanceShould : OutboxPreparerConformanceTestKit, IClassFixture<SqlServerOutboxStoreContainerFixture>, IAsyncDisposable
{
	private readonly SqlServerOutboxStoreContainerFixture _fixture;
	private ServiceProvider? _provider;

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerOutboxPreparerConformanceShould"/> class.
	/// </summary>
	/// <param name="fixture">The shared SQL Server container fixture.</param>
	public SqlServerOutboxPreparerConformanceShould(SqlServerOutboxStoreContainerFixture fixture)
	{
		_fixture = fixture;
	}

	/// <inheritdoc/>
	protected override async Task<IOutboxStore> CreateStoreAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"SQL Server container must be available - prepared-admission conformance is never skipped.");

		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSqlServerOutboxStore(options =>
		{
			options.ConnectionString = _fixture.ConnectionString;
			options.Tables.SchemaName = _fixture.SchemaName;
			options.Tables.OutboxTableName = _fixture.OutboxTableName;
			options.Tables.TransportsTableName = _fixture.TransportsTableName;
			options.Processing.CommandTimeoutSeconds = 30;
		});

		_provider = services.BuildServiceProvider();

		return _provider.GetRequiredService<IOutboxStore>();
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
