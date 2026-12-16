// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using RepositoryChecks;

namespace Boundary.Tests;

[Trait("Category", "Unit")]
[Trait("Component", "Architecture")]
[Trait("Pattern", "Regression")]
public sealed class ConformanceProjectPurposeShould
{
    private const string Framework = ".NETCoreApp,Version=v10.0";
    private const string Source = """
        [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v10.0")]
        public sealed class Suite : Contracts.StoreConformanceTestKit {}
        public abstract class PrivateConformance {}
        public sealed class PrivateSuite : PrivateConformance {}
        public static class Program { public static void Main() {} }
        """;
    private static readonly MetadataReference CoreLibrary = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
    private static readonly CSharpCompilation Published = CSharpCompilation.Create("Published",
        [CSharpSyntaxTree.ParseText("namespace Contracts { public abstract class StoreConformanceTestKit { public virtual void Store_Reads() {} } }")],
        [CoreLibrary], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    [Theory]
    [InlineData("false", OutputKind.ConsoleApplication, true)]
    [InlineData("false", OutputKind.WindowsApplication, true)]
    [InlineData("true", OutputKind.ConsoleApplication, false)]
    [InlineData("", OutputKind.ConsoleApplication, false)]
    [InlineData("false", OutputKind.DynamicallyLinkedLibrary, false)]
    public void RequireExplicitNonTestExecutablePurpose(string isTestProject, OutputKind outputKind, bool expected)
    {
        var (compilation, published) = Compile(outputKind);
        var properties = Properties(isTestProject);
        properties["OutputType"] = outputKind == OutputKind.WindowsApplication ? "WinExe" : "Exe";
        var excluded = ConformanceProjectPurpose.IsNonTestExecutable(compilation, properties, new Dictionary<string, string>());
        excluded.ShouldBe(expected);
        var evidence = new ConformanceEvidence();
        evidence.Add(compilation, published, nonTestExecutable: excluded);
        if (!expected)
        {
            ConformanceArmWiring.Evaluate(evidence.ArmSuites).ShouldHaveSingleItem().ShouldContain("Store_Reads");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainExecutableXunitSuitesEvenWithFalsePurposeAndNoTestMethods(bool ambiguousFactDefinition)
    {
        const string fact = "namespace Xunit { public class FactAttribute : System.Attribute {} }";
        var first = CSharpCompilation.Create("FirstXunit", [CSharpSyntaxTree.ParseText(fact)], [CoreLibrary],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var (compilation, published) = Compile(OutputKind.ConsoleApplication);
        compilation = compilation.AddReferences(first.ToMetadataReference());
        if (ambiguousFactDefinition)
        {
            compilation = compilation.AddReferences(first.WithAssemblyName("SecondXunit").ToMetadataReference());
            compilation.GetTypeByMetadataName("Xunit.FactAttribute").ShouldBeNull("The control must exercise ambiguous compilation-wide lookup.");
        }

        compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        ConformanceProjectPurpose.IsNonTestExecutable(compilation, Properties("false"), new Dictionary<string, string>()).ShouldBeFalse();
        ConformanceArmWiring.Evaluate(ConformanceArmWiring.Analyze(compilation, published)).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("OutputType", "Library")]
    [InlineData("TargetFrameworkMoniker", ".NETCoreApp,Version=v9.0")]
    [InlineData("TargetFramework", "")]
    [InlineData("TargetFrameworks", "net9.0;net10.0")]
    [InlineData("IsTestProject", "not-a-boolean")]
    public void RefuseMismatchedOrAmbiguousEvaluation(string property, string value)
    {
        var (compilation, _) = Compile(OutputKind.ConsoleApplication);
        var properties = Properties("false");
        properties[property] = value;
        Should.Throw<InvalidOperationException>(() =>
            ConformanceProjectPurpose.IsNonTestExecutable(compilation, properties, new Dictionary<string, string>()));
    }

    [Fact]
    public void RefuseIncompletePropertyEvidence()
    {
        var (compilation, _) = Compile(OutputKind.ConsoleApplication);
        var properties = Properties("false");
        properties.Remove("IsTestProject");
        Should.Throw<InvalidOperationException>(() =>
            ConformanceProjectPurpose.IsNonTestExecutable(compilation, properties, new Dictionary<string, string>()));
    }

    [Fact]
    public void RequireTheActualExplicitInnerFramework()
    {
        var (compilation, _) = Compile(OutputKind.ConsoleApplication);
        var properties = Properties("false");
        properties["TargetFrameworks"] = "net9.0;net10.0";
        ConformanceProjectPurpose.IsNonTestExecutable(compilation, properties,
            new Dictionary<string, string> { ["TargetFramework"] = "net10.0" }).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => ConformanceProjectPurpose.IsNonTestExecutable(compilation, properties,
            new Dictionary<string, string> { ["TargetFramework"] = "net9.0" }));
    }

    [Fact]
    public void PreserveSourcesPrivateContractsAndPublishedDerivationsForExecutableProbes()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, Source);
            var (compilation, published) = Compile(OutputKind.ConsoleApplication, path);
            var normal = new ConformanceEvidence();
            var probe = new ConformanceEvidence();
            normal.Add(compilation, published).ShouldBe(1);
            probe.Add(compilation, published, nonTestExecutable: true).ShouldBe(1);
            probe.Sources.ShouldBe(normal.Sources);
            probe.SourcePaths.ShouldBe(normal.SourcePaths);
            probe.SourcePaths.ShouldHaveSingleItem();
            probe.Forks.ShouldBe(normal.Forks);
            probe.Forks.ShouldHaveSingleItem();
            probe.ConcreteTypes.ShouldBe(normal.ConcreteTypes);
            probe.PublishedDerivations.ShouldBe(normal.PublishedDerivations);
            probe.PublishedDerivations.ShouldBe(1);
            probe.PublishedKits.ShouldBe(normal.PublishedKits);
            probe.NonTestExecutableKits.ShouldHaveSingleItem().Identity.ShouldBe(normal.ArmSuites.Single().Identity);
            probe.ArmSuites.ShouldBeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("Release", "true")]
    [InlineData("Debug", "false")]
    public async Task HonorImportedConditionalPurposeAndWorkspaceGlobalsWithoutExecutingTargets(string configuration, string expected)
    {
        var directory = Directory.CreateTempSubdirectory("conformance-purpose-");
        try
        {
            var project = Path.Combine(directory.FullName, "Probe.proj");
            await File.WriteAllTextAsync(project, """
                <Project DefaultTargets="MustNotRun">
                  <Import Project="purpose.props" />
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <TargetFrameworkMoniker>.NETCoreApp,Version=v10.0</TargetFrameworkMoniker>
                  </PropertyGroup>
                  <Target Name="MustNotRun"><Error Text="Property evaluation must not execute targets." /></Target>
                </Project>
                """, TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "purpose.props"), """
                <Project>
                  <PropertyGroup>
                    <IsTestProject>false</IsTestProject>
                    <IsTestProject Condition="'$(Configuration)' == 'Release' and $([System.String]::Equals('$(DesignTimeBuild)', 'True')) and '$(PurposeWitness)' == 'semi;comma,value'">true</IsTestProject>
                  </PropertyGroup>
                </Project>
                """, TestContext.Current.CancellationToken);
            var globals = new Dictionary<string, string> { ["Configuration"] = configuration, ["PurposeWitness"] = "semi;comma,value" };
            var properties = await ConformanceProjectPurpose.ReadPropertiesAsync(TestHelpers.GetRepositoryRoot(), project,
                globals, "dotnet", TestContext.Current.CancellationToken);
            properties["IsTestProject"].ShouldBe(expected);
            var (compilation, _) = Compile(OutputKind.ConsoleApplication);
            ConformanceProjectPurpose.IsNonTestExecutable(compilation, properties, globals).ShouldBe(expected == "false");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RefuseFailedEvaluationInsteadOfTreatingItAsNonTestPurpose()
    {
        var directory = Directory.CreateTempSubdirectory("conformance-purpose-refusal-");
        try
        {
            var project = Path.Combine(directory.FullName, "Probe.proj");
            await File.WriteAllTextAsync(project, "<Project><Import Project=\"missing.props\" /></Project>", TestContext.Current.CancellationToken);
            await Should.ThrowAsync<InvalidOperationException>(() => ConformanceProjectPurpose.ReadPropertiesAsync(
                TestHelpers.GetRepositoryRoot(), project, new Dictionary<string, string>(), "dotnet", TestContext.Current.CancellationToken));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Dictionary<string, string> Properties(string isTestProject) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["IsTestProject"] = isTestProject,
        ["OutputType"] = "Exe",
        ["TargetFramework"] = "net10.0",
        ["TargetFrameworks"] = "",
        ["TargetFrameworkMoniker"] = Framework,
    };

    private static (CSharpCompilation Compilation, IAssemblySymbol Published) Compile(OutputKind outputKind, string path = "")
    {
        var reference = Published.ToMetadataReference();
        var compilation = CSharpCompilation.Create("PurposeProbe", [CSharpSyntaxTree.ParseText(Source, path: path)],
            [CoreLibrary, reference], new CSharpCompilationOptions(outputKind));
        compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        return (compilation, (IAssemblySymbol)compilation.GetAssemblyOrModuleSymbol(reference)!);
    }
}
