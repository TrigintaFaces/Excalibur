// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.Security.Redis;

/// <summary>
/// Options for the Redis signature replay store.
/// </summary>
public sealed class RedisSignatureReplayStoreOptions
{
	/// <summary>
	/// Gets or sets the prefix of every key the store writes.
	/// </summary>
	/// <value>The key prefix. The default is <c>excalibur:signature-replay:</c>.</value>
	public string KeyPrefix { get; set; } = "excalibur:signature-replay:";
}

/// <summary>
/// Validates <see cref="RedisSignatureReplayStoreOptions"/> at startup.
/// </summary>
internal sealed class RedisSignatureReplayStoreOptionsValidator : IValidateOptions<RedisSignatureReplayStoreOptions>
{
	public ValidateOptionsResult Validate(string? name, RedisSignatureReplayStoreOptions options) =>
		string.IsNullOrWhiteSpace(options.KeyPrefix)
			? ValidateOptionsResult.Fail($"{nameof(RedisSignatureReplayStoreOptions.KeyPrefix)} must not be empty.")
			: ValidateOptionsResult.Success;
}
