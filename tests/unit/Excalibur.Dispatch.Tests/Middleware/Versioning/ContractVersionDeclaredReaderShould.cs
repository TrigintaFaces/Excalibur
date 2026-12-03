// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Middleware.Versioning;
using Excalibur.Dispatch.Options.Middleware;

using Microsoft.Extensions.Logging.Abstractions;

using Tests.Shared.TestFakes;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Tests.Middleware.Versioning;

/// <summary>
/// A version reader declared on <see cref="ContractVersionCheckOptions" /> is the version source that needs no
/// reflection. These arms fix where it sits among the other sources and that declaring none changes nothing.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Middleware)]
public sealed class ContractVersionDeclaredReaderShould
{
	[Fact]
	public async Task SupplyTheVersionOfATypeNoOtherSourceCanAnswerFor()
	{
		var options = new ContractVersionCheckOptions().ReadVersionFrom<RevisionMessage>(static message => message.Revision);

		(await CheckedVersionAsync(options, new RevisionMessage())).ShouldBe("5");
	}

	[Fact]
	public async Task YieldToTheVersionHeader()
	{
		var options = new ContractVersionCheckOptions().ReadVersionFrom<RevisionMessage>(static message => message.Revision);
		var context = new FakeMessageContext { MessageId = "declared-reader" };
		context.SetItem("X-Message-Version", "8");

		(await CheckedVersionAsync(options, new RevisionMessage(), context)).ShouldBe("8");
	}

	[Fact]
	public async Task YieldToTheVersioningInterface()
	{
		var options = new ContractVersionCheckOptions().ReadVersionFrom<InterfaceMessage>(static _ => "5");

		(await CheckedVersionAsync(options, new InterfaceMessage())).ShouldBe("4");
	}

	[Fact]
	public async Task YieldToTheContractVersionAttribute()
	{
		var options = new ContractVersionCheckOptions().ReadVersionFrom<AttributedMessage>(static _ => "5");

		(await CheckedVersionAsync(options, new AttributedMessage())).ShouldBe("9");
	}

	[Fact]
	public async Task OutrankThePropertyLookup()
	{
		var options = new ContractVersionCheckOptions().ReadVersionFrom<PropertyMessage>(static _ => "5");

		(await CheckedVersionAsync(options, new PropertyMessage())).ShouldBe("5");
	}

	/// <summary> A reader that states no version must not hide a property the lookup can still see. </summary>
	[Fact]
	public async Task FallThroughToThePropertyLookupWhenItYieldsNoVersion()
	{
		var options = new ContractVersionCheckOptions().ReadVersionFrom<PropertyMessage>(static _ => null);

		(await CheckedVersionAsync(options, new PropertyMessage())).ShouldBe("2");
	}

	[Fact]
	public async Task ApplyOnlyToTheExactTypeItWasDeclaredFor()
	{
		var options = new ContractVersionCheckOptions().ReadVersionFrom<RevisionMessage>(static message => message.Revision);

		(await CheckedVersionAsync(options, new UnversionedMessage())).ShouldBeNull();
	}

	[Fact]
	public async Task BeReplacedByALaterDeclarationForTheSameType()
	{
		var options = new ContractVersionCheckOptions()
			.ReadVersionFrom<RevisionMessage>(static _ => "1")
			.ReadVersionFrom<RevisionMessage>(static _ => "6");

		(await CheckedVersionAsync(options, new RevisionMessage())).ShouldBe("6");
	}

	[Fact]
	public void RejectANullReader() =>
		Should.Throw<ArgumentNullException>(() => new ContractVersionCheckOptions().ReadVersionFrom<RevisionMessage>(null!));

	[Fact]
	public async Task LeaveThePropertyLookupUnchangedWhenNoReaderIsDeclared() =>
		(await CheckedVersionAsync(new ContractVersionCheckOptions(), new PropertyMessage())).ShouldBe("2");

	[Fact]
	public async Task LeaveAnUnversionedMessageUncheckedWhenNoReaderIsDeclared() =>
		(await CheckedVersionAsync(new ContractVersionCheckOptions(), new UnversionedMessage())).ShouldBeNull();

	/// <summary> Returns the version handed to the version service, or null when the service was never asked. </summary>
	private static async Task<string?> CheckedVersionAsync(
		ContractVersionCheckOptions options,
		IDispatchMessage message,
		FakeMessageContext? context = null)
	{
		string? observed = null;
		var versionService = A.Fake<IContractVersionService>();
		_ = A.CallTo(() => versionService.CheckCompatibilityAsync(
				A<string>._, A<string>._, A<string[]?>._, A<CancellationToken>._))
			.Invokes((string _, string version, string[]? _, CancellationToken _) => observed = version)
			.Returns(Task.FromResult(VersionCompatibilityResult.Compatible()));
		var middleware = new ContractVersionCheckMiddleware(
			MsOptions.Create(options),
			versionService,
			NullLoggerFactory.Instance.CreateLogger<ContractVersionCheckMiddleware>());
		var handled = false;

		_ = await middleware.InvokeAsync(
			message,
			context ?? new FakeMessageContext { MessageId = "declared-reader" },
			(_, _, _) =>
			{
				handled = true;
				return new ValueTask<IMessageResult>(Excalibur.Dispatch.MessageResult.Success());
			},
			CancellationToken.None);

		// Liveness: every arm here is a compatible or unversioned message, so the pipeline must continue.
		handled.ShouldBeTrue();
		return observed;
	}

	/// <summary> Carries its version under a name the property lookup does not look for. </summary>
	private sealed class RevisionMessage : IDispatchEvent
	{
		public string Revision => "5";
	}

	private sealed class PropertyMessage : IDispatchEvent
	{
		public string Version => "2";
	}

	private sealed class InterfaceMessage : IDispatchEvent, IVersionedMessage
	{
		public int Version => 4;

		public string MessageType => "interface-message";
	}

	[ContractVersion("9")]
	private sealed class AttributedMessage : IDispatchEvent;

	private sealed class UnversionedMessage : IDispatchEvent;
}
