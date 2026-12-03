// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;
using Excalibur.Dispatch.LeaderElection.DependencyInjection;
using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.LeaderElection.DependencyInjection;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Opts a leader election registration out of the on-by-default fencing-token auto-registration.
/// </summary>
/// <remarks>
/// Fencing is on by default: every built-in <c>Add{Store}LeaderElection()</c> / <c>Use{Store}()</c> entry
/// point auto-registers that store's arbitrated <see cref="IFencingTokenProvider"/>, because the failure
/// mode of an unfenced election is silent data corruption, not an exception a consumer would notice. Call
/// <see cref="WithoutFencingTokens(ILeaderElectionBuilder)"/> to run a specific election in non-fencing
/// mode instead.
/// </remarks>
public static class FencingOptOutServiceCollectionExtensions
{
	/// <summary>
	/// Suppresses the fencing-token provider that <c>Add{Store}LeaderElection()</c> / <c>Use{Store}()</c>
	/// would otherwise register by default, so <see cref="IFencingTokenProvider"/> resolves to
	/// <see langword="null"/> and the election runs in non-fencing mode.
	/// </summary>
	/// <param name="builder">The leader election builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <remarks>
	/// Order-independent within a single composition pass: the opt-out is checked lazily, the first time
	/// something resolves <see cref="IFencingTokenProvider"/> (always after the whole service collection
	/// has been configured), so this may be called before or after the store's <c>Use{Store}()</c> call.
	/// </remarks>
	public static ILeaderElectionBuilder WithoutFencingTokens(this ILeaderElectionBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		builder.Services.WithoutFencingTokens();

		return builder;
	}

	/// <inheritdoc cref="WithoutFencingTokens(ILeaderElectionBuilder)"/>
	/// <param name="services">The service collection.</param>
	public static IServiceCollection WithoutFencingTokens(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		services.TryAddSingleton<FencingOptOutMarker>();

		return services;
	}
}

/// <summary>
/// Marker whose mere registration signals that
/// <see cref="FencingOptOutServiceCollectionExtensions.WithoutFencingTokens(IServiceCollection)"/> was
/// called. Checked lazily by the fencing-token provider factory and by
/// <see cref="FencingTokenPrerequisiteValidator"/>, both of which run after the whole service collection
/// has been configured — so its presence is order-independent relative to when it was registered.
/// </summary>
internal sealed class FencingOptOutMarker;

/// <summary>Marks built-in elections that require a selected self-minting capability.</summary>
internal sealed class FencingIssuerRequiredMarker;

/// <summary>
/// Shared registration helper each store's leader election extension uses to auto-register its arbitrated
/// fencing-token provider by default, unless the consumer opted out.
/// </summary>
internal static class FencingTokenDefaultRegistration
{
	/// <summary>
	/// Registers <paramref name="createProvider"/> as the default <see cref="IFencingTokenProvider"/> for
	/// this host, plus the fencing middleware and startup prerequisite check — everything
	/// <c>WithFencingTokens()</c> wires today — unless the consumer opted out via
	/// <see cref="FencingOptOutServiceCollectionExtensions.WithoutFencingTokens(IServiceCollection)"/>.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="createProvider">
	/// Builds the store's concrete provider from the service provider. Not invoked at all when the
	/// consumer opted out — the factory returns <see langword="null"/> instead, so
	/// <c>GetService&lt;IFencingTokenProvider&gt;()</c> reports the provider absent rather than
	/// constructing one nobody asked for.
	/// </param>
	internal static void TryAddDefaultFencingTokenProvider(
		this IServiceCollection services,
		Func<IServiceProvider, IFencingTokenProvider> createProvider)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(createProvider);

		services.TryAddSingleton<IFencingTokenProvider>(sp =>
			sp.GetService<FencingOptOutMarker>() is not null ? null! : createProvider(sp));

		services.RegisterFencingSupportServices();
	}

	/// <summary>Registers a self-minting default while retaining the selected reader and lazy opt-out.</summary>
	internal static void TryAddDefaultFencingTokenIssuer(
		this IServiceCollection services,
		Func<IServiceProvider, IFencingTokenIssuer> createProvider)
	{
		ArgumentNullException.ThrowIfNull(createProvider);
		services.TryAddDefaultFencingTokenProvider(sp => createProvider(sp));
		services.TryAddSingleton<FencingIssuerRequiredMarker>();
		services.RegisterFencingIssuerProjection();
	}

	/// <summary>
	/// Selects the issuer a built-in election that mints inside its claim is handed: its own provider when that
	/// is the selected reader, <see langword="null"/> when fencing is off, and a refusal otherwise.
	/// </summary>
	/// <remarks>
	/// The election assigns the token in the claiming step only with its own provider. Any other issuer would be
	/// called after the claim, where a candidate that claims and stalls can mint after its successor and push the
	/// high-water mark past the real holder's token, so that composition is refused rather than honoured.
	/// </remarks>
	/// <typeparam name="TBuiltIn">The store's own claim-minting provider.</typeparam>
	/// <param name="services">The service provider.</param>
	/// <param name="store">The store name used in the refusal message.</param>
	/// <returns>The built-in provider, or <see langword="null"/> when no issuer is selected.</returns>
	/// <exception cref="InvalidOperationException">An independently registered issuer is selected.</exception>
	internal static IFencingTokenIssuer? SelectClaimMintingIssuer<TBuiltIn>(this IServiceProvider services, string store)
		where TBuiltIn : class, IFencingTokenIssuer
	{
		ArgumentNullException.ThrowIfNull(services);
		var reader = services.GetService<IFencingTokenProvider>();
		if (reader is TBuiltIn builtIn)
		{
			return builtIn;
		}

		return services.GetService<IFencingTokenIssuer>() is null
			? null
			: throw new InvalidOperationException(
				$"The {store} leader election found an independently registered IFencingTokenIssuer " +
				$"('{reader?.GetType().FullName}') as its fencing authority. The {store} election assigns the token " +
				"in the same atomic step as the claim only with its own provider; an independent issuer would be " +
				"minted after the claim, where token order can invert tenure order. Remove the independent " +
				"registration so the built-in provider is used, or call WithoutFencingTokens().");
	}

	/// <summary>Projects the selected reader's mint capability without taking ownership a second time.</summary>
	internal static void RegisterFencingIssuerProjection(this IServiceCollection services)
	{
		services.TryAddSingleton<IFencingTokenIssuer>(sp =>
		{
			var selected = sp.GetService<IFencingTokenProvider>();
			if (selected is null)
			{
				return null!;
			}

			return selected is IFencingTokenIssuer issuer
				? new SelectedIssuerView(issuer)
				: throw new InvalidOperationException(
					"The selected IFencingTokenProvider does not implement IFencingTokenIssuer. " +
					"Register a mint-capable provider for this election or explicitly call WithoutFencingTokens().");
		});
	}

	private sealed class SelectedIssuerView(IFencingTokenIssuer selected) : IFencingTokenIssuer
	{
		public ValueTask<long> IssueTokenAsync(string resourceId, CancellationToken cancellationToken) =>
			selected.IssueTokenAsync(resourceId, cancellationToken);

		public ValueTask<long?> GetTokenAsync(string resourceId, CancellationToken cancellationToken) =>
			selected.GetTokenAsync(resourceId, cancellationToken);

		public ValueTask<bool> ValidateTokenAsync(string resourceId, long token, CancellationToken cancellationToken) =>
			selected.ValidateTokenAsync(resourceId, token, cancellationToken);

		public ValueTask<bool> AdvanceTokenAsync(string resourceId, long floor, CancellationToken cancellationToken) =>
			selected.AdvanceTokenAsync(resourceId, floor, cancellationToken);
	}

	/// <summary>
	/// Registers the fencing middleware and the startup prerequisite validator. Shared by both the
	/// on-by-default auto-registration path and the explicit opt-in <c>WithFencingTokens()</c> path (for a
	/// consumer-supplied <see cref="ILeaderElection"/> that is not one of the built-in providers).
	/// </summary>
	internal static void RegisterFencingSupportServices(this IServiceCollection services)
	{
		services.TryAddSingleton<FencingTokenMiddleware>();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, FencingTokenPrerequisiteValidator>());
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IStartupPrerequisiteValidator, FencingTokenPrerequisiteValidator>());
	}
}
