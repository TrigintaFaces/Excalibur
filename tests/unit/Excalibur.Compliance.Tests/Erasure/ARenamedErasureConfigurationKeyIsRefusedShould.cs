// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// Binds the refusal that replaces a silent configuration reversion: a host whose bound section still
/// carries a renamed erasure key does not start.
/// </summary>
/// <remarks>
/// <para>
/// <b>What this prevents is the quiet case, not a crash.</b> Configuration binding ignores a key no
/// property matches, so before this a deployment that set the old key started normally and ran with the
/// property's DEFAULT — the opposite of what its author wrote, with no binding error and no warning. The
/// operator said one thing and the system did another, which is the same class as every other defect on
/// this seam: the harm is that nothing reports it.
/// </para>
/// <para>
/// Both arms are required. The refusal alone is satisfied by a validator that refuses every host, which
/// would be safe and would stop every erasure deployment in existence from starting.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ARenamedErasureConfigurationKeyIsRefusedShould
{
	// ---------- SAFETY ----------

	/// <summary>
	/// A section carrying the old key refuses start-up rather than ignoring it.
	/// </summary>
	[Fact]
	public void Refuse_a_host_whose_section_still_carries_the_renamed_key()
	{
		using var provider = BuildHost(("EnableAutoDiscovery", "false"));

		var failure = Should.Throw<OptionsValidationException>(
			() => ResolveOptions(provider),
			"a key the binder ignores must not be read as absent: this host configured something and is "
			+ "silently getting the default instead.");

		// The message is asserted here too, not only in the arm below, because the host registers several
		// startup validators and OptionsValidationException alone does not say which one refused. An
		// earlier version of this arm checked the type only and passed off an unrelated wiring refusal.
		failure.Message.ShouldContain(
			"EnableAutoDiscovery",
			customMessage: "the refusal must be THIS validator's, not another gate's: asserting only the "
			+ "exception type cannot tell them apart.");
	}

	/// <summary>
	/// The refusal names the key that replaced it, so the remedy is in the message.
	/// </summary>
	/// <remarks>
	/// An operator reading this has set a key that no longer exists and has no way to discover the new
	/// name from the failure unless it is stated. A refusal that says only "invalid configuration" moves
	/// the silence from the behaviour into the diagnostic.
	/// </remarks>
	[Fact]
	public void Name_the_key_that_replaced_it()
	{
		using var provider = BuildHost(("EnableAutoDiscovery", "true"));

		var failure = Should.Throw<OptionsValidationException>(() => ResolveOptions(provider));

		failure.Message.ShouldContain(
			nameof(ErasureOptions.EnableDataInventoryLookup),
			customMessage: "the message must name the replacement key, which is the whole remedy.");
		failure.Message.ShouldContain(
			"EnableAutoDiscovery",
			customMessage: "the message must also name the offending key, so an operator can find it in "
			+ "their own configuration file.");
	}

	// ---------- LIVENESS ----------

	/// <summary>
	/// A section using the CURRENT key starts clean, and the value binds.
	/// </summary>
	/// <remarks>
	/// Without this arm the two above are satisfied by a validator that refuses everything. The bound
	/// value is asserted as well as the absence of a throw, because a validator that passed while the
	/// binding silently failed would be the original defect wearing the fix's name.
	/// </remarks>
	[Fact]
	public void Start_cleanly_when_the_section_uses_the_current_key()
	{
		using var provider = BuildHost(("EnableDataInventoryLookup", "false"));

		var options = ResolveOptions(provider);

		options.EnableDataInventoryLookup.ShouldBeFalse(
			"the current key must still bind; a refusal that also broke the supported spelling would stop "
			+ "every erasure host rather than the misconfigured ones.");
	}

	/// <summary>
	/// A section mentioning neither key starts clean on the default.
	/// </summary>
	[Fact]
	public void Start_cleanly_when_the_section_mentions_neither_key()
	{
		using var provider = BuildHost(("Execution:BatchSize", "25"));

		var options = ResolveOptions(provider);

		options.EnableDataInventoryLookup.ShouldBeTrue(
			"a host that never set the key is unaffected and keeps the documented default.");
	}

	private static ServiceProvider BuildHost(params (string Key, string Value)[] entries)
	{
		var configuration = new ConfigurationBuilder()
			.AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
			.Build();

		var services = new ServiceCollection();
		_ = services.AddGdprErasure(configuration);

		// Declared so the host is otherwise VALID, and the subject of these arms is the only thing that can
		// refuse it. Erasure refuses a host that registers no legal-hold service at all — correctly, since
		// erasure is irreversible — so without this the liveness arms fail for a reason unrelated to the
		// renamed key, and the safety arms pass for one.
		_ = services.AddNoLegalHolds();

		return services.BuildServiceProvider();
	}

	// Resolving the options is what runs the validators; ValidateOnStart runs them at host start, which
	// this test does not build, so the resolution is the equivalent trigger.
	private static ErasureOptions ResolveOptions(IServiceProvider provider) =>
		provider.GetRequiredService<IOptions<ErasureOptions>>().Value;
}
