// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Snapshots;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OptionsDefaults = Microsoft.Extensions.Options.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring automatic snapshot policies on <see cref="IEventSourcingBuilder"/>.
/// </summary>
public static class AutoSnapshotServiceCollectionExtensions
{
	/// <summary>
	/// Configures automatic snapshot creation with global default options.
	/// </summary>
	/// <param name="builder">The event sourcing builder.</param>
	/// <param name="configure">Action to configure snapshot thresholds.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <remarks>
	/// <para>
	/// Auto-snapshots are evaluated inline after <c>SaveAsync</c> succeeds.
	/// Snapshot creation is best-effort -- failure does not fail the save.
	/// </para>
	/// <para>
	/// Use <see cref="UseAutoSnapshots{TAggregate}(IEventSourcingBuilder, Action{AutoSnapshotOptions})"/> to override thresholds
	/// for specific aggregate types.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddEventSourcing(builder =&gt;
	/// {
	///     builder.UseAutoSnapshots(options =&gt;
	///     {
	///         options.EventCountThreshold = 100;
	///     });
	/// }));
	/// </code>
	/// </example>
	public static IEventSourcingBuilder UseAutoSnapshots(
		this IEventSourcingBuilder builder,
		Action<AutoSnapshotOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		builder.Services.ConfigureAll(configure);
		AddValidation(builder.Services, OptionsDefaults.DefaultName);

		return builder;
	}

	/// <summary>
	/// Configures automatic snapshot creation with global default options bound from an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="builder">The event sourcing builder.</param>
	/// <param name="configuration">The configuration section to bind <see cref="AutoSnapshotOptions"/> from.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <remarks>
	/// <para>
	/// This overload binds options from configuration (e.g., <c>appsettings.json</c>) instead of
	/// an imperative <see cref="Action{T}"/> delegate. Thresholds are validated on start.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddEventSourcing(builder =&gt;
	/// {
	///     builder.UseAutoSnapshots(configuration.GetSection("AutoSnapshot"));
	/// }));
	/// </code>
	/// </example>
	public static IEventSourcingBuilder UseAutoSnapshots(
		this IEventSourcingBuilder builder,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configuration);

		builder.Services.AddSingleton<IConfigureOptions<AutoSnapshotOptions>>(sp =>
            new AutoSnapshotConfiguration(configuration, sp.GetRequiredService<IOptionsMonitorCache<AutoSnapshotOptions>>()));
        builder.Services.AddSingleton<IOptionsChangeTokenSource<AutoSnapshotOptions>>(
            new ConfigurationChangeTokenSource<AutoSnapshotOptions>(OptionsDefaults.DefaultName, configuration));
        AddValidation(builder.Services, OptionsDefaults.DefaultName);

		return builder;
	}

	/// <summary>
	/// Configures automatic snapshot creation with per-aggregate-type overrides.
	/// </summary>
	/// <typeparam name="TAggregate">The aggregate type to configure specific thresholds for.</typeparam>
	/// <param name="builder">The event sourcing builder.</param>
	/// <param name="configure">Action to configure snapshot thresholds for this aggregate type.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <remarks>
	/// <para>
	/// Per-aggregate-type options are registered as named options using the aggregate type name.
	/// They take precedence over the global defaults configured via
	/// <see cref="UseAutoSnapshots(IEventSourcingBuilder, Action{AutoSnapshotOptions})"/>.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddEventSourcing(builder =&gt;
	/// {
	///     builder.UseAutoSnapshots(options =&gt;
	///     {
	///         options.EventCountThreshold = 100;  // Global default
	///     });
	///
	///     builder.UseAutoSnapshots&lt;OrderAggregate&gt;(options =&gt;
	///     {
	///         options.EventCountThreshold = 50;   // Orders snapshot more frequently
	///         options.TimeThreshold = TimeSpan.FromHours(1);
	///     });
	/// }));
	/// </code>
	/// </example>
#pragma warning disable RS0016 // Add public types and members to the declared API (constrained generic not representable in baseline)
	public static IEventSourcingBuilder UseAutoSnapshots<TAggregate>(
		this IEventSourcingBuilder builder,
		Action<AutoSnapshotOptions> configure)
		where TAggregate : class
#pragma warning restore RS0016
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		// Keyed by the declared stream name, which is what the repository looks the options up by. No
		// fallback to typeof(TAggregate).Name: that would silently key snapshot options under a CLR name
		// while the repository reads them under the declared name, so a renamed class would quietly stop
		// receiving its own configuration. An undeclared aggregate is refused here, loudly.
		var aggregateTypeName = RequireDeclaredStreamName<TAggregate>();
		builder.Services.PostConfigure(aggregateTypeName, configure);
        AddValidation(builder.Services, aggregateTypeName);

		return builder;
	}

	/// <summary>
	/// Configures automatic snapshot creation with per-aggregate-type overrides bound from an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <typeparam name="TAggregate">The aggregate type to configure specific thresholds for.</typeparam>
	/// <param name="builder">The event sourcing builder.</param>
	/// <param name="configuration">The configuration section to bind <see cref="AutoSnapshotOptions"/> from.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <remarks>
	/// <para>
	/// Per-aggregate-type options are registered as named options using the aggregate type name.
	/// They take precedence over the global defaults configured via
	/// <see cref="UseAutoSnapshots(IEventSourcingBuilder, Action{AutoSnapshotOptions})"/>.
	/// </para>
	/// </remarks>
#pragma warning disable RS0016 // Add public types and members to the declared API (constrained generic not representable in baseline)
	public static IEventSourcingBuilder UseAutoSnapshots<TAggregate>(
		this IEventSourcingBuilder builder,
		IConfiguration configuration)
		where TAggregate : class
#pragma warning restore RS0016
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configuration);

		// Keyed by the declared stream name, for the reason given on the sibling overload above.
		var aggregateTypeName = RequireDeclaredStreamName<TAggregate>();
		builder.Services.PostConfigure<AutoSnapshotOptions>(aggregateTypeName, options => configuration.Bind(options));
        builder.Services.AddSingleton<IOptionsChangeTokenSource<AutoSnapshotOptions>>(
            new ConfigurationChangeTokenSource<AutoSnapshotOptions>(aggregateTypeName, configuration));
        AddValidation(builder.Services, aggregateTypeName);

		return builder;
	}

    /// <summary>
    /// Returns the stream name <typeparamref name="TAggregate"/> declares, and refuses when it declares none.
    /// </summary>
    /// <typeparam name="TAggregate">The aggregate type.</typeparam>
    /// <returns>The declared stream name.</returns>
    /// <exception cref="InvalidOperationException">The aggregate declares no stream name.</exception>
    /// <remarks>
    /// Snapshot options are keyed by the stream name because that is what the repository looks them up by.
    /// The previous code fell back to <c>typeof(TAggregate).Name</c>, which is a silent miss rather than a
    /// default: the options would be registered under the CLR name while the repository read them under the
    /// declared name, so an aggregate would quietly run with default snapshot settings and nothing would
    /// report it. Registration already refuses an undeclared aggregate, so this path is unreachable through
    /// the supported route — it is kept loud so it stays unreachable.
    /// </remarks>
    private static string RequireDeclaredStreamName<TAggregate>() =>
        StreamNameAttribute.GetDeclaredName(typeof(TAggregate))
        ?? throw new InvalidOperationException(
            $"Aggregate type '{typeof(TAggregate)}' declares no stream name, so its auto-snapshot options "
            + "cannot be keyed. Add [StreamName(\"...\")] to "
            + $"'{typeof(TAggregate).Name}'. The name is what the repository looks these options up by, so "
            + "there is no safe default: keying them under the CLR type name would leave the aggregate "
            + "running on snapshot defaults with nothing reporting it.");

    private static void AddValidation(IServiceCollection services, string name)
    {
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<AutoSnapshotOptions>, AutoSnapshotOptionsValidator>());
        services.AddOptions<AutoSnapshotOptions>(name).ValidateOnStart();

        // Every UseAutoSnapshots overload passes through here, and auto-snapshots write nothing
        // without a manager.
        EventSourcingBuilderExtensions.TryAddDefaultSnapshotManager(services);
    }
}
