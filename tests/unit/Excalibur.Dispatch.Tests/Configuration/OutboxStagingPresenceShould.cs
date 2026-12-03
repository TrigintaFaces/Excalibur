// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Middleware.Outbox;
using Excalibur.Dispatch.Outbox;

namespace Excalibur.Dispatch.Tests.Configuration;

/// <summary>
/// A host that registers an outbox store and a handler that writes through <see cref="IOutboxWriter"/>, but
/// seats no outbox staging stage, must refuse at startup rather than throw on the handler's first write.
/// A host whose outbox is written only by event-sourcing repositories has no such handler and must start.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class OutboxStagingPresenceShould
{
	[Fact]
	public void RefuseStartup_WhenAHandlerWritesToTheOutboxAndNoStagingStageIsSeated()
	{
		using var provider = Build(static _ => { }, registerWritingHandler: true);

		var ex = Should.Throw<InvalidOperationException>(() => RunValidators(provider));
		ex.Message.ShouldContain(nameof(WritingHandler));
		ex.Message.ShouldContain("UseOutbox()");
	}

	[Fact]
	public void Start_WhenTheOutboxIsWrittenOnlyOutsideHandlers()
	{
		using var provider = Build(static _ => { }, registerWritingHandler: false);

		Should.NotThrow(() => RunValidators(provider));
	}

	[Fact]
	public void Start_WhenAHandlerWritesToTheOutboxAndUseOutboxSeatedTheStage()
	{
		using var provider = Build(static b => b.UseOutbox(), registerWritingHandler: true);

		Should.NotThrow(() => RunValidators(provider));
	}

	[Fact]
	public void Start_WhenAHandlerWritesToTheOutboxAndANamedPipelineSeatsTheStage()
	{
		using var provider = Build(
			static b => b.ConfigurePipeline("outbox", static p => p.Use<OutboxStagingMiddleware>()),
			registerWritingHandler: true);

		Should.NotThrow(() => RunValidators(provider));
	}

	private static ServiceProvider Build(Action<IDispatchBuilder> configure, bool registerWritingHandler)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(configure);
		_ = services.AddSingleton(A.Fake<IOutboxStore>());
		if (registerWritingHandler)
		{
			_ = services.AddTransient<WritingHandler>();
		}

		return services.BuildServiceProvider();
	}

	private static void RunValidators(IServiceProvider provider)
	{
		foreach (var validator in provider.GetServices<IStartupPrerequisiteValidator>())
		{
			validator.Validate();
		}
	}

	private sealed class WritingHandler(IOutboxWriter writer)
	{
		public IOutboxWriter Writer { get; } = writer;
	}
}
