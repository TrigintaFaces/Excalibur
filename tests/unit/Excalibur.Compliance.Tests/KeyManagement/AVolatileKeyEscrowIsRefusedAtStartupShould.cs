// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.KeyManagement;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Tests.KeyManagement;

/// <summary>
/// The default escrow keeps every escrowed key in process memory, so after a restart a consumer holding an
/// escrow receipt has nothing to recover. It must be refused at startup unless explicitly accepted.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AVolatileKeyEscrowIsRefusedAtStartupShould
{
	/// <summary>SAFETY. The bare default resolves the in-memory escrow and startup validation refuses it.</summary>
	[Fact]
	public void Refuse_the_in_memory_escrow_by_default()
	{
		using var provider = Build(services => services.AddKeyEscrow());

		var ex = Should.Throw<OptionsValidationException>(
			() => provider.GetRequiredService<IOptions<KeyEscrowBackupOptions>>().Value);

		ex.Message.ShouldContain(nameof(KeyEscrowBackupOptions.AllowVolatileEscrow));
	}

	/// <summary>LIVENESS. A development host that accepts the volatile escrow explicitly starts.</summary>
	[Fact]
	public void Admit_the_in_memory_escrow_when_explicitly_accepted()
	{
		using var provider = Build(services => services.AddKeyEscrow(o => o.AllowVolatileEscrow = true));

		_ = provider.GetRequiredService<IOptions<KeyEscrowBackupOptions>>().Value;
		provider.GetRequiredService<IKeyEscrowService>().ShouldBeOfType<KeyEscrowBackupService>();
	}

	/// <summary>LIVENESS. A host whose registered escrow is durable starts without opting in.</summary>
	[Fact]
	public void Admit_a_durable_escrow_without_an_opt_in()
	{
		var durable = A.Fake<IKeyEscrowService>();
		using var provider = Build(services =>
		{
			_ = services.AddSingleton(durable);
			_ = services.AddKeyEscrow();
		});

		_ = provider.GetRequiredService<IOptions<KeyEscrowBackupOptions>>().Value;
		provider.GetRequiredService<IKeyEscrowService>().ShouldBeSameAs(durable);
	}

	private static ServiceProvider Build(Action<IServiceCollection> configure)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(A.Fake<IEncryptionProvider>());
		configure(services);
		return services.BuildServiceProvider();
	}
}
