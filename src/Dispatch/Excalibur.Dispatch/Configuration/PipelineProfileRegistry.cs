// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Collections.Concurrent;

using Excalibur.Dispatch.Routing;

namespace Excalibur.Dispatch.Configuration;

/// <summary>
/// Default implementation of the pipeline profile registry.
/// </summary>
internal sealed class PipelineProfileRegistry : IPipelineProfileRegistry
{
	private readonly ConcurrentDictionary<string, IPipelineProfile> _profiles = new(StringComparer.Ordinal);
	private volatile string? _defaultProfileName;
	private readonly IMiddlewareApplicabilityStrategy? _applicabilityStrategy;

	private readonly Lock _mutationLock = new();
	private IPipelineProfile[] _profileSnapshot = [];

	/// <summary>
	/// Initializes a new instance of the <see cref="PipelineProfileRegistry"/> class.
	/// Creates a new pipeline profile registry.
	/// </summary>
	public PipelineProfileRegistry(IMiddlewareApplicabilityStrategy? applicabilityStrategy = null)
	{
		_applicabilityStrategy = applicabilityStrategy;

		// Register default profiles
		RegisterDefaultProfiles();
	}

	/// <inheritdoc />
	public void RegisterProfile(IPipelineProfile profile)
	{
		ArgumentNullException.ThrowIfNull(profile);

		lock (_mutationLock)
		{
			if (!_profiles.TryAdd(profile.Name, profile))
			{
				throw new InvalidOperationException($"A profile with name '{profile.Name}' is already registered");
			}
			Volatile.Write(ref _profileSnapshot, [.. _profileSnapshot, profile]);
		}
	}

	/// <inheritdoc />
	public IPipelineProfile? GetProfile(string profileName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(profileName);

		return _profiles.TryGetValue(profileName, out var profile) ? profile : null;
	}

	/// <inheritdoc />
	public IEnumerable<IPipelineProfile> GetAllProfiles() => _profiles.Values.ToList();

	/// <inheritdoc />
	public IEnumerable<string> GetProfileNames() => _profiles.Keys.ToList();

	/// <inheritdoc />
	public bool RemoveProfile(string profileName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
		lock (_mutationLock)
		{
			if (!_profiles.TryRemove(profileName, out _))
			{
				return false;
			}
			Volatile.Write(ref _profileSnapshot, _profileSnapshot.Where(profile =>
				!StringComparer.Ordinal.Equals(profile.Name, profileName)).ToArray());
			if (StringComparer.Ordinal.Equals(_defaultProfileName, profileName))
			{
				_defaultProfileName = null;
			}
			return true;
		}
	}

	/// <inheritdoc />
	public IPipelineProfile? SelectProfile(IDispatchMessage message)
	{
		ArgumentNullException.ThrowIfNull(message);

		// Matchers may depend on message instance values. Only membership is snapshotted.
		var profileValues = Volatile.Read(ref _profileSnapshot);

		// Determine message kinds
		// One classifier answers this question. Without a configured strategy the default one is used
		// directly rather than assuming a kind, so profile selection cannot disagree with middleware
		// applicability about what a message is.
		var messageKinds = _applicabilityStrategy?.DetermineMessageKinds(message)
			?? Delivery.DefaultMiddlewareApplicabilityStrategy.DetermineMessageKinds(message.GetType());


		// Find the most specific compatible profile. Prioritize strict profiles for Actions, lightweight for Events.
		if ((messageKinds & MessageKinds.Action) != MessageKinds.None)
		{
			foreach (var p in profileValues)
			{
				if (p.IsStrict && IsProfileCompatible(p, message))
				{
					return p;
				}
			}
		}

		if ((messageKinds & MessageKinds.Event) != MessageKinds.None)
		{
			foreach (var p in profileValues)
			{
				if (!p.IsStrict && p.SupportedMessageKinds == MessageKinds.Event && IsProfileCompatible(p, message))
				{
					return p;
				}
			}
		}

		// Fall back to any compatible profile, preferring strict
		IPipelineProfile? bestFallback = null;
		foreach (var p in profileValues)
		{
			if (IsProfileCompatible(p, message))
			{
				if (p.IsStrict)
				{
					return p; // Strict profiles have highest priority
				}

				bestFallback ??= p;
			}
		}

		return bestFallback;
	}

	/// <summary>
	/// Checks whether a profile is compatible with a message by delegating to <see cref="IPipelineProfileMatcher"/>.
	/// </summary>
	private static bool IsProfileCompatible(IPipelineProfile profile, IDispatchMessage message) =>
		profile is IPipelineProfileMatcher matcher && matcher.IsCompatible(message);

	/// <inheritdoc />
	public void SetDefaultProfile(string profileName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(profileName);

		lock (_mutationLock)
		{
			if (!_profiles.ContainsKey(profileName))
			{
				throw new InvalidOperationException($"Profile '{profileName}' is not registered");
			}
			_defaultProfileName = profileName;
		}
	}

	/// <inheritdoc />
	public string? GetDefaultProfileName() =>
		_defaultProfileName ?? (_profiles.ContainsKey(DefaultPipelineProfiles.Default)
			? DefaultPipelineProfiles.Default
			: null);

	private void RegisterDefaultProfiles()
	{
		// Registering here, in the constructor, is what makes the profile population a STATIC decision
		// rather than something derived at run time. Two claims that used to stand in this comment were
		// false and are corrected rather than deleted, because each one misled a reader into a wrong
		// change:
		//
		// 1. It said reviving DefaultPipelineProfiles "wires the canonical middleware (incl.
		//    OutboxStagingMiddleware) into the registered profiles". That is NOT true of "default",
		//    which is DELIBERATELY EMPTY -- see CreateDefaultProfile, which records the measurement that
		//    emptied it (about 1,760 ns and 1,720 B per dispatch for four middleware) and the separate
		//    reason that seating AuthorizationMiddleware there would no-op silently for a consumer who
		//    never wired auth. OutboxStagingMiddleware lives in "strict" and "internal-event".
		//    Read as written, the old sentence argued for re-running a synthesiser over these profiles,
		//    which would have re-imposed both costs.
		//
		// 2. It said "Profile keys are lowercase/hyphenated", and it was right. Two of the six did not
		//    follow it -- "Document" and "Minimal" -- and because this dictionary is Ordinal,
		//    GetProfile("document") returned null while GetProfile("Document") succeeded. A consumer
		//    following the documented convention could not reach either profile.
		//    FIXED: both are now registered lowercase, so all six follow one convention and the comparer
		//    stays Ordinal. The comparer was deliberately NOT widened to OrdinalIgnoreCase: that would
		//    have made "Document" and "document" the same key everywhere, widening the lookup contract
		//    to hide two misspelt registrations.
		//
		// The history the comment was recording is still true and still worth knowing: these once
		// registered empty shells marked "filled by synthesizer" while the only registrar carrying real
		// middleware had no call sites, and the synthesiser never ran -- it short-circuits on a
		// non-empty registry, which this constructor guarantees it always is.
		RegisterProfile(DefaultPipelineProfiles.CreateDefaultProfile());
		RegisterProfile(DefaultPipelineProfiles.CreateStrictProfile());
		RegisterProfile(DefaultPipelineProfiles.CreateInternalEventProfile());
		RegisterProfile(DefaultPipelineProfiles.CreateDirectProfile());

		// Register a default profile for documents
		RegisterProfile(new PipelineProfile(
			"document",
			"Standard pipeline for document/data transfer messages",
			[
				typeof(RoutingMiddleware), // Documents need routing for delivery
			],
			isStrict: false,
			supportedMessageKinds: MessageKinds.Document));

		// Register a minimal profile
		RegisterProfile(new PipelineProfile(
			"minimal",
			"Minimal pipeline with only essential middleware",
			[
				typeof(RoutingMiddleware), // Minimal profile needs routing for message delivery
			],
			isStrict: false,
			supportedMessageKinds: MessageKinds.All));
	}
}
