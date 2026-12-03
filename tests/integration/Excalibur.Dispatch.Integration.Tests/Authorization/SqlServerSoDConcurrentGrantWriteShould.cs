// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authentication;
using Excalibur.A3.Authorization;
using Excalibur.A3.Authorization.Grants;
using Excalibur.A3.Governance;
using Excalibur.A3.Governance.SeparationOfDuties;
using Excalibur.Data;
using Excalibur.Data.SqlServer.Authorization;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

using Grant = Excalibur.A3.Authorization.Grant;

namespace Excalibur.Dispatch.Integration.Tests.Authorization;

/// <summary>
/// Separation of duties holds under concurrent grant writes against a real SQL Server grant store: many users each
/// receive both sides of a forbidden pair at once, as concurrent requests through ONE host, and no user is left
/// holding both.
/// </summary>
/// <remarks>
/// <para>
/// The host is built through the production registration (<c>UseSqlServer</c> then <c>AddSeparationOfDuties</c>)
/// with scope validation and validation on build, and each writer is one request: one scope of that host. The
/// singleton evaluator and the request share nothing but the database, so concurrent requests exercise the
/// evaluator's own reads in parallel. The race is real: every writer's decision read is released together, and the
/// database decides the interleaving.
/// </para>
/// <para>
/// RED inputs: a decorator that decides and then writes, with no check after the write (the writers both succeed
/// for the users whose reads overlapped, and the surviving-pair count is non-zero); and an evaluator that captures
/// the grant store instead of resolving it per call (the host fails validation on build, and at run time every
/// request's decision read shares one connection).
/// </para>
/// </remarks>
[Collection(ContainerCollections.SqlServer)]
[Trait("Database", "SqlServer")]
[Trait("Pattern", "STORE")]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Data)]
public sealed class SqlServerSoDConcurrentGrantWriteShould(SqlServerFixture fixture) : IAsyncLifetime
{
	private const int Users = 40;
	private const string Tenant = "tenant-sod";

	private static CancellationToken Ct => TestContext.Current.CancellationToken;

	/// <inheritdoc />
	public async ValueTask InitializeAsync()
	{
		await ShippedGrantSchema.ProvisionSqlServerAsync(fixture.ConnectionString, false, Ct);
		await GrantSchema.TruncateSqlServerAsync(fixture.ConnectionString, Ct);
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	[Fact]
	public async Task Never_leave_a_user_holding_a_forbidden_pair_when_both_sides_are_written_concurrently()
	{
		var run = Guid.NewGuid().ToString("N")[..8];
		var conflicting = Enumerable.Range(0, Users).Select(i => $"sod-{run}-c{i}").ToArray();
		var unrelated = Enumerable.Range(0, Users).Select(i => $"sod-{run}-u{i}").ToArray();

		var outcomes = await RaceAsync(
			[.. conflicting.SelectMany(static u => new[] { (u, "Requester"), (u, "Approver") }),
			 .. unrelated.SelectMany(static u => new[] { (u, "Requester"), (u, "Viewer") })]);

		using var db = new DomainDb(new SqlConnection(fixture.ConnectionString));
		var store = new SqlServerGrantStore(db);
		var surviving = 0;
		foreach (var user in conflicting)
		{
			var held = (await store.GetAllGrantsAsync(user, Ct)).Select(static g => g.Qualifier).ToHashSet(StringComparer.Ordinal);
			if (held.Contains("Requester") && held.Contains("Approver"))
			{
				surviving++;
			}
		}

		// Every write's reported outcome agrees with the store: a refused write is not held, an accepted one is.
		foreach (var ((user, role), outcome) in outcomes)
		{
			(await store.GrantExistsAsync(user, Tenant, GrantType.Role, role, Ct))
				.ShouldBe(outcome is Outcome.Accepted, $"{user}/{role} reported {outcome}");
		}

		surviving.ShouldBe(0, "safety: no user holds both sides of the pair once every write has returned");

		var revokedAfterWrite = outcomes.Count(static o => o.Value is Outcome.RevokedAfterWrite);
		revokedAfterWrite.ShouldBeGreaterThan(
			0, "the race was exercised: some write passed the decision, committed, and revoked itself on verification");

		foreach (var user in unrelated)
		{
			(await store.GetAllGrantsAsync(user, Ct)).Count
				.ShouldBe(2, $"liveness: concurrent writes that complete no pair are both kept ({user})");
		}
	}

	private async Task<Dictionary<(string User, string Role), Outcome>> RaceAsync(IReadOnlyList<(string User, string Role)> writes)
	{
		await using var host = await BuildHostAsync();
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var tasks = writes.Select(w => WriteAsync(host, w.User, w.Role, release.Task)).ToArray();
		release.SetResult();
		var results = await Task.WhenAll(tasks);
		return writes.Zip(results).ToDictionary(static p => p.First, static p => p.Second);
	}

	private static async Task<Outcome> WriteAsync(ServiceProvider host, string user, string role, Task release)
	{
		await using var scope = host.CreateAsyncScope();
		var store = scope.ServiceProvider.GetRequiredService<IGrantStore>();
		_ = await store.GetAllGrantsAsync("warm-up", Ct); // open the scope's connection before the race
		await release;
		try
		{
			_ = await store.SaveGrantAsync(
				new Grant(user, null, Tenant, GrantType.Role, role, null, "test", DateTimeOffset.UtcNow), Ct);
			return Outcome.Accepted;
		}
		catch (SoDViolationException refused)
		{
			return refused.Message.Contains("revoked", StringComparison.Ordinal) ? Outcome.RevokedAfterWrite : Outcome.Refused;
		}
	}

	private async Task<ServiceProvider> BuildHostAsync()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		// Every request holds its own connection open, and so does each decision read, so the race needs more than
		// the default pool of 100.
		var connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString) { MaxPoolSize = 1000 }.ConnectionString;
		_ = services.AddScoped<IDomainDb>(_ => new DomainDb(new SqlConnection(connectionString)));
		// AddExcaliburA3Core's policy provider expects the host to supply the caller's token and tenant.
		_ = services.AddScoped(static _ => A.Fake<IAuthenticationToken>());
		_ = services.AddScoped(static _ => A.Fake<ITenantContext>());
		_ = services.AddExcaliburA3Core()
			.UseSqlServer()
			.AddGovernance(static g => g.AddSeparationOfDuties());
		var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
		await host.GetRequiredService<ISoDPolicyStore>().SavePolicyAsync(
			new SoDPolicy("p-1", "Request vs approve", null, SoDSeverity.Violation, SoDPolicyScope.Role,
				["Requester", "Approver"], TenantId: null, CreatedBy: "test"),
			Ct);

		// The decision reads through the evaluator, resolved from the root; warm it so cold start does not serialise
		// the writers.
		_ = await host.GetRequiredService<ISoDEvaluator>().EvaluateCurrentAsync("warm-up", Ct);
		return host;
	}

	private enum Outcome
	{
		Accepted,
		Refused,
		RevokedAfterWrite,
	}
}
