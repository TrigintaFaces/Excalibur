// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace RepositoryChecks;

/// <summary>Distinguishes executable probes from test projects without exempting executable xUnit suites.</summary>
internal static class ConformanceProjectPurpose
{
    /// <summary>Requires evaluated evidence before omitting an executable's xUnit discovery obligation.</summary>
    /// <exception cref="InvalidOperationException">Evaluation does not agree with the selected SDK or compilation.</exception>
    internal static async Task<bool> IsNonTestExecutableAsync(MSBuildWorkspace workspace, Project project,
        Compilation compilation, string root, CancellationToken cancellationToken)
    {
        if (!CanBeNonTestExecutable(compilation))
        {
            return false;
        }

        // Framework is compile-only in our package references. Locator supplies this runtime
        // assembly from the SDK already selected and checked by SdkRegistration.
        var sdkDirectory = Path.GetDirectoryName(typeof(Microsoft.Build.Framework.ITask).Assembly.Location)
            ?? throw new InvalidOperationException("The registered MSBuild SDK directory is unavailable.");
        var dotnetRoot = Directory.GetParent(sdkDirectory)?.Parent?.FullName
            ?? throw new InvalidOperationException("The registered MSBuild SDK has no dotnet host.");
        var properties = await ReadPropertiesAsync(root, project.FilePath!, workspace.Properties,
            Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"), cancellationToken).ConfigureAwait(false);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetFullPath(Required(properties, "MSBuildToolsPath")), Path.GetFullPath(sdkDirectory), comparison))
        {
            throw new InvalidOperationException($"Project-purpose evaluation selected a different SDK: {project.FilePath}");
        }

        return IsNonTestExecutable(compilation, properties, workspace.Properties);
    }

    /// <summary>Retains every library and every compilation resolving an xUnit Fact definition.</summary>
    internal static bool CanBeNonTestExecutable(Compilation compilation) =>
        compilation.Options.OutputKind is OutputKind.ConsoleApplication or OutputKind.WindowsApplication &&
        compilation.Assembly.GetTypeByMetadataName("Xunit.FactAttribute") is null &&
        !compilation.SourceModule.ReferencedAssemblySymbols.Any(assembly => assembly.GetTypeByMetadataName("Xunit.FactAttribute") is not null);

    /// <summary>Requires explicit non-test purpose and agreement with the actual compilation.</summary>
    /// <exception cref="InvalidOperationException">Project-purpose or target-framework evidence is ambiguous.</exception>
    internal static bool IsNonTestExecutable(Compilation compilation, IReadOnlyDictionary<string, string> properties,
        IReadOnlyDictionary<string, string> globals)
    {
        if (!CanBeNonTestExecutable(compilation))
        {
            return false;
        }

        var outputType = Required(properties, "OutputType");
        var expectedOutput = compilation.Options.OutputKind == OutputKind.ConsoleApplication ? "Exe" : "WinExe";
        if (!string.Equals(outputType, expectedOutput, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Project-purpose output type {outputType} disagrees with compilation {compilation.AssemblyName}.");
        }

        // Roslyn can open an inner build of a multi-target project. Never infer its selected
        // framework from the first outer-build value or from an output-directory convention.
        var targetFramework = Required(properties, "TargetFramework");
        if (Required(properties, "TargetFrameworks").Length != 0 &&
            (!globals.TryGetValue("TargetFramework", out var selectedFramework) ||
             !string.Equals(selectedFramework, targetFramework, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("A multi-target executable requires an explicit matching TargetFramework global property.");
        }

        var compiledFrameworks = compilation.Assembly.GetAttributes()
            .Where(attribute => string.Equals(attribute.AttributeClass?.ToDisplayString(), "System.Runtime.Versioning.TargetFrameworkAttribute", StringComparison.Ordinal))
            .Select(attribute => attribute.ConstructorArguments.FirstOrDefault().Value as string).ToArray();
        if (targetFramework.Length == 0 || compiledFrameworks.Length != 1 || string.IsNullOrEmpty(compiledFrameworks[0]) ||
            !string.Equals(Required(properties, "TargetFrameworkMoniker"), compiledFrameworks[0], StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Project-purpose target framework disagrees with compilation {compilation.AssemblyName}.");
        }

        var isTestProject = Required(properties, "IsTestProject");
        if (isTestProject.Length == 0)
        {
            return false;
        }

        if (!bool.TryParse(isTestProject, out var testProject))
        {
            throw new InvalidOperationException($"Invalid evaluated IsTestProject value: {isTestProject}");
        }

        return !testProject;
    }

    /// <summary>Evaluates imported and conditional properties without executing targets, restoring, or building.</summary>
    /// <exception cref="InvalidOperationException">The evaluation fails or returns incomplete property evidence.</exception>
    internal static async Task<IReadOnlyDictionary<string, string>> ReadPropertiesAsync(string root, string projectPath,
        IReadOnlyDictionary<string, string> globals, string dotnetHost, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        using var process = Process.Start(CreateStartInfo(root, projectPath, globals, dotnetHost))
            ?? throw new InvalidOperationException("Could not evaluate project purpose.");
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
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Could not evaluate project purpose for {projectPath}: {await error.ConfigureAwait(false)}{await output.ConfigureAwait(false)}");
        }

        using var document = JsonDocument.Parse(await output.ConfigureAwait(false));
        return document.RootElement.GetProperty("Properties").EnumerateObject().ToDictionary(
            property => property.Name,
            property => property.Value.GetString() ?? throw new InvalidOperationException("A project-purpose property was not a string."),
            StringComparer.OrdinalIgnoreCase);
    }

    private static ProcessStartInfo CreateStartInfo(string root, string projectPath, IReadOnlyDictionary<string, string> globals, string dotnetHost)
    {
        var start = new ProcessStartInfo(dotnetHost)
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("msbuild");
        start.ArgumentList.Add(projectPath);
        start.ArgumentList.Add("-nologo");
        start.ArgumentList.Add("-getProperty:IsTestProject,OutputType,TargetFramework,TargetFrameworks,TargetFrameworkMoniker,MSBuildToolsPath");

        // Match Roslyn's .NET ProjectBuildManager defaults; caller globals override them,
        // exactly as MSBuildWorkspace does. No target is requested by this invocation.
        // Roslyn 5.3: 16f9bd284cd49604ac82998bfe778a8eb16d4347, ProjectBuildManager.cs:28-58.
        var evaluationGlobals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["DesignTimeBuild"] = bool.TrueString,
            ["NonExistentFile"] = "__NonExistentSubDir__\\__NonExistentFile__",
            ["BuildProjectReferences"] = bool.FalseString,
            ["BuildingProject"] = bool.FalseString,
            ["ProvideCommandLineArgs"] = bool.TrueString,
            ["SkipCompilerExecution"] = bool.TrueString,
            ["ContinueOnError"] = "ErrorAndContinue",
            ["ShouldUnsetParentConfigurationAndPlatform"] = bool.FalseString,
        };
        foreach (var pair in globals)
        {
            evaluationGlobals[pair.Key] = pair.Value;
        }

        foreach (var pair in evaluationGlobals)
        {
            start.ArgumentList.Add("-property:" + pair.Key + "=" + EscapeProperty(pair.Value));
        }

        return start;
    }

    private static string Required(IReadOnlyDictionary<string, string> properties, string name) =>
        properties.TryGetValue(name, out var value) ? value : throw new InvalidOperationException("Missing evaluated project-purpose property: " + name);

    private static string EscapeProperty(string value) => string.Concat(value.Select(character =>
        "%$@;,'()*?".Contains(character, StringComparison.Ordinal) ? "%" + ((int)character).ToString("X2", CultureInfo.InvariantCulture) : character.ToString()));
}
