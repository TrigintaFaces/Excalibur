// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.Security;

namespace Excalibur.Data.Tests.ElasticSearch.Documentation;

/// <summary>
/// The package README ships inside the package, so its examples are held to the compiler: every C# block in it is,
/// character for character, an example in <c>PackageReadmeExamples.cs</c>, which this project compiles against the
/// package source; and every JSON configuration block in it binds to the options type with unknown keys refused.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed partial class PackageReadmeShould
{
	[Fact]
	public void ShowOnlyCSharpThatIsCompiledAgainstTheSource()
	{
		var readme = Blocks(ReadmeText(), "csharp");
		var compiled = CompiledExamples();

		// A control: the examples file really holds examples, and the README really holds C# blocks.
		compiled.Count.ShouldBeGreaterThan(10);
		readme.Count.ShouldBeGreaterThan(10);

		for (var i = 0; i < readme.Count; i++)
		{
			compiled.ShouldContain(readme[i], $"README C# block {i + 1} is not one of the compiled examples:\n{readme[i]}");
		}

		// And nothing is compiled that the README no longer shows.
		foreach (var example in compiled)
		{
			readme.ShouldContain(example, $"a compiled example is not in the README:\n{example}");
		}
	}

	[Fact]
	public void ShowOnlyConfigurationThatBindsToTheOptions()
	{
		var bound = 0;
		foreach (var json in Blocks(ReadmeText(), "json"))
		{
			var configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
			var section = configuration.GetSection("ElasticSearch");
			if (!section.Exists())
			{
				continue;
			}

			// An unknown key throws here, so a setting the options do not have cannot be shown. The security
			// monitor's settings are a section of their own, bound to their own options type.
			var monitoring = section.GetSection("Security:Monitoring");
			if (monitoring.Exists())
			{
				_ = monitoring.Get<SecurityMonitoringOptions>(static binder => binder.ErrorOnUnknownConfiguration = true).ShouldNotBeNull();
				section.GetChildren().Select(static child => child.Key).ShouldBe(["Security"]);
				section.GetSection("Security").GetChildren().Select(static child => child.Key).ShouldBe(["Monitoring"]);
			}
			else
			{
				_ = section.Get<ElasticsearchConfigurationOptions>(static binder => binder.ErrorOnUnknownConfiguration = true).ShouldNotBeNull();
			}

			bound++;
		}

		bound.ShouldBeGreaterThan(5, "the README shows too few ElasticSearch configuration blocks for this arm to have checked them");
	}

	[Fact]
	public void RefuseAConfigurationKeyTheOptionsDoNotHave()
	{
		// The arm above can fail: this is the input that makes it.
		var configuration = new ConfigurationBuilder()
			.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes("""{"ElasticSearch":{"Connection":{"NoSuchSetting":"x"}}}""")))
			.Build();

		_ = Should.Throw<InvalidOperationException>(() =>
			configuration.GetSection("ElasticSearch").Get<ElasticsearchConfigurationOptions>(static binder => binder.ErrorOnUnknownConfiguration = true));
	}

	private static List<string> CompiledExamples()
	{
		var source = File.ReadAllText(Path.Combine(SourceDirectory(), "PackageReadmeExamples.cs")).ReplaceLineEndings("\n");
		return ExamplePattern().Matches(source).Select(static match => Dedent(match.Groups["body"].Value)).ToList();
	}

	private static List<string> Blocks(string markdown, string language) =>
		Regex.Matches(markdown, "```" + language + "\n(?<body>.*?)\n```", RegexOptions.Singleline)
			.Select(static match => Dedent(match.Groups["body"].Value))
			.ToList();

	private static string ReadmeText() =>
		File.ReadAllText(Path.Combine(SourceDirectory(), "..", "..", "..", "..", "..", "src", "Excalibur", "Excalibur.Data.ElasticSearch", "README.md"))
			.ReplaceLineEndings("\n");

	// Removes the indentation every line of a block shares, and trailing spaces, so an example reads the same in
	// the README and inside a method body.
	private static string Dedent(string block)
	{
		var lines = block.Split('\n').Select(static line => line.Replace("\t", "    ", StringComparison.Ordinal).TrimEnd()).ToList();
		var indent = lines.Where(static line => line.Length > 0).Select(static line => line.Length - line.TrimStart().Length).DefaultIfEmpty(0).Min();
		return string.Join('\n', lines.Select(line => line.Length >= indent ? line[indent..] : line)).Trim('\n');
	}

	private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

	[GeneratedRegex(@"// <example>\n(?<body>.*?)\n[ \t]*// </example>", RegexOptions.Singleline)]
	private static partial Regex ExamplePattern();
}
