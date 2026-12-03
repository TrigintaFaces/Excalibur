// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Options.Configuration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Options.Delivery;

/// <summary>
/// Validates, at startup, that when <see cref="ExactlyOnceOptions.RequireTransactionalExactlyOnce"/> is set the
/// registered inbox store can process and mark a message inside a single transaction
/// over EITHER seam -- the relational <see cref="ITransactionalInboxStore"/> or the document-store
/// <see cref="IScopedTransactionalInboxStore"/> -- so a request for transactional exactly-once cannot
/// silently run under the weaker at-least-once boundary. The union is deliberate: a document store serves
/// the guarantee through the scoped seam alone, and testing only the relational interface would reject a
/// configuration that does honour exactly-once.
/// </summary>
/// <remarks>
/// Probes the EFFECTIVE capability via <see cref="IInboxStoreCapabilities.SupportsTransactional"/> so a decorator
/// that statically declares <see cref="ITransactionalInboxStore"/> but wraps a non-transactional inner is
/// rejected at startup rather than throwing <see cref="NotSupportedException"/> at first use. Registered with
/// <c>ValidateOnStart()</c>, this makes the silent-degrade of an explicit exactly-once request structurally
/// inexpressible.
/// </remarks>
internal sealed class TransactionalExactlyOnceCapabilityValidator : IValidateOptions<ExactlyOnceOptions>
{
	private readonly IInboxStore? _inboxStore;
	private readonly IServiceProvider? _services;

	/// <summary>
	/// Initializes a new instance of the <see cref="TransactionalExactlyOnceCapabilityValidator"/> class.
	/// </summary>
	/// <param name="inboxStore">The registered default inbox store.</param>
	/// <param name="services">The container, read for whether the inbox middleware is in the pipeline.</param>
	public TransactionalExactlyOnceCapabilityValidator(
		[FromKeyedServices("default")] IInboxStore? inboxStore = null,
		IServiceProvider? services = null)
	{
		_inboxStore = inboxStore;
		_services = services;
	}

	/// <inheritdoc/>
	public ValidateOptionsResult Validate(string? name, ExactlyOnceOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		// Absent only where delivery was configured without a store type; the container then passes the default.
		if (_inboxStore is null)
		{
			return ValidateOptionsResult.Fail(DefaultStorePrerequisite.MissingInboxStore);
		}

		if (!options.RequireTransactionalExactlyOnce)
		{
			return ValidateOptionsResult.Success;
		}

		// The scoped seam, and only it: that is the one the inbox middleware takes its atomic path on. A store
		// offering just the other transactional seam is run through claim-then-mark, where a crash between the
		// handler's commit and the mark runs the handler again.
		var supportsTransactional = _inboxStore is IInboxStoreCapabilities capabilities
			? capabilities.SupportsScopedTransactional
			: _inboxStore is IScopedTransactionalInboxStore;

		if (supportsTransactional)
		{
			// The store can; the inbox middleware is the only thing that asks it to. Without it in the pipeline
			// and enabled, nothing is deduplicated and the host would start reporting a guarantee it does not run.
			return InboxIsInThePipeline()
				? ValidateOptionsResult.Success
				: ValidateOptionsResult.Fail(
					"AddExactlyOnceMessaging was configured with RequireTransactionalExactlyOnce=true, but the inbox " +
					"is not in the dispatch pipeline, so no message would be deduplicated. Add it with " +
					"AddDispatch(dispatch => dispatch.UseInbox()), or clear RequireTransactionalExactlyOnce.");
		}

		return ValidateOptionsResult.Fail(
			$"AddExactlyOnceMessaging was configured with RequireTransactionalExactlyOnce=true, but the registered " +
			$"inbox store '{_inboxStore.GetType().FullName}' does not offer '{nameof(IScopedTransactionalInboxStore)}', " +
			"the seam the inbox middleware commits the handler and the processed-mark through. " +
			"Transactional exactly-once requires the handler and the processed-mark to commit in a single " +
			"transaction; without it the pipeline would silently degrade to at-least-once. Register a " +
			"transaction-capable inbox store (for example SqlServer or Postgres), or clear " +
			"RequireTransactionalExactlyOnce to accept the documented at-least-once-with-deduplication boundary.");
	}

	// Fails open where the container cannot say what it holds: a refusal has to be about a host that is wrong,
	// not about a container this code cannot inspect.
	private bool InboxIsInThePipeline() =>
		_services?.GetService<IServiceProviderIsService>() is not { } registered
		|| (registered.IsService(typeof(InboxMiddleware))
			&& _services.GetService<IOptions<InboxConfigurationOptions>>()?.Value.Enabled == true);
}
