// -----------------------------------------------------------------------
// <copyright file="DispatchCoreDoesNotDependOnCloudEventsSdkTests.cs" company="Excalibur">
//     Licensed under the Excalibur License 1.1.
//     SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
// </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Shouldly;

using Xunit;

namespace Boundary.Tests.Architecture;

/// <summary>
/// The CloudEvents encoding lives in its own package. The core messaging package must not reference the
/// CloudEvents SDK, name it on its public surface, or name it in its source.
/// </summary>
/// <remarks>
/// <para>
/// The reason is not the SDK's deployed size on its own. The core serializer's default resolver chain used
/// to compose a source-generated CloudEvents <c>JsonSerializerContext</c>, and a source-generated context
/// roots every type it covers — so the trimmer could not drop the SDK assemblies even for a consumer who
/// uses this package only as an in-process mediator and never mentions a CloudEvent. That consumer paid
/// the deployed size and the first-use metadata build, and the first-use build is startup cost, which a
/// serverless or edge instance pays on every scale-out.
/// </para>
/// <para>
/// CloudEvents remains a first-class capability; it is simply delivered as a separate package the
/// transports depend on, which is the shape the platform itself ships for an optional provider. Without
/// these arms the dependency is re-permitted the day someone adds the reference back, because nothing
/// else in the tree would notice.
/// </para>
/// <para>
/// Each arm carries a positive control drawn from a package this separation does NOT touch — a transport
/// or the transport abstractions — so a detector that has stopped matching anything cannot report a pass.
/// A control returning zero fails the arm.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Architecture")]
public sealed class DispatchCoreDoesNotDependOnCloudEventsSdkTests
{
    /// <summary>The SDK's package and namespace root. Never the bare token <c>CloudNative</c>.</summary>
    /// <remarks>
    /// <c>Excalibur.Data.CloudNative</c> is this framework's own unrelated namespace and contributes
    /// several hundred matches to the bare token, so a scan keyed on it measures the wrong population.
    /// </remarks>
    private const string SdkToken = "CloudNative.CloudEvents";

    private static readonly string RepoRoot = TestHelpers.GetRepositoryRoot();

    private static string CoreProjectDirectory => Path.Combine(RepoRoot, "src", "Dispatch", "Excalibur.Dispatch");

    private static string CoreProjectFile => Path.Combine(CoreProjectDirectory, "Excalibur.Dispatch.csproj");

    [Fact]
    public void TheCoreProjectDeclaresNoCloudEventsSdkPackageReference()
    {
        File.Exists(CoreProjectFile).ShouldBeTrue($"the core project file must resolve: {CoreProjectFile}");

        // Control: a transport that offers UseCloudEvents() still declares the SDK, so the detector is
        // provably able to find a reference when one is there. This control lives outside the package
        // under test and cannot be removed by the separation these arms protect.
        var control = Path.Combine(
            RepoRoot, "src", "Dispatch", "Excalibur.Dispatch.Transport.Kafka", "Excalibur.Dispatch.Transport.Kafka.csproj");
        File.Exists(control).ShouldBeTrue($"the control project file must resolve: {control}");
        PackageReferenceLines(control).ShouldNotBeEmpty(
            "POSITIVE CONTROL FAILED: no CloudEvents SDK PackageReference found in the Kafka transport, so "
            + "this arm's detector has stopped matching and its pass means nothing.");

        PackageReferenceLines(CoreProjectFile).ShouldBeEmpty(
            "Excalibur.Dispatch must not reference the CloudEvents SDK. The encoding belongs in "
            + "Excalibur.Dispatch.CloudEvents, which the transports that offer UseCloudEvents() depend on. "
            + "A reference here is carried by every consumer of the core package, including a mediator-only "
            + "one, and cannot be trimmed away once the default serializer names its types.");
    }

    [Fact]
    public void TheCorePublicApiBaselineNamesNoCloudEventsSdkType()
    {
        // Control: the transport abstractions still name SDK types on their declared surface, so the
        // detector is provably able to find one. (That surface is a separate, tracked concern; this arm
        // is about the core package only, and uses it strictly as the control.)
        var control = Path.Combine(
            RepoRoot, "src", "Dispatch", "Excalibur.Dispatch.Transport.Abstractions");
        DeclaredApiLinesNamingSdk(control).ShouldNotBeEmpty(
            "POSITIVE CONTROL FAILED: no declared public-API entry naming the CloudEvents SDK was found in "
            + "the transport abstractions, so this arm's detector has stopped matching.");

        DeclaredApiLinesNamingSdk(CoreProjectDirectory).ShouldBeEmpty(
            "Excalibur.Dispatch must declare no public API naming a CloudEvents SDK type. A consumer of the "
            + "core package should not see a third-party object model on its surface.");
    }

    [Fact]
    public void TheCoreSourceNamesNoCloudEventsSdkType()
    {
        // Control: the transport abstractions' source names the SDK, so the detector is provably able to
        // find it in C# source.
        SourceFilesNamingSdk(Path.Combine(RepoRoot, "src", "Dispatch", "Excalibur.Dispatch.Transport.Abstractions"))
            .ShouldNotBeEmpty(
                "POSITIVE CONTROL FAILED: no C# source naming the CloudEvents SDK was found in the transport "
                + "abstractions, so this arm's detector has stopped matching.");

        SourceFilesNamingSdk(CoreProjectDirectory).ShouldBeEmpty(
            "No C# source in Excalibur.Dispatch may name a CloudEvents SDK type. Even one reference "
            + "reintroduces the PackageReference this separation removed.");
    }

    private static IReadOnlyList<string> PackageReferenceLines(string projectFile) =>
        File.ReadAllLines(projectFile)
            .Where(line => !line.TrimStart().StartsWith("<!--", StringComparison.Ordinal))
            .Where(line => line.Contains("PackageReference", StringComparison.Ordinal)
                && line.Contains(SdkToken, StringComparison.Ordinal))
            .Select(line => line.Trim())
            .ToArray();

    private static IReadOnlyList<string> DeclaredApiLinesNamingSdk(string projectDirectory)
    {
        var baselines = Directory.GetFiles(projectDirectory, "PublicAPI.*.txt", SearchOption.TopDirectoryOnly);
        baselines.ShouldNotBeEmpty($"a public API baseline pair must exist under {projectDirectory}");

        return baselines
            .SelectMany(File.ReadAllLines)
            // A *REMOVED* entry records that the package NO LONGER declares the member. It is the record
            // of this very separation, so counting it as a declaration would make the arm unpassable.
            .Where(line => !line.StartsWith("*REMOVED*", StringComparison.Ordinal))
            .Where(line => line.Contains(SdkToken, StringComparison.Ordinal))
            .ToArray();
    }

    private static IReadOnlyList<string> SourceFilesNamingSdk(string projectDirectory) =>
        Directory.GetFiles(projectDirectory, "*.cs", SearchOption.AllDirectories)
            // obj/ holds generated files from previous builds, including any still naming the SDK.
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains(SdkToken, StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(RepoRoot, path))
            .ToArray();
}
