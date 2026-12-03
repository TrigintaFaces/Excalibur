// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Configuration;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Resolves a transport's broker address from a NAMED connection string in <see cref="IConfiguration"/>.
/// </summary>
/// <remarks>
/// <para>
/// Internal by design. This is framework plumbing shared between the transport packages through friend
/// access, not a contract a consumer calls; a consumer reaches it by setting a connection name on the
/// transport they are configuring.
/// </para>
/// <para>
/// A host that provisions its broker as an orchestrated resource injects that broker's address into the
/// consuming process as a connection string under the resource's name — on .NET Aspire, an app host that adds
/// a broker resource and references a project writes <c>ConnectionStrings__{name}</c> into it. A transport that
/// never reads that section cannot see it, so the consumer has to copy the value across by hand and the
/// reference they declared does nothing.
/// </para>
/// <para>
/// This type is the one place that resolution happens, so every transport that supports a connection name
/// fails the same way with the same message when the name is absent. It runs once per transport at startup,
/// never on a dispatch, so it costs nothing per message.
/// </para>
/// <para>
/// Resolution reads the configuration directly and binds nothing by reflection: a consumer orchestrating with
/// an app host is disproportionately likely to publish trimmed or Native AOT, where a reflective
/// configuration bind is not safe.
/// </para>
/// </remarks>
internal static class TransportConnectionString
{
	/// <summary>
	/// Resolves the connection string registered under <paramref name="name"/>.
	/// </summary>
	/// <param name="configuration">The configuration to read the <c>ConnectionStrings</c> section from.</param>
	/// <param name="name">The connection name, as the orchestrator or configuration declares it.</param>
	/// <param name="transport">
	/// The transport requesting it, named in the exception so a consumer with several transports knows which
	/// one is unsatisfied.
	/// </param>
	/// <returns>The resolved connection string, which is never empty or whitespace.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="configuration"/> is <see langword="null"/>.
	/// </exception>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="name"/> or <paramref name="transport"/> is empty or whitespace.
	/// </exception>
	/// <exception cref="InvalidOperationException">
	/// Thrown when no connection string is registered under <paramref name="name"/>, or when the registered
	/// value is empty or whitespace. A transport configured to take its address from a name it cannot resolve
	/// is refused at startup rather than left to fail on first use with a default address, because a transport
	/// silently pointed at a default is the shape that looks like it is working.
	/// </exception>
	internal static string Require(IConfiguration configuration, string name, string transport)
	{
		ArgumentNullException.ThrowIfNull(configuration);
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentException.ThrowIfNullOrWhiteSpace(transport);

		var resolved = configuration.GetConnectionString(name);

		// An EMPTY registered value is refused as well as an absent one. An orchestrator that declared the
		// resource but produced no address is not a configured transport, and treating empty as present would
		// hand the provider a blank address to fail on later, away from the cause.
		return string.IsNullOrWhiteSpace(resolved)
			? throw new InvalidOperationException(
				$"The {transport} transport is configured to take its address from the connection name '{name}', "
				+ $"but no non-empty connection string is registered under that name. Add it to the "
				+ $"ConnectionStrings section, or have your orchestrator provision the broker resource and "
				+ $"reference this project so the address is injected as ConnectionStrings__{name}.")
			: resolved;
	}
}
