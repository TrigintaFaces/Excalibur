// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Testing;
using Excalibur.Testing.Conformance;

using Shouldly;

using Xunit;

namespace Excalibur.Tests.Testing.Conformance;

/// <summary>
/// The concurrent-provisioning arm of the key-management kit holds a provider to the contract its suite
/// declares, and neither declaration is a way through: an atomic provider is failed for handing out two
/// versions or two generations, a non-atomic one is failed for losing a version, for demoting one to anything
/// but decrypt-only, and for never racing at all.
/// </summary>
/// <remarks>
/// Each arm runs the kit against a scripted provider that implements <see cref="IKeyManagementProvider"/>
/// directly and misbehaves in exactly one way. Every refusal is paired with the well-behaved provider of the
/// same tier passing, so the arms cannot be satisfied by a kit that refuses everything.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class KeyProvisioningRaceArmsBindShould
{
	[Fact]
	public async Task PassAnAtomicProviderThatHandsEveryCallerTheSameKey() =>
		await new Probe(Behaviour.Atomic, atomic: true).CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther();

	[Fact]
	public async Task FailAnAtomicProviderThatHandsOutTwoVersions()
	{
		var ex = await Should.ThrowAsync<TestFixtureAssertionException>(
			() => new Probe(Behaviour.VersionPerCall, atomic: true).CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther());

		ex.Message.ShouldContain("different versions");
	}

	[Fact]
	public async Task FailAnAtomicProviderThatHandsOutOneVersionUnderTwoGenerations()
	{
		var ex = await Should.ThrowAsync<TestFixtureAssertionException>(
			() => new Probe(Behaviour.GenerationPerCall, atomic: true).CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther());

		ex.Message.ShouldContain("different generations");
	}

	[Fact]
	public async Task PassANonAtomicProviderThatKeepsEveryVersionAndDemotesTheLosersToDecryptOnly() =>
		await new Probe(Behaviour.VersionPerCall, atomic: false).CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther();

	[Fact]
	public async Task FailASuiteThatDeclaresNonAtomicProvisioningAndNeverDiverges()
	{
		var ex = await Should.ThrowAsync<TestFixtureAssertionException>(
			() => new Probe(Behaviour.Atomic, atomic: false).CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther());

		ex.Message.ShouldContain("never diverged");
	}

	[Fact]
	public async Task FailANonAtomicProviderWhoseLosersAreSuspended()
	{
		var ex = await Should.ThrowAsync<TestFixtureAssertionException>(
			() => new Probe(Behaviour.LosersSuspended, atomic: false).CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther());

		ex.Message.ShouldContain("Suspended");
	}

	[Fact]
	public async Task FailANonAtomicProviderThatLosesAVersionItHandedOut()
	{
		var ex = await Should.ThrowAsync<TestFixtureAssertionException>(
			() => new Probe(Behaviour.LosersForgotten, atomic: false).CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther());

		ex.Message.ShouldContain("returned nothing");
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task StillFailAProviderThatRotatesAKeyAlreadyPresent_WhateverItDeclares(bool atomic)
	{
		// The declaration selects the contract for a race on an ABSENT key. It excuses nothing about a key that
		// is already there.
		var ex = await Should.ThrowAsync<TestFixtureAssertionException>(
			() => new Probe(Behaviour.VersionPerCall, atomic).CreateKeyIfAbsentAsync_WhenPresent_ShouldNotRotateOrDemote());

		ex.Message.ShouldContain("demoted");
	}

	private enum Behaviour
	{
		/// <summary>One version, one generation, whoever asks.</summary>
		Atomic,

		/// <summary>Every call creates a version; the newest is active and the others decrypt-only.</summary>
		VersionPerCall,

		/// <summary>One version, but each caller is told a different generation.</summary>
		GenerationPerCall,

		/// <summary>Every call creates a version; the others are suspended.</summary>
		LosersSuspended,

		/// <summary>Every call creates a version; only the newest can be looked up afterwards.</summary>
		LosersForgotten,
	}

	private sealed class Probe(Behaviour behaviour, bool atomic) : KeyManagementProviderConformanceTestKit
	{
		protected override bool ProvisionsAtomically => atomic;

		protected override IKeyManagementProvider CreateProvider() => new ScriptedProvider(behaviour);
	}

	/// <summary>Implements the interface directly; inherits nothing that could supply the behaviour under test.</summary>
	private sealed class ScriptedProvider(Behaviour behaviour) : IKeyManagementProvider
	{
		private readonly Lock _gate = new();
		private readonly Dictionary<string, List<KeyMetadata>> _keys = [];

		public Task<KeyMetadata> CreateKeyIfAbsentAsync(
			string keyId, EncryptionAlgorithm algorithm, string? purpose, CancellationToken cancellationToken)
		{
			lock (_gate)
			{
				if (!_keys.TryGetValue(keyId, out var versions))
				{
					_keys[keyId] = versions = [];
				}

				if (versions.Count == 0 || behaviour is not (Behaviour.Atomic or Behaviour.GenerationPerCall))
				{
					for (var i = 0; i < versions.Count; i++)
					{
						versions[i] = versions[i] with
						{
							Status = behaviour == Behaviour.LosersSuspended ? KeyStatus.Suspended : KeyStatus.DecryptOnly,
						};
					}

					versions.Add(new KeyMetadata
					{
						KeyId = keyId,
						Version = versions.Count + 1,
						Generation = versions.Count == 0 ? KeyGeneration.Mint() : versions[0].Generation,
						Status = KeyStatus.Active,
						Algorithm = algorithm,
						CreatedAt = DateTimeOffset.UnixEpoch,
					});
				}

				var current = versions[^1];

				return Task.FromResult(
					behaviour == Behaviour.GenerationPerCall ? current with { Generation = KeyGeneration.Mint() } : current);
			}
		}

		public Task<KeyMetadata?> GetKeyAsync(string keyId, CancellationToken cancellationToken)
		{
			lock (_gate)
			{
				return Task.FromResult(_keys.TryGetValue(keyId, out var versions) && versions.Count > 0 ? versions[^1] : null);
			}
		}

		public Task<KeyMetadata?> GetKeyVersionAsync(string keyId, int version, CancellationToken cancellationToken)
		{
			lock (_gate)
			{
				if (!_keys.TryGetValue(keyId, out var versions))
				{
					return Task.FromResult<KeyMetadata?>(null);
				}

				var found = versions.Find(v => v.Version == version);

				return Task.FromResult(
					behaviour == Behaviour.LosersForgotten && !ReferenceEquals(found, versions[^1]) ? null : found);
			}
		}

		public Task<KeyMetadata?> GetActiveKeyAsync(string? purpose, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<KeyRotationResult> RotateKeyAsync(
			string keyId, EncryptionAlgorithm algorithm, string? purpose, DateTimeOffset? expiresAt, CancellationToken cancellationToken) =>
			throw new NotSupportedException();
	}
}
