// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Text.Json;

using Microsoft.Build.Locator;

namespace RepositoryChecks;

/// <summary>Loads the SDK selected by the repository's policy before workspace types are used.</summary>
internal static class SdkRegistration
{
    /// <summary>Registers MSBuild only after confirming the repository's SDK selection.</summary>
    /// <exception cref="InvalidOperationException">Required semantic inputs cannot be resolved.</exception>
    internal static async Task<string> RegisterAsync(string root, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "global.json"), cancellationToken).ConfigureAwait(false));
        if (string.IsNullOrWhiteSpace(document.RootElement.GetProperty("sdk").GetProperty("version").GetString()))
        {
            throw new InvalidOperationException("The repository must pin an SDK version.");
        }

        Directory.SetCurrentDirectory(root);
        var instance = MSBuildLocator.QueryVisualStudioInstances(new VisualStudioInstanceQueryOptions
        {
            DiscoveryTypes = DiscoveryType.DotNetSdk,
            WorkingDirectory = root,
        }).FirstOrDefault() ?? throw new InvalidOperationException("No .NET SDK MSBuild instance could be detected.");

        // Locator also enumerates fallback SDKs. Ask this installation's host to resolve
        // global.json independently, including rollForward, before registering any instance.
        var sdkDirectory = new DirectoryInfo(instance.MSBuildPath);
        var dotnetRoot = sdkDirectory.Parent?.Parent?.FullName
            ?? throw new InvalidOperationException($"Cannot locate the dotnet host for {instance.MSBuildPath}.");
        var selected = await ResolveSdkAsync(root, dotnetRoot, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(sdkDirectory.Name, selected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Selected SDK {instance.MSBuildPath} differs from the repository policy selection {selected}.");
        }

        MSBuildLocator.RegisterInstance(instance);
        return selected;
    }

    /// <summary>Resolves the repository policy with the candidate SDK installation's host.</summary>
    /// <exception cref="InvalidOperationException">The host cannot report an unambiguous SDK version.</exception>
    private static async Task<string> ResolveSdkAsync(string root, string dotnetRoot, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("--version");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not resolve the repository SDK.");

        // Keep the drains alive after cancellation so cleanup can reap the child first.
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(output, error).ConfigureAwait(false);
            throw;
        }

        await Task.WhenAll(output, error).ConfigureAwait(false);
        var selected = (await output.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(selected) || selected.IndexOfAny(['\r', '\n']) >= 0)
        {
            throw new InvalidOperationException($"Could not resolve the repository SDK: {await error.ConfigureAwait(false)}");
        }

        return selected;
    }
}
