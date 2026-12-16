// -----------------------------------------------------------------------
// <copyright file="DispatchDoesNotDependOnExcaliburTests.cs" company="Excalibur">
//     Licensed under the Excalibur License 1.1.
//     SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
// </copyright>
// -----------------------------------------------------------------------

using System.Xml.Linq;

using Shouldly;

using Xunit;

namespace Boundary.Tests.Architecture;

/// <summary>
/// The one-way dependency rule: Excalibur may depend on Dispatch; Dispatch may not depend on Excalibur.
/// </summary>
/// <remarks>
/// <para>
/// The existing package-reference tests check for specific third-party packages by name (Dapper, Npgsql).
/// Nothing asserted the direction itself, so an <c>Excalibur.*</c> ProjectReference added to a Dispatch
/// project would have inverted the architecture's central rule and broken no test.
/// </para>
/// <para>
/// This matters most for <c>Excalibur.Dispatch.Abstractions</c>, which holds the saga persistence contract
/// (<c>ISagaStore</c>, <c>ISagaStoreAdmin</c>, <c>SagaDurableSnapshot</c>). That placement is a deliberate
/// exception — a process manager is reached THROUGH the pipeline, so the dispatcher needs the lookup
/// contract before any handler runs — and the exception is only safe while the dependency direction holds.
/// These arms are what keep it safe rather than merely true today.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Architecture")]
public sealed class DispatchDoesNotDependOnExcaliburTests
{
    /// <summary>
    /// No project under <c>src/Dispatch</c> may carry a ProjectReference to an <c>Excalibur.*</c> project
    /// outside <c>src/Dispatch</c>.
    /// </summary>
    [Fact]
    public void NoDispatchProjectReferencesAnExcaliburProject()
    {
        var dispatchDir = Path.Combine(FindRepoRoot(), "src", "Dispatch");
        Directory.Exists(dispatchDir).ShouldBeTrue($"src/Dispatch must exist; looked in {dispatchDir}");

        var projects = Directory.GetFiles(dispatchDir, "*.csproj", SearchOption.AllDirectories);
        projects.Length.ShouldBeGreaterThan(10,
            "the scan must actually find the Dispatch projects; a near-empty list would pass vacuously");

        var violations = new List<string>();
        foreach (var project in projects)
        {
            foreach (var reference in ProjectReferencesOf(project))
            {
                // A reference that climbs out of src/Dispatch and into a sibling tree is the inversion.
                // Normalised so a '..\..\Excalibur\...' path is recognised whatever the separator.
                var normalised = reference.Replace('\\', '/');
                if (normalised.Contains("/Excalibur/", StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add($"{Path.GetFileName(project)} -> {reference}");
                }
            }
        }

        violations.ShouldBeEmpty(
            "Dispatch must not depend on Excalibur — Excalibur depends on Dispatch, never the reverse. "
            + "A saga or persistence contract that the pipeline needs belongs in Dispatch.Abstractions as a "
            + "documented exception, not behind a reference in this direction. Found: "
            + string.Join("; ", violations));
    }

    /// <summary>
    /// The scan can see ProjectReferences at all, proving the arm above is not vacuous.
    /// </summary>
    /// <remarks>
    /// Without this, a parser that returned nothing — a changed element name, a namespace default, a bad
    /// path — would make the arm above pass while examining no references whatsoever. It asserts the
    /// ALLOWED direction exists, which is the mirror of what the first arm forbids.
    /// </remarks>
    [Fact]
    public void TheScanSeesProjectReferences_AndExcaliburReferencesDispatch()
    {
        var root = FindRepoRoot();

        var dispatchProjects = Directory.GetFiles(
            Path.Combine(root, "src", "Dispatch"), "*.csproj", SearchOption.AllDirectories);
        var dispatchRefs = dispatchProjects.SelectMany(ProjectReferencesOf).ToList();
        dispatchRefs.ShouldNotBeEmpty(
            "CONTROL: Dispatch projects do reference each other, so a parser returning nothing is broken");

        // The allowed direction, asserted positively: Excalibur must actually be consuming Dispatch.
        var excaliburProjects = Directory.GetFiles(
            Path.Combine(root, "src", "Excalibur"), "*.csproj", SearchOption.AllDirectories);
        var towardDispatch = excaliburProjects
            .SelectMany(ProjectReferencesOf)
            .Count(r => r.Replace('\\', '/').Contains("/Dispatch/", StringComparison.OrdinalIgnoreCase));

        towardDispatch.ShouldBeGreaterThan(0,
            "CONTROL: Excalibur depends on Dispatch, so this direction must be populated. If it is zero, "
            + "the path matching is wrong and the forbidding arm proves nothing.");
    }

    private static IEnumerable<string> ProjectReferencesOf(string csprojPath) =>
        XDocument.Load(csprojPath)
            .Descendants()
            .Where(e => e.Name.LocalName == "ProjectReference")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Excalibur.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Excalibur.sln not found above the test output directory.");
    }
}
