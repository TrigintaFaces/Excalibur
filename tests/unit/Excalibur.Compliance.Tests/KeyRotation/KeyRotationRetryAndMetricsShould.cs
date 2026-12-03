// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.KeyRotation;
using Excalibur.Compliance.Monitoring;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Compliance.Tests.KeyRotation;

/// <summary>
/// The retry and metrics options of automatic key rotation take effect: a failed rotation is retried the
/// configured number of times and no more, and rotation outcomes reach the compliance meter only when asked.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class KeyRotationRetryAndMetricsShould
{
	private const int Checks = 8;

	private readonly IKeyManagementProvider _keyProvider = A.Fake<IKeyManagementProvider>();
	private readonly IKeyManagementAdmin _keyAdmin = A.Fake<IKeyManagementAdmin>();
	private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

	/// <summary>
	/// One first attempt plus the configured number of retries, at the default and at non-default values.
	/// Zero retries means the key is attempted exactly once.
	/// </summary>
	[Theory]
	[InlineData(3)]
	[InlineData(1)]
	[InlineData(0)]
	[InlineData(5)]
	public async Task Retry_a_failed_rotation_the_configured_number_of_times(int maxRetryAttempts)
	{
		AKeyThatAlwaysFailsToRotate();
		using var sut = CreateService(o => o.Retry.MaxRetryAttempts = maxRetryAttempts);

		var last = await RunChecksAsync(sut);

		RotationAttempts().MustHaveHappened(1 + maxRetryAttempts, Times.Exactly);

		// The overdue key is not dropped silently once retries stop: every later check still reports it.
		last.KeysDueForRotation.ShouldBe(1);
		last.KeysFailed.ShouldBe(1);
		last.Errors.ShouldHaveSingleItem().KeyId.ShouldBe("key-1");
	}

	/// <summary>With retries disabled a failed key is attempted once, whatever the attempt limit says.</summary>
	[Fact]
	public async Task Not_retry_a_failed_rotation_when_retries_are_disabled()
	{
		AKeyThatAlwaysFailsToRotate();
		using var sut = CreateService(o =>
		{
			o.Retry.RetryFailedRotations = false;
			o.Retry.MaxRetryAttempts = 5;
		});

		var last = await RunChecksAsync(sut);

		RotationAttempts().MustHaveHappenedOnceExactly();
		last.KeysFailed.ShouldBe(1);
	}

	/// <summary>LIVENESS. A retry that succeeds clears the record, so a later failure starts a fresh count.</summary>
	[Fact]
	public async Task Rotate_on_a_retry_that_succeeds()
	{
		AKeyDueForRotation();
		RotationAttempts().ReturnsNextFromSequence(
			KeyRotationResult.Failed("Provider error"),
			KeyRotationResult.Succeeded(Key(version: 2)));
		using var sut = CreateService(o => o.Retry.MaxRetryAttempts = 1);

		_ = await sut.CheckAndRotateAsync(CancellationToken.None);
		_time.Advance(TimeSpan.FromSeconds(2));
		var second = await sut.CheckAndRotateAsync(CancellationToken.None);

		second.KeysRotated.ShouldBe(1);
		second.KeysFailed.ShouldBe(0);
	}

	/// <summary>A forced rotation is an operator's decision and is never held back by exhausted retries.</summary>
	[Fact]
	public async Task Still_force_rotate_a_key_whose_retries_are_exhausted()
	{
		AKeyThatAlwaysFailsToRotate();
		A.CallTo(() => _keyProvider.GetKeyAsync("key-1", A<CancellationToken>._)).Returns(Key());
		using var sut = CreateService(o => o.Retry.MaxRetryAttempts = 0);
		_ = await RunChecksAsync(sut);
		Fake.ClearRecordedCalls(_keyProvider);

		_ = await sut.ForceRotateAsync("key-1", "operator", CancellationToken.None);

		RotationAttempts().MustHaveHappenedOnceExactly();
	}

	/// <summary>Rotation outcomes are recorded on the compliance meter by default, and not when switched off.</summary>
	[Theory]
	[InlineData(true, 1)]
	[InlineData(false, 0)]
	public async Task Record_rotation_outcomes_only_when_metrics_are_enabled(bool enableMetrics, int expected)
	{
		var metrics = A.Fake<IComplianceMetrics>();
		AKeyDueForRotation("key-1");
		A.CallTo(() => _keyAdmin.ListKeysAsync(KeyStatus.Active, null, A<CancellationToken>._))
			.Returns(new List<KeyMetadata> { Key("key-1"), Key("key-2") });
		A.CallTo(() => _keyProvider.RotateKeyAsync(
				"key-1", A<EncryptionAlgorithm>._, A<string?>._, A<DateTimeOffset?>._, A<CancellationToken>._))
			.Returns(KeyRotationResult.Succeeded(Key("key-1", version: 2)));
		A.CallTo(() => _keyProvider.RotateKeyAsync(
				"key-2", A<EncryptionAlgorithm>._, A<string?>._, A<DateTimeOffset?>._, A<CancellationToken>._))
			.Returns(KeyRotationResult.Failed("Provider error"));
		using var sut = CreateService(o => o.EnableMetrics = enableMetrics, metrics);

		_ = await sut.CheckAndRotateAsync(CancellationToken.None);

		A.CallTo(() => metrics.RecordKeyRotation("key-1", A<string>._)).MustHaveHappened(expected, Times.Exactly);
		A.CallTo(() => metrics.RecordKeyRotationFailure("key-2", A<string>._, A<string>._))
			.MustHaveHappened(expected, Times.Exactly);
	}

	/// <summary>The retry and metrics options bind from configuration and reach the service that acts on them.</summary>
	[Fact]
	public async Task Bind_retry_and_metrics_from_configuration()
	{
		AKeyThatAlwaysFailsToRotate();
		var metrics = A.Fake<IComplianceMetrics>();
		var configuration = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?>
			{
				["EnableMetrics"] = "false",
				["Retry:MaxRetryAttempts"] = "2",
				["Retry:RetryFailedRotations"] = "true",
				["Retry:RetryDelay"] = "00:00:01",
			})
			.Build();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(_keyProvider).AddSingleton(_keyAdmin).AddSingleton(metrics);
		_ = services.AddSingleton<TimeProvider>(_time);
		_ = services.AddKeyRotation(configuration);
		await using var provider = services.BuildServiceProvider();
		var scheduler = provider.GetRequiredService<IKeyRotationScheduler>();

		_ = await RunChecksAsync(scheduler);

		RotationAttempts().MustHaveHappened(3, Times.Exactly);
		A.CallTo(() => metrics.RecordKeyRotationFailure(A<string>._, A<string>._, A<string>._)).MustNotHaveHappened();
	}

	private async Task<KeyRotationBatchResult> RunChecksAsync(IKeyRotationScheduler scheduler)
	{
		KeyRotationBatchResult last = null!;
		for (var i = 0; i < Checks; i++)
		{
			last = await scheduler.CheckAndRotateAsync(CancellationToken.None);
			_time.Advance(TimeSpan.FromSeconds(2));
		}

		return last;
	}

	private void AKeyDueForRotation(string keyId = "key-1") =>
		A.CallTo(() => _keyAdmin.ListKeysAsync(KeyStatus.Active, null, A<CancellationToken>._))
			.Returns(new List<KeyMetadata> { Key(keyId) });

	private void AKeyThatAlwaysFailsToRotate()
	{
		AKeyDueForRotation();
		RotationAttempts().Returns(KeyRotationResult.Failed("Provider error"));
	}

	private FakeItEasy.Configuration.IReturnValueArgumentValidationConfiguration<Task<KeyRotationResult>> RotationAttempts() =>
		A.CallTo(() => _keyProvider.RotateKeyAsync(
			A<string>._, A<EncryptionAlgorithm>._, A<string?>._, A<DateTimeOffset?>._, A<CancellationToken>._));

	private static KeyMetadata Key(string keyId = "key-1", int version = 1) =>
		new()
		{
			KeyId = keyId,
			Version = version,
			Status = KeyStatus.Active,
			Algorithm = EncryptionAlgorithm.Aes256Gcm,
			CreatedAt = DateTimeOffset.UtcNow.AddDays(version == 1 ? -100 : 0),
		};

	private KeyRotationService CreateService(Action<KeyRotationOptions> configure, IComplianceMetrics? metrics = null)
	{
		var options = new KeyRotationOptions
		{
			CheckInterval = TimeSpan.FromMinutes(1),
			Retry = new KeyRotationRetryOptions { RetryDelay = TimeSpan.FromSeconds(1) },
		};
		configure(options);
		return new KeyRotationService(
			_keyProvider, _keyAdmin, Options.Create(options), NullLogger<KeyRotationService>.Instance,
			keyCache: null, timeProvider: _time, metrics: metrics);
	}
}
