// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.LeaderElection.DependencyInjection;
using Excalibur.LeaderElection.MongoDB;
using Excalibur.LeaderElection.Postgres;

using MongoDB.Driver;

namespace Excalibur.LeaderElection.Tests.DependencyInjection;

/// <summary>
/// Regression lock for b8ht6u: every leader-election registration path a consumer can reach must
/// auto-register that store's arbitrated <see cref="IFencingTokenProvider"/> by default, and
/// <c>WithoutFencingTokens()</c> must be able to suppress it on every one of those same paths.
/// </summary>
/// <remarks>
/// <para>
/// THE BUG, pre-b8ht6u: fencing was opt-in, split across two calls (<c>Add{Store}LeaderElection()</c> for
/// the election, then a separate <c>Add{Store}FencingTokenProvider()</c> + <c>WithFencingTokens()</c> for
/// the fence). A consumer who registered only the election got an election with NO fencing, and nothing
/// told them — the failure mode is silent data corruption from a stalled ex-leader's writes landing after
/// a new leader is elected, not an exception anyone would see.
/// </para>
/// <para>
/// SAFETY arm: build a real <see cref="ServiceProvider"/> from the production entry point with NO explicit
/// fencing call, and assert <see cref="IFencingTokenProvider"/> resolves to the store's own arbitrated
/// provider type (checked by name rather than a direct cast, since every concrete provider type is
/// <see langword="internal"/> and several of these projects do not grant this test project
/// <c>InternalsVisibleTo</c>).
/// </para>
/// <para>
/// OPT-OUT arm: the same entry point, with <c>WithoutFencingTokens()</c> also called, must leave
/// <see cref="IFencingTokenProvider"/> unresolved (<see langword="null"/> via <c>GetService</c>) — proving
/// the switch actually suppresses registration rather than merely disabling a stub, and proving the arm is
/// non-vacuous in the other direction from the safety arm above.
/// </para>
/// <para>
/// Every public <c>Add*LeaderElection*</c> / <c>Use*</c> entry point across all seven provider packages is
/// covered here, including entry points that live in a second, parallel DI-registration method within the
/// same package (e.g. Consul's standalone <c>AddConsulLeaderElection</c> vs. its builder-path
/// <c>UseConsul</c> — two independent <c>RegisterOptionsAndServices</c> implementations that do not share
/// code and so do not share a bug fix).
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "LeaderElection")]
public sealed class FencingAutoRegistersByDefaultShould
{
	private const string ConsulAddress = "http://localhost:8500";
	private const string PostgresConnectionString = "Host=localhost;Database=excalibur-tests;Username=test;Password=test";
	private const string SqlServerConnectionString = "Server=localhost;Database=excalibur-tests;User Id=test;Password=test;";

	public static TheoryData<string, string> EntryPoints() => new()
	{
		{ "consul-standalone", "ConsulFencingTokenProvider" },
		{ "consul-builder", "ConsulFencingTokenProvider" },
		{ "kubernetes-standalone", "KubernetesFencingTokenProvider" },
		{ "kubernetes-builder", "KubernetesFencingTokenProvider" },
		{ "inmemory-standalone", "InMemoryFencingTokenProvider" },
		{ "inmemory-builder", "InMemoryFencingTokenProvider" },
		{ "mongodb-builder", "MongoDbFencingTokenProvider" },
		{ "postgres-standalone", "PostgresFencingTokenProvider" },
		{ "postgres-healthbased-standalone", "PostgresFencingTokenProvider" },
		{ "postgres-builder", "PostgresFencingTokenProvider" },
		{ "redis-builder", "RedisFencingTokenProvider" },
		{ "sqlserver-healthbased-standalone", "SqlServerFencingTokenProvider" },
		{ "sqlserver-builder", "SqlServerFencingTokenProvider" },
		{ "sqlserver-factory-builder", "SqlServerFencingTokenProvider" },
	};

	[Theory]
	[MemberData(nameof(EntryPoints))]
	public void ResolveTheStoresArbitratedProvider_WhenRegisteredWithNoExplicitFencingCall(string entryPoint, string expectedProviderTypeName)
	{
		// SAFETY. No AddXFencingTokenProvider() / WithFencingTokens() call anywhere in Build() below — the
		// entry point alone must be enough.
		using var services = Build(entryPoint, optOut: false);

		var provider = services.GetRequiredService<IFencingTokenProvider>();
		// Read-native providers: the election advances the counter inside its own atomic claim, so the
		// registered provider must NOT expose a mint a second channel could race against the claim.
		if (entryPoint.StartsWith("kubernetes", StringComparison.Ordinal) || entryPoint.StartsWith("mongodb", StringComparison.Ordinal))
		{
			(provider is IFencingTokenIssuer).ShouldBeFalse();
			services.GetService<IFencingTokenIssuer>().ShouldBeNull();
		}
		else
		{
			provider.ShouldBeAssignableTo<IFencingTokenIssuer>();
			services.GetRequiredService<IFencingTokenIssuer>().ShouldNotBeNull();
		}


		provider.GetType().Name.ShouldBe(expectedProviderTypeName,
			$"'{entryPoint}' must auto-register its OWN arbitrated fencing-token provider, not a null/no-op " +
			"stand-in and not another store's provider left over from a prior registration in the same test.");
	}

	[Theory]
	[MemberData(nameof(EntryPoints))]
	public void LeaveTheProviderUnresolved_WhenWithoutFencingTokensIsCalled(string entryPoint, string _)
	{
		// OPT-OUT arm, proven in the direction the safety arm cannot: the switch must actually suppress
		// registration, not merely swap in a disabled stub that still satisfies GetRequiredService.
		using var services = Build(entryPoint, optOut: true);
		services.GetService<IFencingTokenIssuer>().ShouldBeNull();

		services.GetService<IFencingTokenProvider>().ShouldBeNull(
			$"WithoutFencingTokens() on '{entryPoint}' must leave IFencingTokenProvider unresolved, proving " +
			"the opt-out suppresses registration rather than disabling a stub that would still resolve.");
	}

	[Fact]
	public async Task ProjectTheActualSelectedDefaultIssuer()
	{
		using var services = Build("inmemory-standalone", optOut: false);
		var reader = services.GetRequiredService<IFencingTokenProvider>();
		var issuer = services.GetRequiredService<IFencingTokenIssuer>();
		var token = await issuer.IssueTokenAsync("selected-default", CancellationToken.None);
		(await reader.GetTokenAsync("selected-default", CancellationToken.None)).ShouldBe(token);
		(await reader.ValidateTokenAsync("selected-default", token, CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public void RefuseAnEnabledSelfMintingDefaultWhenTheSelectedReaderCannotMint()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		var readOnly = A.Fake<IFencingTokenProvider>();
		services.AddSingleton(readOnly);
		services.AddInMemoryLeaderElection();
		using var provider = services.BuildServiceProvider();
		provider.GetRequiredService<IFencingTokenProvider>().ShouldBeSameAs(readOnly);
		var validator = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
			.OfType<FencingTokenPrerequisiteValidator>().ShouldHaveSingleItem();
		Should.Throw<InvalidOperationException>(() => validator.Validate()).Message.ShouldContain("IFencingTokenIssuer");
	}

	public static TheoryData<string> ClaimMintingEntryPoints() => new()
	{
		"consul-standalone", "consul-builder", "postgres-standalone", "postgres-healthbased-standalone",
		"postgres-builder", "redis-builder", "sqlserver-healthbased-standalone", "sqlserver-builder",
		"sqlserver-factory-builder",
	};

	[Theory]
	[MemberData(nameof(ClaimMintingEntryPoints))]
	public async Task RefuseAnIndependentlyRegisteredIssuer_AlongsideAnElectionThatMintsInItsClaim(string entryPoint)
	{
		// SAFETY. These elections assign the token inside the claim only with their own provider. An issuer the
		// application registers itself would be minted after the claim, where a stalled candidate can push the
		// mark past the current holder's token, so the registration must be refused rather than honoured.
		var independent = A.Fake<IFencingTokenIssuer>();
		await using var services = Build(entryPoint, optOut: false, s => s.AddSingleton<IFencingTokenProvider>(independent));

		(await Should.ThrowAsync<InvalidOperationException>(() => ResolveElectionAsync(services))).Message
			.ShouldContain("independently registered IFencingTokenIssuer");
	}

	[Theory]
	[MemberData(nameof(ClaimMintingEntryPoints))]
	public async Task ResolveTheElection_WithTheBuiltInProviderOrWithFencingOptedOut(string entryPoint)
	{
		// LIVENESS. The refusal must not fire for the default registration or for an explicit opt-out.
		await using (var services = Build(entryPoint, optOut: false)) { await ResolveElectionAsync(services); }
		await using (var optedOut = Build(entryPoint, optOut: true)) { await ResolveElectionAsync(optedOut); }
	}

	// Resolves every election the entry point exposes: its election singleton and its factory. The builder's
	// default aliases forward to a store registration that may not exist, which is not what is under test.
	private static async Task ResolveElectionAsync(ServiceProvider services)
	{
		var resolved = 0;
		if (TryResolve(() => services.GetKeyedService<ILeaderElection>("default") ?? services.GetService<ILeaderElection>()) is not null)
		{
			resolved++;
		}

		if (TryResolve(() => services.GetKeyedService<ILeaderElectionFactory>("default") ?? services.GetService<ILeaderElectionFactory>()) is { } factory)
		{
			var created = factory.CreateElection("claim-minting-resource", null);
			resolved++;
			if (created is IAsyncDisposable owned) { await owned.DisposeAsync(); }
		}

		resolved.ShouldBeGreaterThan(0, "the entry point must expose an election or a factory");
	}

	private static T? TryResolve<T>(Func<T?> resolve) where T : class
	{
		try { return resolve(); }
		catch (InvalidOperationException ex) when (ex.Message.StartsWith("No keyed service", StringComparison.Ordinal)) { return null; }
	}

	private static ServiceProvider Build(string entryPoint, bool optOut, Action<IServiceCollection>? before = null)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		before?.Invoke(services);

		switch (entryPoint)
		{
			case "consul-standalone":
				_ = services.AddConsulLeaderElection(c => c.Address(ConsulAddress).LockKey("excalibur-tests").ResourceName("excalibur-tests-leader"));
				if (optOut)
				{
					_ = services.WithoutFencingTokens();
				}

				break;

			case "consul-builder":
				_ = services.AddExcaliburLeaderElection(le =>
				{
					_ = le.UseConsul(c => c.Address(ConsulAddress).LockKey("excalibur-tests"));
					if (optOut)
					{
						_ = le.WithoutFencingTokens();
					}
				});
				break;

			case "kubernetes-standalone":
				_ = services.AddExcaliburKubernetesLeaderElection(k => k.LeaseName("excalibur-tests-leader"));
				if (optOut)
				{
					_ = services.WithoutFencingTokens();
				}

				// Registered AFTER the provider so it wins resolution (AddSingleton<IKubernetes> is not
				// TryAdd, and DI resolves the LAST registration for a non-keyed single-instance request).
				// Building a real client needs in-cluster config or a kubeconfig file, neither of which
				// exists on a build agent; this arm asserts DI wiring, not Kubernetes behaviour.
				_ = services.AddSingleton(A.Fake<IKubernetes>());
				break;

			case "kubernetes-builder":
				_ = services.AddExcaliburLeaderElection(le =>
				{
					_ = le.UseKubernetes(k => k.LeaseName("excalibur-tests-leader"));
					if (optOut)
					{
						_ = le.WithoutFencingTokens();
					}
				});

				// Registered AFTER the provider so it wins resolution — see the standalone case above.
				_ = services.AddSingleton(A.Fake<IKubernetes>());
				break;

			case "inmemory-standalone":
				_ = services.AddInMemoryLeaderElection();
				if (optOut)
				{
					_ = services.WithoutFencingTokens();
				}

				break;

			case "inmemory-builder":
				_ = services.AddExcaliburLeaderElection(le =>
				{
					_ = le.UseInMemory();
					if (optOut)
					{
						_ = le.WithoutFencingTokens();
					}
				});
				break;

			case "mongodb-builder":
				_ = services.AddExcaliburLeaderElection(le =>
				{
					_ = le.UseMongoDB("excalibur-tests-leader", m => m.Client(A.Fake<IMongoClient>()).DatabaseName("excalibur-tests"));
					if (optOut)
					{
						_ = le.WithoutFencingTokens();
					}
				});
				break;

			case "postgres-standalone":
				_ = services.AddPostgresLeaderElection(o => o.ConnectionString = PostgresConnectionString);
				if (optOut)
				{
					_ = services.WithoutFencingTokens();
				}

				break;

			case "postgres-healthbased-standalone":
				_ = services.AddPostgresHealthBasedLeaderElection(o => o.ConnectionString = PostgresConnectionString);
				if (optOut)
				{
					_ = services.WithoutFencingTokens();
				}

				break;

			case "postgres-builder":
				_ = services.AddExcaliburLeaderElection(le =>
				{
					_ = le.UsePostgres(p => p.ConnectionString(PostgresConnectionString).LockKey(1));
					if (optOut)
					{
						_ = le.WithoutFencingTokens();
					}
				});
				break;

			case "redis-builder":
				_ = services.AddExcaliburLeaderElection(le =>
				{
					_ = le.UseRedis(r => r.ConnectionMultiplexer(A.Fake<IConnectionMultiplexer>()).LockKey("excalibur-tests"));
					if (optOut)
					{
						_ = le.WithoutFencingTokens();
					}
				});
				break;

			case "sqlserver-healthbased-standalone":
				_ = services.AddSqlServerHealthBasedLeaderElection(SqlServerConnectionString, "excalibur-tests-leader");
				if (optOut)
				{
					_ = services.WithoutFencingTokens();
				}

				break;

			case "sqlserver-builder":
				_ = services.AddExcaliburLeaderElection(le =>
				{
					_ = le.UseSqlServer(s => s.ConnectionString(SqlServerConnectionString).LockResource("excalibur-tests-leader"));
					if (optOut)
					{
						_ = le.WithoutFencingTokens();
					}
				});
				break;

			case "sqlserver-factory-builder":
				_ = services.AddExcaliburLeaderElection(le =>
				{
					_ = le.UseSqlServerFactory(s => s.ConnectionString(SqlServerConnectionString));
					if (optOut)
					{
						_ = le.WithoutFencingTokens();
					}
				});
				break;

			default:
				throw new ArgumentOutOfRangeException(nameof(entryPoint), entryPoint, "Unknown entry point.");
		}

		return services.BuildServiceProvider(validateScopes: false);
	}
}
