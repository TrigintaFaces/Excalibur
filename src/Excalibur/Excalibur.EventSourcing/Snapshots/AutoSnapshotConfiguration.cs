// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Excalibur.EventSourcing.Snapshots;

/// <summary>Applies global snapshot configuration to every aggregate's named options.</summary>
internal sealed class AutoSnapshotConfiguration : IConfigureNamedOptions<AutoSnapshotOptions>, IDisposable
{
    private readonly IConfiguration _configuration;
    private readonly IDisposable _reload;

    internal AutoSnapshotConfiguration(IConfiguration configuration, IOptionsMonitorCache<AutoSnapshotOptions> cache)
    {
        _configuration = configuration;
        // Subscribe before binding. A global reload invalidates arbitrary aggregate names, which
        // the BCL's default-name change token alone cannot do. DI owns this subscription's lifetime.
        _reload = ChangeToken.OnChange(configuration.GetReloadToken, cache.Clear);
    }

    public void Configure(AutoSnapshotOptions options) => Configure(Options.DefaultName, options);

    public void Configure(string? name, AutoSnapshotOptions options) => _configuration.Bind(options);

    public void Dispose() => _reload.Dispose();
}
