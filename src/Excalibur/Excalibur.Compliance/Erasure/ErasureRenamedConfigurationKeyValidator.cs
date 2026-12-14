// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Refuses start-up when a bound configuration section still carries a renamed erasure key, naming the
/// key that replaced it.
/// </summary>
/// <remarks>
/// <para>
/// <b>A renamed configuration key fails SILENTLY, which is why this exists.</b> Configuration binding
/// ignores a key no property matches, so a deployment that set the old key gets no binding error, no
/// warning, and the property's DEFAULT — which is the opposite of what its author configured. The
/// operator said one thing, the system does another, and nothing tells them. Refusing at start-up turns
/// that into a loud failure at the earliest point it can be decided.
/// </para>
/// <para>
/// <b>Scope: only a section this framework bound itself.</b> It is registered by the overload that takes
/// an <see cref="IConfiguration"/> section, because that is the only composition where the section is
/// known. A host that configures options in code cannot carry a stale key, so there is nothing to detect.
/// </para>
/// <para>
/// <b>This is a prerelease migration aid and is meant to be deleted.</b> It serves consumers upgrading
/// across the rename; once the API is frozen it can be removed with no consumer impact, because no
/// supported version will still be using the old key.
/// </para>
/// </remarks>
internal sealed class ErasureRenamedConfigurationKeyValidator : IValidateOptions<ErasureOptions>
{
	/// <summary>
	/// The renamed keys, as old-to-new pairs. The OLD name is a configuration key rather than a member, so
	/// it cannot be expressed with <c>nameof</c> and is written out deliberately.
	/// </summary>
	private static readonly (string Old, string New)[] RenamedKeys =
	[
		("EnableAutoDiscovery", nameof(ErasureOptions.EnableDataInventoryLookup)),
	];

	private readonly IConfiguration _section;

	/// <summary>
	/// Initializes a new instance of the <see cref="ErasureRenamedConfigurationKeyValidator"/> class.
	/// </summary>
	/// <param name="section">The configuration section bound to <see cref="ErasureOptions"/>.</param>
	public ErasureRenamedConfigurationKeyValidator(IConfiguration section)
	{
		ArgumentNullException.ThrowIfNull(section);
		_section = section;
	}

	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, ErasureOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		var failures = new List<string>();

		foreach (var (old, replacement) in RenamedKeys)
		{
			// Exists() is true only when the key is actually present in the bound section, so a host that
			// never set it is unaffected. One read per key, once, at start-up: nothing here is on a
			// message path.
			if (_section.GetSection(old).Exists())
			{
				failures.Add(
					$"The configuration key '{old}' was renamed to '{replacement}' and is no longer bound. "
					+ "It is being ignored, so this host is running with the default rather than the value "
					+ $"configured here. Rename the key to '{replacement}'; the behaviour is unchanged. "
					+ "Start-up is refused rather than continuing, because configuration that is silently "
					+ "ignored makes a deployment behave differently from how it reads.");
			}
		}

		return failures.Count > 0
			? ValidateOptionsResult.Fail(failures)
			: ValidateOptionsResult.Success;
	}
}
