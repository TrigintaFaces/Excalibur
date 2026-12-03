// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.CryptoShredding;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.DependencyInjection;

/// <summary>
/// Marker registered by <c>AddEventStoreEncryption()</c> to record that the event store is wired for at-rest
/// per-subject field encryption. Its presence (or absence) lets the always-on wiring guard detect a
/// crypto-shred-configured-but-event-store-unencrypted state without walking the decorator chain.
/// </summary>
internal sealed class EventStoreEncryptionMarker;

/// <summary>
/// Marker registered by <c>AddSnapshotEncryption()</c> when it wrapped a registered snapshot store, so the
/// wiring guard can tell a host whose snapshots are encrypted from one that only asked.
/// </summary>
internal sealed class SnapshotEncryptionMarker;

/// <summary>
/// Startup-time guard that runs on every <c>AddEventSourcing()</c> (not only the crypto-shred opt-in) and
/// fails host start if GDPR crypto-shredding is configured (a per-subject <see cref="SubjectFieldCryptor"/> is
/// registered) while the event store is NOT wired for at-rest field encryption — i.e. the consumer configured
/// crypto-shred but never called <c>AddEventSourcingCryptoShredding()</c>. In that state
/// <c>[PersonalData]</c> event fields persist as plaintext and destroying a subject key erases nothing, so the
/// gap fails closed rather than booting as a silent, inert PII hole.
/// </summary>
/// <remarks>
/// <para>
/// The host does not start in this state. A misconfigured PII-at-rest control fails at startup rather than
/// serving traffic while silently defeating crypto-shredding. The predicate is event-store-only, so the
/// deferred projection/outbox/inbox surfaces do not widen it and cannot be broken by it.
/// </para>
/// <para>
/// Presence of the registration is not proof that encryption happens. This guard is the door; the
/// ciphertext-at-rest lock is the lock. Ship only this and we have shipped a marker.
/// </para>
/// <para>
/// The check inspects service <em>registration</em> via <see cref="IServiceProviderIsService"/> and never
/// resolves the probed services. This matters: the validator is a singleton and so holds the root provider,
/// where resolving a scoped service throws when scope validation is enabled and yields a rooted captive
/// instance when it is not. Probing registration returns the same verdict under both settings, and
/// constructs nothing. AOT-safe: no reflection.
/// </para>
/// </remarks>
internal sealed partial class CryptoShreddingWiringValidator : IHostedService, IStartupPrerequisiteValidator
{
	private readonly IServiceProvider _services;
	private readonly ILogger<CryptoShreddingWiringValidator> _logger;

	public CryptoShreddingWiringValidator(IServiceProvider services, ILogger<CryptoShreddingWiringValidator> logger)
	{
		_services = services ?? throw new ArgumentNullException(nameof(services));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}

	public Task StartAsync(CancellationToken cancellationToken)
	{
		Validate();
		return Task.CompletedTask;
	}

	public void Validate()
	{
		// Probe REGISTRATION, never RESOLUTION. This service is a singleton and therefore holds the ROOT
		// provider, so resolving anything SCOPED from here throws InvalidOperationException ("Cannot
		// resolve scoped service ... from root provider") whenever scope validation is enabled — the
		// default for the Development environment. It would fire on the CORRECTLY-wired consumer too,
		// because the probe runs before any verdict is computed. Where scope validation is disabled the
		// same resolve silently succeeds as a rooted captive instance, so a resolve-based verdict is only
		// ever right by coincidence. IServiceProviderIsService answers the question actually being asked —
		// "is this type registered?" — without constructing anything, and returns the same verdict under
		// both settings.
		//
		// CORRECTED: this comment said "resolving the SCOPED SubjectFieldCryptor". That type is registered
		// TryAddSingleton (CryptoShreddingServiceCollectionExtensions.cs), and has been since the change
		// that moved three stateless compliance services off a scoped lifetime because a sample could not
		// start. So the specific hazard named here is not live for THIS type today.
		//
		// THE PRACTICE IS UNCHANGED AND MUST NOT BE READ AS NOW-UNNECESSARY. It does not depend on that
		// type's current lifetime: probing registration is correct whatever the lifetime is, and a future
		// dependency of this validator that IS scoped would reintroduce the hazard silently — a rooted
		// captive instance in production and a refused startup in Development, from the same line. The
		// question being asked is "is it registered", and that is the question this answers.
		var isService = _services.GetRequiredService<IServiceProviderIsService>();

		var cryptoShredConfigured = isService.IsService(typeof(SubjectFieldCryptor));
		var eventStoreEncryptionWired = isService.IsService(typeof(EventStoreEncryptionMarker));

		if (cryptoShredConfigured && !eventStoreEncryptionWired)
		{
			// Fail fast. A misconfigured PII-at-rest control must not boot: in this state [PersonalData]
			// event fields persist as plaintext and destroying a subject key erases nothing, so the host
			// would serve traffic while silently defeating crypto-shredding. Booting with a warning is a
			// documented limitation wearing a startup-validation badge. AddEventSourcingCryptoShredding()
			// is the one-line remedy, so no consumer is stranded by this throw.
			LogCryptoShredConfiguredButEventStoreUnencrypted();

			throw new InvalidOperationException(
				"GDPR crypto-shredding is configured but the event store is not wired for at-rest field "
				+ "encryption. [PersonalData] event fields would persist as plaintext and destroying a "
				+ "subject key would not erase them. Call AddEventSourcingCryptoShredding() to activate "
				+ "at-rest field encryption for the event store.");
		}

		if (!cryptoShredConfigured)
		{
			return;
		}

		// SNAPSHOTS. A snapshot is the aggregate's state and carries the personal data its events did. A
		// snapshot store registered after encryption was requested was never wrapped.
		var snapshotStorePresent =
			_services.GetService<IServiceProviderIsKeyedService>()?.IsKeyedService(typeof(ISnapshotStore), "default") ?? false;
		if (snapshotStorePresent && !isService.IsService(typeof(SnapshotEncryptionMarker)))
		{
			throw new InvalidOperationException(
				"GDPR crypto-shredding is configured but the snapshot store is not wired for at-rest encryption. "
				+ "A snapshot holds the aggregate's state, including the personal data its events carried, and "
				+ "would be stored in plaintext. Register the snapshot store BEFORE calling "
				+ "AddEventSourcingCryptoShredding(), or call AddSnapshotEncryption() after registering it.");
		}

		// REGISTERED EVENT TYPES. An event type whose [PersonalData] member cannot be encrypted -- no
		// [DataSubjectId] on the type, or a member that is not a writable string or byte[] -- would be
		// written with that member in the clear. The write refuses it; refusing here names it before the
		// host serves anything. Runs once, over the types the host registered.
		if (_services.GetService<Excalibur.Dispatch.IEventTypeRegistry>()?.RegisteredEventTypes is { } eventTypes)
		{
			var cryptor = _services.GetRequiredService<SubjectFieldCryptor>();
			foreach (var eventType in eventTypes)
			{
				try
				{
					cryptor.ThrowIfPersonalDataWouldBeStoredUnencrypted(eventType);
				}
				catch (Excalibur.Compliance.EncryptionException refusal)
				{
					throw new InvalidOperationException(
						"GDPR crypto-shredding is configured and a registered event type would be stored by the "
						+ "event store with personal data unencrypted. " + refusal.Message,
						refusal);
				}
			}
		}
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	[LoggerMessage(LogLevel.Critical,
		"GDPR crypto-shredding is configured but the event store is NOT wired for at-rest field encryption — "
		+ "[PersonalData] event fields will persist as plaintext and destroying a subject key will not erase them. "
		+ "Call AddEventSourcingCryptoShredding() to activate at-rest field encryption for the event store.")]
	private partial void LogCryptoShredConfiguredButEventStoreUnencrypted();
}
