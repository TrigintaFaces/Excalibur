// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Encryption;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Tests.Shared.Infrastructure;

namespace Excalibur.Compliance.Tests.Erasure;

[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
[Trait("Pattern", "Regression")]
public sealed class ErasureSchedulerTenantScopeShould
{
	private static readonly string[] ExpectedTenantOwners = ["tenant-t", "tenant-u"];
	private static readonly string[] ExpectedTenantT = ["tenant-t"];
	private static readonly string[] ExpectedTenantU = ["tenant-u"];

	[Fact]
	public async Task CompleteNamedTenantRequestThroughSchedulerWithoutDestroyingOtherTenantsKey()
	{
		using var keys = new InMemoryKeyManagementProvider(NullLogger<InMemoryKeyManagementProvider>.Instance);
		var harness = new ErasureLifecycleHarness(keys, keys,
			tenantContext: TenantContextHolder.AmbientContext, requireTenant: true,
			erasureOptions: new ErasureOptions
			{
				KeyShredOnlyErasure = true, MinimumGracePeriod = TimeSpan.Zero, DefaultGracePeriod = TimeSpan.Zero,
				Retention = new ErasureRetentionOptions { SigningKey = new byte[32] },
			});
		var keyT = SubjectKeyHandle.ForSubject(new TenantId("tenant-t"), "shared-subject", TestDataSubjectHasher.Instance).Value;
		var keyU = SubjectKeyHandle.ForSubject(new TenantId("tenant-u"), "shared-subject", TestDataSubjectHasher.Instance).Value;
		_ = await keys.RotateKeyAsync(keyT, EncryptionAlgorithm.Aes256Gcm, "crypto-shred", null, CancellationToken.None);
		_ = await keys.RotateKeyAsync(keyU, EncryptionAlgorithm.Aes256Gcm, "crypto-shred", null, CancellationToken.None);
		(await keys.GetKeyAsync(keyT, CancellationToken.None)).ShouldNotBeNull();
		var originalU = await keys.GetKeyAsync(keyU, CancellationToken.None);
		originalU.ShouldNotBeNull();
		var request = Request("shared-subject");
		using (TenantContextHolder.BeginScope("tenant-t"))
		{
			_ = await harness.Service.RequestErasureAsync(request, CancellationToken.None);
		}
		using var caller = TenantContextHolder.BeginScope("tenant-u");
		using var container = SchedulerContainer(harness.Store, harness.Service);
		using var scheduler = Scheduler(container);
		await scheduler.StartAsync(CancellationToken.None);
		try
		{
			(await WaitHelpers.WaitUntilAsync(async () =>
			{
				using var owner = TenantContextHolder.BeginScope("tenant-t");
				return (await harness.StatusOfAsync(request.RequestId)) == ErasureRequestStatus.Completed;
			}, TestTimeouts.Scale(TimeSpan.FromSeconds(5)))).ShouldBeTrue("the scheduler must reach the row its estate-wide scan discovered");
		}
		finally
		{
			await scheduler.StopAsync(CancellationToken.None).WaitAsync(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		}
		TenantContextHolder.Current.ShouldBe("tenant-u");
		(await keys.GetKeyAsync(keyT, CancellationToken.None)).ShouldBeNull();
		(await keys.GetKeyAsync(keyU, CancellationToken.None)).ShouldNotBeNull();
		(await keys.GetKeyAsync(keyU, CancellationToken.None))!.Generation.ShouldBe(originalU!.Generation);
		using var verification = TenantContextHolder.BeginScope("tenant-t");
		(await harness.Store.GetCertificateAsync(request.RequestId, CancellationToken.None)).ShouldNotBeNull();
	}

	[Fact]
	public async Task DiscoverAndCompleteNamedOwnersOnlyAfterProviderConfirmsDestruction()
	{
		var admin = KeyDestructionFakes.AdminThatReportsAGenerationForEveryKey();
		var provider = KeyDestructionFakes.ProviderThatReportsDestruction();
		A.CallTo(() => admin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult(KeyDestructionOutcome.ScheduledAt(DateTimeOffset.UtcNow.AddDays(7))));
		var harness = new ErasureLifecycleHarness(admin, provider,
			tenantContext: TenantContextHolder.AmbientContext, requireTenant: true);
		var requests = new List<(string Tenant, Guid Id)>();
		foreach (var tenant in new[] { "tenant-t", "tenant-u" })
		{
			using var owner = TenantContextHolder.BeginScope(tenant);
			var (id, _, _) = await harness.SubmitAndExecuteAsync("shared-subject");
			(await harness.StatusOfAsync(id)).ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);
			(await harness.Store.GetCertificateAsync(id, CancellationToken.None)).ShouldBeNull();
			requests.Add((tenant, id));
		}
		using var caller = TenantContextHolder.BeginScope("unrelated-caller");
		(await harness.Processor.CompletePendingErasuresAsync(CancellationToken.None)).ShouldBe(0);
		provider.ReportsEveryKeyDestroyed();
		(await harness.Processor.CompletePendingErasuresAsync(CancellationToken.None)).ShouldBe(2);
		TenantContextHolder.Current.ShouldBe("unrelated-caller");
		foreach (var (tenant, id) in requests)
		{
			using var owner = TenantContextHolder.BeginScope(tenant);
			(await harness.StatusOfAsync(id)).ShouldBe(ErasureRequestStatus.Completed);
			(await harness.Store.GetCertificateAsync(id, CancellationToken.None)).ShouldNotBeNull();
		}
	}

	[Fact]
	public async Task BackgroundDiscoveryPagesOwnersAndPreservesConsumerTenantFloor()
	{
		var store = new InMemoryErasureStore(TestDataSubjectHasher.Instance, TenantContextHolder.AmbientContext,
			Options.Create(new TenantContextOptions { RequireTenant = true }), TimeProvider.System);
		var expected = new List<Guid>();
		var when = DateTimeOffset.UtcNow.AddDays(-1);
		foreach (var tenant in new[] { "tenant-t", "tenant-u", "tenant-t" })
		{
			using var owner = TenantContextHolder.BeginScope(tenant);
			var request = Request(tenant) with { RequestedAt = when };
			await store.SaveRequestAsync(request, when, CancellationToken.None);
			// ENROL VIA THE CLAIM, because that is the only way the product reaches this status. Writing
			// AwaitingKeyDestruction is conditional on the request having been claimed: the status is the
			// completion pass's DISCOVERY predicate, and a request that was never executed has had no keys
			// destroyed for the provider to confirm. A fixture that wrote it directly was asserting over a row
			// the store refuses to create, and it discarded the refusal, so the arm failed later as a count.
			// The comment above said "enrol via the claim" when the claim was still a status write. It is
			// its own member now, so the fixture takes a real one and presents its identity on the handoff.
			var claim = await store.ClaimForExecutionAsync(
				request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None);
			claim.Outcome.ShouldBe(ErasureClaimOutcome.Granted);
			(await store.UpdateStatusAsync(request.RequestId, ErasureRequestStatus.AwaitingKeyDestruction, expectedStatus: null, null, claim.ClaimIdentity, CancellationToken.None)).ShouldBe(ErasureWriteOutcome.Applied);
			expected.Add(request.RequestId);
		}
		using var caller = TenantContextHolder.BeginScope("tenant-t");
		await store.SaveRequestAsync(Request("scheduled"), when, CancellationToken.None);
		var consumer = await store.ListRequestsAsync(ErasureRequestStatus.AwaitingKeyDestruction, null, null, null, 1, 100, CancellationToken.None);
		consumer.Count.ShouldBe(2);
		consumer.ShouldAllBe(row => row.TenantId == "tenant-t");
		(await store.ListRequestsAsync(null, "tenant-u", null, null, 1, 100, CancellationToken.None)).ShouldBeEmpty();
		var background = store.GetService(typeof(IErasureBackgroundQueryStore)).ShouldBeAssignableTo<IErasureBackgroundQueryStore>();
		var actual = new List<ErasureStatus>();
		for (var page = 1; page <= 3; page++)
		{
			actual.AddRange(await background.GetAwaitingKeyDestructionRequestsAsync(page, 1, CancellationToken.None));
		}
		actual.Select(row => row.RequestId).Order().ShouldBe(expected.Order());
		actual.Select(row => row.TenantId).ShouldContain("tenant-u");
		(await background.GetAwaitingKeyDestructionRequestsAsync(int.MaxValue, 1000, CancellationToken.None)).ShouldBeEmpty();
		TenantContextHolder.Current.ShouldBe("tenant-t");
	}

	[Fact]
	public async Task CompleteEveryOwnerAcrossPageBoundaryBeforeMutatingDiscoverySet()
	{
		var admin = KeyDestructionFakes.AdminThatReportsAGenerationForEveryKey();
		var provider = KeyDestructionFakes.ProviderThatReportsDestruction();
		A.CallTo(() => admin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult(KeyDestructionOutcome.ScheduledAt(DateTimeOffset.UtcNow.AddDays(7))));
		var harness = new ErasureLifecycleHarness(admin, provider,
			tenantContext: TenantContextHolder.AmbientContext, requireTenant: true);
		var requests = new List<(string Tenant, Guid Id)>();
		for (var index = 0; index < 501; index++)
		{
			var tenant = index % 2 == 0 ? "tenant-t" : "tenant-u";
			using var owner = TenantContextHolder.BeginScope(tenant);
			var (id, _, _) = await harness.SubmitAndExecuteAsync($"subject-{index}");
			(await harness.StatusOfAsync(id)).ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);
			requests.Add((tenant, id));
		}
		provider.ReportsEveryKeyDestroyed();
		using var caller = TenantContextHolder.BeginScope("unrelated-caller");
		(await harness.Processor.CompletePendingErasuresAsync(CancellationToken.None)).ShouldBe(501);
		TenantContextHolder.Current.ShouldBe("unrelated-caller");
		foreach (var (tenant, id) in requests)
		{
			using var owner = TenantContextHolder.BeginScope(tenant);
			(await harness.StatusOfAsync(id)).ShouldBe(ErasureRequestStatus.Completed);
			(await harness.Store.GetCertificateAsync(id, CancellationToken.None)).ShouldNotBeNull();
		}
		(await harness.Processor.CompletePendingErasuresAsync(CancellationToken.None)).ShouldBe(0);
	}

	[Fact]
	public async Task RefuseMissingBackgroundFacetWithoutFallingBackToConsumerListing()
	{
		var harness = new ErasureLifecycleHarness(
			KeyDestructionFakes.AdminThatReportsAGenerationForEveryKey(),
			KeyDestructionFakes.ProviderThatReportsDestruction());
		var store = A.Fake<IErasureStore>();
		A.CallTo(() => store.GetService(typeof(IErasureBackgroundQueryStore))).Returns(null);
		var processor = new ErasureCompletionProcessor(harness.Service, store, harness.Verifier,
			NullLogger<ErasureCompletionProcessor>.Instance);
		var exception = await Should.ThrowAsync<InvalidOperationException>(
			() => processor.CompletePendingErasuresAsync(CancellationToken.None));
		exception.Message.ShouldContain(nameof(IErasureBackgroundQueryStore));
		A.CallTo(() => store.GetService(typeof(IErasureQueryStore))).MustNotHaveHappened();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PersistFailureUnderRecordedOwnerAndContinueOtherTenants(bool throws)
	{
		var harness = new ErasureLifecycleHarness(
			KeyDestructionFakes.AdminThatReportsAGenerationForEveryKey(),
			KeyDestructionFakes.ProviderThatReportsDestruction(),
			tenantContext: TenantContextHolder.AmbientContext, requireTenant: true);
		var failed = Request("failed-subject");
		var healthy = Request("healthy-subject");
		using (TenantContextHolder.BeginScope("tenant-t"))
		{
			await harness.Store.SaveRequestAsync(failed, DateTimeOffset.UtcNow.AddMinutes(-1), CancellationToken.None);
		}
		using (TenantContextHolder.BeginScope("tenant-u"))
		{
			await harness.Store.SaveRequestAsync(healthy, DateTimeOffset.UtcNow.AddMinutes(-1), CancellationToken.None);
		}
		var executor = A.Fake<IErasureExecutor>();
		var observed = new List<string?>();
		A.CallTo(() => executor.ExecuteAsync(A<Guid>._, A<CancellationToken>._))
			.ReturnsLazily((Guid id, CancellationToken _) =>
			{
				observed.Add(TenantContextHolder.Current);
				if (id == failed.RequestId && throws)
				{
					throw new InvalidOperationException("controlled execution failure");
				}
				return Task.FromResult(ErasureExecutionResult.Failed("controlled execution failure"));
			});
		using var caller = TenantContextHolder.BeginScope("unrelated-caller");
		using var container = SchedulerContainer(harness.Store, executor);
		using var scheduler = new ErasureSchedulerBackgroundService(
			container.GetRequiredService<IServiceScopeFactory>(),
			Options.Create(new ErasureSchedulerOptions
			{
				PollingInterval = TimeSpan.FromHours(1), MaxRetryAttempts = 1,
			}), NullLogger<ErasureSchedulerBackgroundService>.Instance);
		await scheduler.StartAsync(CancellationToken.None);
		try
		{
			(await WaitHelpers.WaitUntilAsync(async () =>
			{
				using var owner = TenantContextHolder.BeginScope("tenant-u");
				return await harness.StatusOfAsync(healthy.RequestId) == ErasureRequestStatus.Failed;
			}, TestTimeouts.Scale(TimeSpan.FromSeconds(5)))).ShouldBeTrue();
		}
		finally
		{
			await scheduler.StopAsync(CancellationToken.None).WaitAsync(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		}
		TenantContextHolder.Current.ShouldBe("unrelated-caller");
		observed.Order().ShouldBe(ExpectedTenantOwners);
		using var verification = TenantContextHolder.BeginScope("tenant-t");
		(await harness.StatusOfAsync(failed.RequestId)).ShouldBe(ErasureRequestStatus.Failed);
		(await harness.Store.GetStatusAsync(failed.RequestId, CancellationToken.None))!.ErrorMessage
			.ShouldContain("controlled execution failure");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task SkipMalformedRecordedOwnerWithoutExecutingOrWritingAndContinueBatch(bool overlength)
	{
		var malformed = ScheduledStatus(overlength ? new string('x', TenantId.MaxLength + 1) : "   ");
		var valid = ScheduledStatus("tenant-u");
		var store = A.Fake<IErasureStore>();
		var query = A.Fake<IErasureQueryStore>();
		A.CallTo(() => store.GetService(typeof(IErasureQueryStore))).Returns(query);
		A.CallTo(() => query.GetScheduledRequestsAsync(A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult<IReadOnlyList<ErasureStatus>>([malformed, valid]));
		var executor = A.Fake<IErasureExecutor>();
		var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		A.CallTo(() => executor.ExecuteAsync(valid.RequestId, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				TenantContextHolder.Current.ShouldBe("tenant-u");
				reached.TrySetResult();
				return Task.FromResult(ErasureExecutionResult.Succeeded(0, 0));
			});
		using var caller = TenantContextHolder.BeginScope("unrelated-caller");
		using var container = SchedulerContainer(store, executor);
		using var scheduler = Scheduler(container);
		await scheduler.StartAsync(CancellationToken.None);
		try
		{
			await reached.Task.WaitAsync(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		}
		finally
		{
			await scheduler.StopAsync(CancellationToken.None).WaitAsync(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		}
		A.CallTo(() => executor.ExecuteAsync(malformed.RequestId, A<CancellationToken>._)).MustNotHaveHappened();
		A.CallTo(() => store.GetStatusAsync(A<Guid>._, A<CancellationToken>._)).MustNotHaveHappened();
		A.CallTo(() => store.UpdateStatusAsync(A<Guid>._, A<ErasureRequestStatus>._, A<ErasureRequestStatus?>._, A<string?>._, A<string?>._, A<CancellationToken>._))
			.MustNotHaveHappened();

		// The claim is arranged explicitly now. The wildcard status setup above used to cover it, because
		// taking custody WAS a status write; it is a separate member now, and a fake with no setup returns
		// a default that is deliberately not a grant -- so without this the service refuses every arm.
		A.CallTo(() => store.ClaimForExecutionAsync(
				A<Guid>._, A<ErasureRequestStatus>._, A<TimeSpan>._, A<CancellationToken>._))
			.Returns(ErasureClaimResult.Granted("test-claim-identity"));

		// The completion returns an outcome now, where it used to return a bare Task with no value
		// to arrange. A fake with no setup returns the default, the default is deliberately not
		// Applied, and the service correctly stands down on anything else -- so without this every
		// arm here reports a refusal. Applied is what a bare Task meant.
		A.CallTo(() => store.RecordCompletionAsync(
				A<Guid>._, A<int>._, A<int>._, A<Guid>._, A<string>._, A<CancellationToken>._))
			.Returns(ErasureWriteOutcome.Applied);
		store.AcceptsKeyWrites();
		TenantContextHolder.Current.ShouldBe("unrelated-caller");
	}

	[Fact]
	public async Task StopCancellationWithoutRetryingOrWritingUnderAnyOwner()
	{
		var first = ScheduledStatus("tenant-t");
		var next = ScheduledStatus("tenant-u");
		var store = A.Fake<IErasureStore>();
		var query = A.Fake<IErasureQueryStore>();
		A.CallTo(() => store.GetService(typeof(IErasureQueryStore))).Returns(query);
		A.CallTo(() => query.GetScheduledRequestsAsync(A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult<IReadOnlyList<ErasureStatus>>([first, next]));
		var executor = A.Fake<IErasureExecutor>();
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		A.CallTo(() => executor.ExecuteAsync(first.RequestId, A<CancellationToken>._))
			.ReturnsLazily(async (Guid _, CancellationToken token) =>
			{
				TenantContextHolder.Current.ShouldBe("tenant-t");
				entered.TrySetResult();
				await Task.Delay(Timeout.InfiniteTimeSpan, token);
				return ErasureExecutionResult.Succeeded(0, 0);
			});
		using var caller = TenantContextHolder.BeginScope("unrelated-caller");
		using var container = SchedulerContainer(store, executor);
		using var scheduler = Scheduler(container);
		await scheduler.StartAsync(CancellationToken.None);
		try
		{
			await entered.Task.WaitAsync(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		}
		finally
		{
			await scheduler.StopAsync(CancellationToken.None).WaitAsync(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		}
		A.CallTo(() => executor.ExecuteAsync(next.RequestId, A<CancellationToken>._)).MustNotHaveHappened();
		A.CallTo(() => store.GetStatusAsync(A<Guid>._, A<CancellationToken>._)).MustNotHaveHappened();
		A.CallTo(() => store.UpdateStatusAsync(A<Guid>._, A<ErasureRequestStatus>._, A<ErasureRequestStatus?>._, A<string?>._, A<string?>._, A<CancellationToken>._))
			.MustNotHaveHappened();
		TenantContextHolder.Current.ShouldBe("unrelated-caller");
	}

	[Fact]
	public async Task SkipMalformedCompletionOwnerAndConfirmNextRecordedOwner()
	{
		var (harness, waiting) = await PendingNamedRequestsAsync(TenantScope.UntenantedSentinel);
		// A real legacy row makes a missing ownership refusal observable: blank scope would resolve to
		// the sentinel partition and reach verification, rather than disappear as a nonexistent id.
		var malformed = waiting[0] with { TenantId = "   " };
		var verifier = A.Fake<IErasureVerificationService>();
		var observed = new List<string?>();
		A.CallTo(() => verifier.VerifyKeyDeletionAsync(A<string>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				observed.Add(TenantContextHolder.Current);
				return Task.FromResult(false);
			});
		var processor = CompletionWithDiscovery(harness, verifier, [malformed, waiting[1]]);
		using var caller = TenantContextHolder.BeginScope("unrelated-caller");
		(await processor.CompletePendingErasuresAsync(CancellationToken.None)).ShouldBe(0);
		observed.ShouldBe(ExpectedTenantU);
		TenantContextHolder.Current.ShouldBe("unrelated-caller");
		foreach (var request in waiting)
		{
			using var owner = TenantContextHolder.BeginScope(request.TenantId);
			(await harness.StatusOfAsync(request.RequestId)).ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);
			(await harness.Store.GetCertificateAsync(request.RequestId, CancellationToken.None)).ShouldBeNull();
		}
	}

	[Fact]
	public async Task PropagateCancellationDuringConfirmationAndRestoreCallerWithoutConfirmingNextOwner()
	{
		var (harness, waiting) = await PendingNamedRequestsAsync();
		using var cancellation = new CancellationTokenSource();
		var verifier = A.Fake<IErasureVerificationService>();
		var observed = new List<string?>();
		A.CallTo(() => verifier.VerifyKeyDeletionAsync(A<string>._, A<CancellationToken>._))
			.ReturnsLazily((string _, CancellationToken token) =>
			{
				observed.Add(TenantContextHolder.Current);
				cancellation.Cancel();
				return Task.FromCanceled<bool>(token);
			});
		var processor = CompletionWithDiscovery(harness, verifier, waiting);
		using var caller = TenantContextHolder.BeginScope("unrelated-caller");
		_ = await Should.ThrowAsync<OperationCanceledException>(
			() => processor.CompletePendingErasuresAsync(cancellation.Token));
		observed.ShouldBe(ExpectedTenantT);
		TenantContextHolder.Current.ShouldBe("unrelated-caller");
		foreach (var request in waiting)
		{
			using var owner = TenantContextHolder.BeginScope(request.TenantId);
			(await harness.StatusOfAsync(request.RequestId)).ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);
			(await harness.Store.GetCertificateAsync(request.RequestId, CancellationToken.None)).ShouldBeNull();
		}
	}

	private static ErasureCompletionProcessor CompletionWithDiscovery(
		ErasureLifecycleHarness harness, IErasureVerificationService verifier, IReadOnlyList<ErasureStatus> waiting)
	{
		var store = A.Fake<IErasureStore>();
		var background = A.Fake<IErasureBackgroundQueryStore>();
		A.CallTo(() => store.GetService(typeof(IErasureBackgroundQueryStore))).Returns(background);
		A.CallTo(() => background.GetAwaitingKeyDestructionRequestsAsync(1, 500, A<CancellationToken>._))
			.Returns(Task.FromResult(waiting));
		return new ErasureCompletionProcessor(harness.Service, store, verifier,
			NullLogger<ErasureCompletionProcessor>.Instance);
	}

	private static async Task<(ErasureLifecycleHarness Harness, IReadOnlyList<ErasureStatus> Waiting)> PendingNamedRequestsAsync(
		string firstTenant = "tenant-t")
	{
		var admin = KeyDestructionFakes.AdminThatReportsAGenerationForEveryKey();
		var provider = KeyDestructionFakes.ProviderThatReportsDestruction();
		A.CallTo(() => admin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult(KeyDestructionOutcome.ScheduledAt(DateTimeOffset.UtcNow.AddDays(7))));
		var harness = new ErasureLifecycleHarness(admin, provider,
			tenantContext: TenantContextHolder.AmbientContext, requireTenant: true);
		var waiting = new List<ErasureStatus>();
		foreach (var tenant in new[] { firstTenant, "tenant-u" })
		{
			using var owner = TenantContextHolder.BeginScope(tenant);
			var (id, _, _) = await harness.SubmitAndExecuteAsync("shared-subject");
			var status = await harness.Store.GetStatusAsync(id, CancellationToken.None);
			status.ShouldNotBeNull();
			status.Status.ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);
			waiting.Add(status);
		}
		return (harness, waiting);
	}

	private static ErasureStatus ScheduledStatus(string tenant) => new()
	{
		TenantPartition = KeyedTenantPartition.Untenanted,
		RequestId = Guid.NewGuid(), DataSubjectIdHash = "test-subject", IdType = DataSubjectIdType.UserId,
		Scope = ErasureScope.User, LegalBasis = ErasureLegalBasis.DataSubjectRequest,
		Status = ErasureRequestStatus.Scheduled, RequestedBy = "test", TenantId = tenant,
		RequestedAt = DateTimeOffset.UtcNow.AddDays(-1), UpdatedAt = DateTimeOffset.UtcNow,
		ScheduledExecutionAt = DateTimeOffset.UtcNow.AddMinutes(-1),
	};

	private static ErasureRequest Request(string subject) => new()
	{
		DataSubjectId = subject, IdType = DataSubjectIdType.UserId,
		LegalBasis = ErasureLegalBasis.DataSubjectRequest, RequestedBy = "test",
	};

	private static ServiceProvider SchedulerContainer(IErasureStore store, IErasureExecutor executor)
	{
		var services = new ServiceCollection();
		services.AddSingleton(store);
		services.AddSingleton(executor);
		return services.BuildServiceProvider();
	}

	private static ErasureSchedulerBackgroundService Scheduler(ServiceProvider container) => new(
		container.GetRequiredService<IServiceScopeFactory>(),
		Options.Create(new ErasureSchedulerOptions
		{
			Enabled = true, PollingInterval = TimeSpan.FromHours(1), BatchSize = 10,
		}), NullLogger<ErasureSchedulerBackgroundService>.Instance);

	/// <summary>
	/// SAFETY: a request recording no tenant identity is REFUSED, not scoped to the untenanted sentinel.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The scope helper substituted <c>TenantScope.UntenantedSentinel</c> for a null, which turned "we never
	/// recorded whose data this is" into "this data belongs to nobody". Key handles are derived from this
	/// identity, so the substitution meant destroying keys under an identity the data was never encrypted
	/// under -- while the run reported success, because nothing downstream can tell a substituted scope from
	/// a recorded one.
	/// </para>
	/// <para>
	/// Refusing costs no legitimate path: both relational stores declare the column NOT NULL (SQL Server
	/// <c>TenantId NVARCHAR(64) ... NOT NULL</c>, Postgres <c>tenant_id ... NOT NULL DEFAULT</c> the
	/// sentinel), and a single-tenant host files as the default tenant identity, which is a real identity
	/// rather than a reserved marker. So a null is unreachable from a real store and means the identity was
	/// never captured.
	/// </para>
	/// </remarks>
	[Fact]
	public void RefuseARequestThatRecordsNoTenantIdentity()
	{
		var thrown = Should.Throw<ArgumentException>(
			() => ErasureRequestTenantScope.Begin(ScopeFixtureRequest(tenant: null)));

		thrown.Message.ShouldContain(
			"never captured",
			customMessage:
				"the refusal must tell an operator the identity is MISSING rather than that the data is "
				+ "untenanted. Those are the two facts the substitution conflated, and the operator is the "
				+ "only one who can still answer the first.");
	}

	/// <summary>
	/// SAFETY: a blank recorded identity is refused too.
	/// </summary>
	[Fact]
	public void RefuseARequestRecordingABlankTenantIdentity() =>
		Should.Throw<ArgumentException>(
			() => ErasureRequestTenantScope.Begin(ScopeFixtureRequest(tenant: "   ")));

	/// <summary>
	/// LIVENESS: a recorded identity still enters THAT scope, including the sentinel when it was recorded.
	/// </summary>
	/// <remarks>
	/// Without this arm the two above are satisfied by a helper that refuses every request -- safe, and
	/// completely inert, halting every erasure in the system. The sentinel case is asserted explicitly
	/// because it is the value Postgres's own column default writes: it is a legitimate RECORDED identity,
	/// and only an ABSENT one is refused. Conflating those would break every host relying on that default.
	/// </remarks>
	[Theory]
	[InlineData("tenant-alpha")]
	[InlineData("__untenanted__")]
	public void EnterTheRecordedTenantScope(string tenant)
	{
		using (ErasureRequestTenantScope.Begin(ScopeFixtureRequest(tenant)))
		{
			TenantContextHolder.Current.ShouldBe(
				tenant,
				"the scope must be the identity the request RECORDED. A helper that refused everything would "
				+ "pass both safety arms above and halt every erasure in the system.");
		}
	}

	// The null suppression is deliberate and is the point of the fixture. ErasureStatus.TenantId is a
	// required non-nullable member, so an unowned request is inexpressible in a correctly-typed program and
	// the absent-identity arm below could not otherwise construct its input. The runtime refusal is kept
	// because a consumer who suppresses the same way reaches the guard, and it is on a cold path: once per
	// erasure scope, never per message.
	private static ErasureStatus ScopeFixtureRequest(string? tenant) =>
		new()
		{
			TenantPartition = KeyedTenantPartition.Untenanted,
			TenantId = tenant!,
			RequestId = Guid.NewGuid(),
			DataSubjectIdHash = "abc123hash",
			IdType = DataSubjectIdType.Email,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.DataSubjectRequest,
			Status = ErasureRequestStatus.Scheduled,
			RequestedBy = "test@example.com",
			RequestedAt = DateTimeOffset.UtcNow.AddDays(-3),
			UpdatedAt = DateTimeOffset.UtcNow,
		};

}
