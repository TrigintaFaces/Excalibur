// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Shouldly;

namespace Boundary.Tests;

/// <summary>
/// Compiles every published C# documentation example against the real framework assemblies and fails
/// on an example that names a member no Excalibur type has.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS EXISTS. Five successive grep-shaped scans reported the documentation "clean", and a human
/// reading the site then found a handler on its landing page that could not compile, followed by a
/// phantom <c>AddHandlers</c> call, followed by nine phantom streaming registrations. Every one of
/// those was invisible to a token scan for a structural reason: a scan compares NAMES, so it cannot
/// see a wrong argument count, a wrong return type, an interface implemented with the wrong
/// signature, or a member that exists on some unrelated type and therefore "resolves". Only a
/// compiler decides whether an example compiles.
/// </para>
/// <para>
/// WHAT IT PROVES. For each example, every member access on an Excalibur type binds to a real member
/// with a compatible signature. That is the defect class the scans kept missing.
/// </para>
/// <para>
/// WHAT IT DELIBERATELY DOES NOT PROVE, and these are scope statements rather than apologies:
/// </para>
/// <list type="bullet">
/// <item><description>
/// It does not prove an example is CORRECT. A compiling example can still teach a dangerous path —
/// <c>PublishedDocumentationSnippets</c> records exactly that case, where the dangerous custom-profile
/// sample compiled as readily as its replacement. Compilation cannot discriminate between them.
/// </description></item>
/// <item><description>
/// It does not check that an example declares the <c>using</c> directives a consumer would need,
/// because it INJECTS a wide using set so that framework types resolve at all. Without that, an
/// example omitting an import fails with "type not found" and the member check below is never
/// reached. The missing-using defect is covered for the pipeline snippet by
/// <c>PublishedDocumentationSnippets</c>, and is NOT covered in general.
/// </description></item>
/// <item><description>
/// It does not report unresolved TYPES (<c>CS0246</c>). Documentation examples legitimately name
/// domain types they never declare — <c>CsvDocument</c>, <c>OrderCreatedEvent</c> — and treating
/// those as defects would bury the real findings. The consequence is that a phantom TYPE is still
/// invisible here; <c>doc-phantom-scan.py</c> is the instrument for that, with its own blind spots.
/// </description></item>
/// <item><description>
/// It cannot see reachability. A member that exists but sits on a path no consumer can take binds
/// happily.
/// </description></item>
/// </list>
/// <para>
/// THE OPT-OUT IS THE EXISTING CONVENTION. A fence marked <c>```csharp ignore</c> is skipped. That
/// marker was already used 108 times across the documentation and, before this file, was read by
/// nothing — it expressed an intent no instrument honoured. Migration "before" blocks, deliberate
/// counter-examples and foreign-API illustrations belong behind it.
/// </para>
/// </remarks>
public sealed class PublishedDocExamplesBindToTheRealSurfaceShould
{
    /// <summary>Roots searched for published examples. <c>docs-site/src</c> is included because the
    /// documentation site's landing page keeps its C# in a TypeScript template literal, which is
    /// precisely where the non-compiling handler hid from every markdown-only scan.</summary>
    private static readonly string[] DocRoots =
    [
        Path.Combine("docs-site", "docs"),
        Path.Combine("docs-site", "src"),
        "docs",
        "samples",

        // src/**/*.md IS SHIPPED. Every package README is packed into its .nupkg and is the first
        // thing a consumer reads on nuget.org, so an example here reaches them more directly than
        // the docs site does. 251 such files carried 412 C# fences that this checker did not read
        // until they were added, which made the earlier "the docs are measured" claim narrower than
        // it sounded. `templates` is scaffolding a consumer starts a project from, same argument.
        "src",
        "templates",
    ];

    /// <summary>
    /// Markdown at the repository root — README, CONTRIBUTING and siblings. These are shipped or
    /// are the first thing a contributor reads, and they are not under any DocRoot, so they are
    /// collected separately rather than by walking the root (which would descend into everything).
    /// </summary>
    private static readonly string[] RootDocs =
    [
        "README.md",
        "CONTRIBUTING.md",
        "SECURITY.md",
        "SUPPORT.md",
        "THIRD-PARTY-NOTICES.md",
    ];

    private static readonly string[] SkipDirectories = ["node_modules", "obj", "bin", ".docusaurus", "build"];

    /// <summary>A fenced C# example. <c>ignore</c> is the existing opt-out and is honoured.</summary>
    private static readonly Regex Fence = new(
        @"^```csharp(?<info>[^\n]*)\n(?<code>.*?)^```",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>C# inside a TypeScript template literal or JSDoc block.</summary>
    private static readonly Regex TsLiteral = new(@"`(?<code>[^`]{80,})`", RegexOptions.Compiled);

    /// <summary>
    /// The diagnostics that mean "this example names something the surface does not have, or names it
    /// wrongly". Every one is a member- or signature-resolution failure: a missing type is excluded on
    /// purpose, see the remarks.
    /// </summary>
    private static readonly ImmutableHashSet<string> MemberResolutionFailures = ImmutableHashSet.Create(
        "CS1061", // no such member, and no extension method of that name
        "CS0117", // type does not contain the named member
        "CS7036", // no argument given for a required parameter
        "CS1501", // no overload takes that many arguments
        "CS1503", // argument type mismatch
        "CS1929", // extension method exists but the receiver type does not match
        "CS0535", // does not implement an interface member
        "CS0738", // implements it with the wrong return type
        "CS0407"  // wrong return type on a method group
    );

    private static readonly string[] BclUsings =
    [
        "System",
        "System.Collections.Generic",
        "System.Collections.Immutable",
        "System.IO",
        "System.Linq",
        "System.Net.Http",
        "System.Text",
        "System.Text.Json",
        "System.Text.Json.Serialization",
        "System.Threading",
        "System.Threading.Tasks",
        "System.Runtime.CompilerServices",
        "Microsoft.Extensions.Configuration",
        "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.Hosting",
        "Microsoft.Extensions.Logging",
        "Microsoft.Extensions.Options",

        // Third-party namespaces the documentation legitimately demonstrates, whose assemblies are
        // already in the reference set. Shouldly in particular: the testing docs teach
        // `result.ShouldBe(...)`, and without this its assertions read as phantom members on our
        // own types, which is a finding against correct documentation.
        "Shouldly",
    ];

    /// <summary>
    /// Type names we declare that a library ALSO declares, where the library's assembly is not in
    /// this test's reference set — so the library type cannot be resolved and ours gets imported in
    /// its place.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the residue of the shadowing fix. That fix compares against types in referenced
    /// assemblies; when the library is not referenced at all there is nothing to compare with, and
    /// our same-named type is imported over an intent the example expresses only by context.
    /// `app.MapHealthChecks("/healthz", new HealthCheckOptions { Predicate = ... })` is plainly
    /// ASP.NET Core's; ours carries Enabled/Timeout/Interval, and reporting the difference produced
    /// 19 findings against correct deployment documentation.
    /// </para>
    /// <para>
    /// COVERAGE COST, stated: a genuine defect on OUR same-named type is invisible in these
    /// examples. Each entry names the library it belongs to, and the list stays short — an entry
    /// here is a declaration that we cannot measure a name, never a way to silence an inconvenient
    /// finding.
    /// </para>
    /// </remarks>
    /// <remarks>
    /// EMPTY ON PURPOSE, and kept rather than deleted so the reason survives. This held
    /// `HealthCheckOptions`, `HealthCheckResult`, `ControllerBase` and `RouteGroupBuilder` — four
    /// names suppressed by hand because the ASP.NET Core assemblies that declare them were not in
    /// the reference set. Referencing the shared framework (see
    /// <see cref="AspNetCoreSharedFrameworkAssemblies"/>) removed the cause, so the patch is gone
    /// and those examples are CHECKED again rather than exempted.
    /// <para>
    /// An entry here means "we cannot measure this name". Prefer adding the missing reference.
    /// </para>
    /// </remarks>
    private static readonly ImmutableHashSet<string> ShadowedByUnreferencedLibrary =
        ImmutableHashSet<string>.Empty;

    /// <summary>
    /// REMOVED — the cause was found and fixed, so the list it needed no longer exists. Kept as a
    /// note because the reasoning that produced it was wrong in an instructive way.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two members (<c>WithTags</c>, <c>WithMetrics</c>) were declared unbindable blind spots with
    /// the cause recorded as UNVERIFIED: "the reference set is de-duplicated by FILE NAME, so a type
    /// supplied by both the shared framework and the output directory can end up with two
    /// identities." <b>That hypothesis was refuted by measurement.</b> A type probe over the real
    /// reference set reported exactly ONE definition of <c>OpenTelemetry.IOpenTelemetryBuilder</c>
    /// and one of <c>Microsoft.AspNetCore.Routing.RouteGroupBuilder</c>, and <c>WithMetrics</c> came
    /// back <c>Public</c>, <c>IsExtensionMethod=true</c>, receiver <c>IOpenTelemetryBuilder</c>.
    /// Every precondition for binding held.
    /// </para>
    /// <para>
    /// The real cause was <c>CS0103</c>: both fences use a variable they never declare
    /// (<c>builder</c>), which error-types the receiver expression, so extension lookup against it
    /// fails and Roslyn reports <c>CS1061</c> naming the INFERRED type. The filter above already
    /// handled an unresolved TYPE and not an undeclared NAME; adding <c>CS0103</c> fixed both cases
    /// at the mechanism rather than listing their symptoms.
    /// </para>
    /// <para>
    /// The lesson worth keeping: three reasoned hypotheses were wrong and one probe settled it. A
    /// suppression list is what you write when you have stopped measuring.
    /// </para>
    /// </remarks>
    private static Dictionary<string, List<string>>? _typeNamespaces;
    private static Dictionary<string, List<string>>? _extensionNamespaces;

    /// <summary>
    /// extended-type simple name -> namespaces of the static classes that add extension methods to it.
    /// </summary>
    /// <remarks>
    /// AN EXTENSION METHOD'S NAMESPACE IS ONE THE EXAMPLE HAS NO REASON TO NAME. Narrowing the
    /// injected usings to the type names an example mentions (see <see cref="UsingsFor"/>) fixed a
    /// real defect and introduced this one: `receiver.ShouldHaveAcknowledged(2)` mentions
    /// <c>InMemoryTransportReceiver</c> (namespace <c>...Testing.Transport</c>) while the method
    /// lives on <c>DispatchTestingShouldlyExtensions</c> in <c>Excalibur.Dispatch.Testing</c>. The
    /// example was correct and was reported as a phantom member. Resolving the extension HOST by the
    /// type it extends is the fix, and it keeps the narrowing rather than reverting to importing
    /// everything.
    /// </remarks>
    private static Dictionary<string, List<string>> ExtensionNamespaces()
    {
        if (_extensionNamespaces is not null)
        {
            return _extensionNamespaces;
        }

        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var type in OurExportedTypes())
        {
            if (!type.IsSealed || !type.IsAbstract || string.IsNullOrEmpty(type.Namespace))
            {
                continue; // a C# static class is sealed + abstract
            }

            MethodInfo[] methods;
            try
            {
                methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static);
            }
            catch (TypeLoadException)
            {
                continue;
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            foreach (var method in methods)
            {
                if (!method.IsDefined(typeof(ExtensionAttribute), inherit: false))
                {
                    continue;
                }

                var parameters = method.GetParameters();
                if (parameters.Length == 0)
                {
                    continue;
                }

                var extended = parameters[0].ParameterType;
                var name = extended.Name;
                var tick = name.IndexOf('`', StringComparison.Ordinal);
                if (tick >= 0)
                {
                    name = name[..tick];
                }

                // Keyed by the EXTENDED TYPE, and also by the METHOD NAME. The type key fails when
                // the receiver is a lambda parameter — `jobs.AddJobIf(...)` never writes
                // `IJobConfigurator` anywhere, so only the method name appears in the example text.
                //
                // THE METHOD-NAME KEY IS ONLY SAFE FOR A NAME THAT IS UNAMBIGUOUSLY OURS. Keying
                // on it unconditionally injected `Excalibur.Data.Postgres.Persistence` into an
                // OpenTelemetry example merely because both declare a `WithMetrics` extension, and
                // ours then beat the one the author imported. So a name a library also extends is
                // registered under its extended TYPE only.
                var keys = ForeignExtensionMethodNames().Contains(method.Name)
                    ? new[] { name }
                    : new[] { name, method.Name };

                foreach (var key in keys)
                {
                    if (!map.TryGetValue(key, out var list))
                    {
                        list = [];
                        map[key] = list;
                    }

                    if (!list.Contains(type.Namespace, StringComparer.Ordinal))
                    {
                        list.Add(type.Namespace);
                    }
                }
            }
        }

        _extensionNamespaces = map;
        return map;
    }

    /// <summary>
    /// simple type name -> every namespace of ours that exports a type with that name.
    /// </summary>
    private static Dictionary<string, List<string>> TypeNamespaces()
    {
        if (_typeNamespaces is not null)
        {
            return _typeNamespaces;
        }

        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var type in OurExportedTypes())
        {
            if (string.IsNullOrEmpty(type.Namespace))
            {
                continue;
            }

            var name = type.Name;
            var tick = name.IndexOf('`', StringComparison.Ordinal);
            if (tick >= 0)
            {
                name = name[..tick];
            }

            if (!map.TryGetValue(name, out var list))
            {
                list = [];
                map[name] = list;
            }

            if (!list.Contains(type.Namespace, StringComparer.Ordinal))
            {
                list.Add(type.Namespace);
            }
        }

        _typeNamespaces = map;
        return map;
    }

    private static readonly Regex Identifier = new(@"\b[A-Z][A-Za-z0-9_]*\b", RegexOptions.Compiled);

    /// <summary>An example's own leading <c>using N;</c> directives — its declared intent.</summary>
    private static readonly Regex OwnUsing = new(
        @"^\s*using\s+(?!static\b)([A-Za-z_][A-Za-z0-9_.]*)\s*;", RegexOptions.Multiline | RegexOptions.Compiled);

    private static Dictionary<string, HashSet<string>>? _foreignTypeNamespaces;
    private static ImmutableHashSet<string>? _foreignExtensionMethodNames;

    /// <summary>
    /// Extension-method names declared by NON-Excalibur assemblies. A name in here must never be
    /// resolved by method name alone — see <see cref="ExtensionNamespaces"/>.
    /// </summary>
    private static ImmutableHashSet<string> ForeignExtensionMethodNames()
    {
        if (_foreignExtensionMethodNames is not null)
        {
            return _foreignExtensionMethodNames;
        }

        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);

        var candidates = Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")
            .Concat(AspNetCoreSharedFrameworkAssemblies());

        foreach (var path in candidates)
        {
            if (Path.GetFileName(path).StartsWith("Excalibur", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Assembly assembly;
            try
            {
                assembly = Assembly.LoadFrom(path);
            }
            catch (BadImageFormatException) { continue; }
            catch (FileLoadException) { continue; }
            catch (FileNotFoundException) { continue; }

            Type[] types;
            try
            {
                types = assembly.GetExportedTypes();
            }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t is not null).ToArray()!; }
            catch (FileNotFoundException) { continue; }
            catch (TypeLoadException) { continue; }

            foreach (var type in types)
            {
                if (!type.IsSealed || !type.IsAbstract)
                {
                    continue; // a C# static class is sealed + abstract
                }

                MethodInfo[] methods;
                try
                {
                    methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static);
                }
                catch (TypeLoadException) { continue; }
                catch (FileNotFoundException) { continue; }

                foreach (var method in methods)
                {
                    if (method.IsDefined(typeof(ExtensionAttribute), inherit: false))
                    {
                        names.Add(method.Name);
                    }
                }
            }
        }

        _foreignExtensionMethodNames = names.ToImmutable();
        return _foreignExtensionMethodNames;
    }

    /// <summary>
    /// simple type name -> namespaces of NON-Excalibur referenced assemblies that export it.
    /// </summary>
    /// <remarks>
    /// OUR TYPE CAN SHADOW A BCL OR LIBRARY TYPE OF THE SAME NAME, and narrowing made that worse
    /// rather than better: the example mentions <c>HealthCheckOptions</c>, so this checker imported
    /// <c>Excalibur.Dispatch.Options.Core</c> — which has only Enabled/Timeout/Interval — while the
    /// example plainly meant ASP.NET Core's, whose namespace it imports itself. Every member of the
    /// real type then read as a phantom. Same mechanism for <c>ValidationResult</c>,
    /// <c>HealthCheckResult</c> and Quartz's <c>IJob</c>, which arrived instead as ambiguity and
    /// left those examples unmeasurable.
    /// <para>
    /// So an example's own <c>using</c> directives are treated as its declared intent: when a name
    /// is available from a namespace the example imports itself, this checker does NOT import our
    /// same-named type over it.
    /// </para>
    /// </remarks>
    private static Dictionary<string, HashSet<string>> ForeignTypeNamespaces()
    {
        if (_foreignTypeNamespaces is not null)
        {
            return _foreignTypeNamespaces;
        }

        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        // Output directory AND the ASP.NET Core shared framework. Without the latter, a name we
        // share with ASP.NET Core (HealthCheckOptions, HealthCheckResult) is not seen as foreign at
        // all, so the shadow guard below cannot fire and ours is imported over it.
        var candidates = Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")
            .Concat(AspNetCoreSharedFrameworkAssemblies());

        foreach (var path in candidates)
        {
            var file = Path.GetFileName(path);
            if (file.StartsWith("Excalibur", StringComparison.OrdinalIgnoreCase))
            {
                continue; // ours is handled by TypeNamespaces
            }

            Assembly assembly;
            try
            {
                assembly = Assembly.LoadFrom(path);
            }
            catch (BadImageFormatException) { continue; }
            catch (FileLoadException) { continue; }
            catch (FileNotFoundException) { continue; }

            Type[] types;
            try
            {
                types = assembly.GetExportedTypes();
            }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t is not null).ToArray()!; }
            catch (FileNotFoundException) { continue; }
            catch (TypeLoadException) { continue; }

            foreach (var type in types)
            {
                if (string.IsNullOrEmpty(type.Namespace))
                {
                    continue;
                }

                var name = type.Name;
                var tick = name.IndexOf('`', StringComparison.Ordinal);
                if (tick >= 0)
                {
                    name = name[..tick];
                }

                if (!map.TryGetValue(name, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    map[name] = set;
                }

                set.Add(type.Namespace);
            }
        }

        _foreignTypeNamespaces = map;
        return map;
    }

    /// <summary>
    /// The using block for ONE example: the BCL namespaces, plus only those of our namespaces that
    /// export a type the example actually names.
    /// </summary>
    /// <remarks>
    /// <para>
    /// WHY PER-EXAMPLE RATHER THAN ALL OF THEM. Injecting every namespace fixed the original defect
    /// (a hand-written list missed namespaces, so correct docs were reported broken) and introduced
    /// a second one: the framework genuinely declares the same simple name in two places —
    /// <c>AuditEvent</c> in both <c>Excalibur.A3.Auditing</c> and <c>Excalibur.Compliance</c>,
    /// <c>MessageMetadata</c> in both <c>Excalibur.Dispatch.Delivery</c> and
    /// <c>Excalibur.Dispatch.Messaging</c>, and six more. Importing both made the bare name ambiguous
    /// and 81 examples could not be bound at all.
    /// </para>
    /// <para>
    /// A <c>using</c> alias would silence the ambiguity by picking a winner, which is worse than the
    /// disease: an example meaning the OTHER type would then report every one of its members as
    /// missing. Narrowing to what the example names removes most collisions outright, and where one
    /// survives it is resolved by the example's own context — the namespace supplying more of the
    /// other names it uses. That is the same evidence a human reader would use.
    /// </para>
    /// <para>
    /// A collision this cannot resolve is still reported as checker confusion rather than as a
    /// documentation finding, because an unbound example is UNMEASURED, not clean.
    /// </para>
    /// </remarks>
    private static string UsingsFor(string code)
    {
        var mentioned = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Identifier.Matches(code))
        {
            mentioned.Add(m.Value);
        }

        var map = TypeNamespaces();
        var extensions = ExtensionNamespaces();
        var foreign = ForeignTypeNamespaces();
        var chosen = new SortedSet<string>(BclUsings, StringComparer.Ordinal);
        var contested = new List<KeyValuePair<string, List<string>>>();

        // The example's own using directives are its declared intent.
        var ownImports = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in OwnUsing.Matches(code))
        {
            ownImports.Add(m.Groups[1].Value);
        }

        foreach (var name in mentioned)
        {
            // DO NOT SHADOW A LIBRARY TYPE OF THE SAME NAME. Two cases, and neither may report a
            // finding against our own type's members:
            //   1. the example imports the library namespace itself -> its intent is explicit
            //   2. the example imports nothing, so nothing disambiguates -> intent is UNKNOWABLE
            // In both, importing ours makes every member of the type the author meant read as a
            // phantom. `new HealthCheckOptions { Predicate = ... }` in a fence with no usings is
            // ASP.NET Core's; ours carries only Enabled/Timeout/Interval, and reporting its absent
            // members produced 19 findings against correct documentation.
            // COVERAGE COST, stated rather than hidden: a name shared with a library is no longer
            // checked against OUR type at all, so a genuine defect on our same-named type is
            // invisible here. That is the honest trade -- the alternative asserts an intent the
            // example does not express.
            if (foreign.ContainsKey(name) && map.ContainsKey(name)
                && !map[name].Any(ownImports.Contains))
            {
                continue;
            }

            // Same hazard, but the library is not referenced here at all, so the comparison above
            // has nothing to compare with. See ShadowedByUnreferencedLibrary. Ours is imported only
            // when the example explicitly asks for our namespace.
            if (ShadowedByUnreferencedLibrary.Contains(name))
            {
                var askedForOurs = map.TryGetValue(name, out var ourNamespaces)
                    && ourNamespaces.Any(ownImports.Contains);

                if (!askedForOurs)
                {
                    continue;
                }
            }

            // An extension method's host namespace is not one the example names, so resolve it from
            // the type being EXTENDED. Without this, a correct call on a real extension method is
            // reported as a phantom member.
            if (extensions.TryGetValue(name, out var hosts))
            {
                foreach (var host in hosts)
                {
                    chosen.Add(host);
                }
            }

            if (!map.TryGetValue(name, out var namespaces))
            {
                continue;
            }

            if (namespaces.Count == 1)
            {
                chosen.Add(namespaces[0]);
            }
            else
            {
                contested.Add(new(name, namespaces));
            }
        }

        // Resolve each contested name by the example's own context.
        foreach (var (_, namespaces) in contested)
        {
            // THE EXAMPLE'S OWN `using` WINS, and it must be consulted FIRST. Both candidates can
            // be ours — `AuthorizationResult` is in `Excalibur.Dispatch.Middleware.Auth` (with
            // Success/Failure factories) and in `Excalibur.Dispatch` (with neither) — and a doc
            // that explicitly imports the former has stated its intent. Resolving such a name by
            // "which namespace supplies more other names" ignored that statement and reported two
            // findings against a page whose signature was byte-identical to the contract.
            var explicitlyImported = namespaces.Where(ownImports.Contains).ToList();
            if (explicitlyImported.Count == 1)
            {
                chosen.Add(explicitlyImported[0]);
                continue;
            }

            if (namespaces.Any(ns => chosen.Contains(ns)))
            {
                continue; // one candidate is already imported; adding the other creates the clash
            }

            var best = namespaces
                .OrderByDescending(ns => map.Count(kv =>
                    mentioned.Contains(kv.Key) && kv.Value.Count == 1 && kv.Value[0] == ns))
                .ThenBy(ns => ns.Length)
                .ThenBy(ns => ns, StringComparer.Ordinal)
                .First();

            chosen.Add(best);
        }

        var builder = new StringBuilder();
        foreach (var ns in chosen)
        {
            builder.Append("using ").Append(ns).AppendLine(";");
        }

        // OURS SHADOWING A LIBRARY TYPE THE EXAMPLE EXPLICITLY IMPORTS. The guard in the selection
        // loop only fires when our namespace was not otherwise needed; when another type pulled it
        // in, ours lands in scope anyway and wins over the one the author asked for. The example
        // imports `Microsoft.Extensions.Diagnostics.HealthChecks` and uses other
        // `Excalibur.Dispatch.Transport` types, and `Excalibur.Dispatch.Transport.HealthCheckResult`
        // then shadowed it — reporting a byte-correct `Task<HealthCheckResult>` as the wrong return
        // type. An alias to the imported library type settles it.
        foreach (var name in mentioned)
        {
            if (!foreign.TryGetValue(name, out var foreignNs) || !map.ContainsKey(name))
            {
                continue;
            }

            var importedForeign = foreignNs.Where(ownImports.Contains).ToList();
            if (importedForeign.Count != 1 || !map[name].Any(chosen.Contains))
            {
                continue;
            }

            if (!IsGenericOnly(name))
            {
                builder.Append("using ").Append(name).Append(" = ")
                    .Append(importedForeign[0]).Append('.').Append(name).AppendLine(";");
            }
        }

        // A name can still be ambiguous when the example genuinely needs BOTH namespaces (some
        // other type it uses pulled each one in). Narrowing cannot help there, so disambiguate the
        // one name with an explicit alias — which is the C# mechanism for exactly this — choosing
        // by the same contextual evidence. Open generics cannot be aliased, so those are left to be
        // reported as checker confusion rather than guessed at.
        foreach (var (name, namespaces) in contested)
        {
            var live = namespaces.Where(chosen.Contains).ToList();
            if (live.Count < 2)
            {
                continue;
            }

            if (IsGenericOnly(name))
            {
                continue;
            }

            // THE EXPLICIT USING WINS HERE TOO. The selection loop above already prefers a
            // namespace the example imports itself, but this alias pass re-resolved the same name
            // by the context heuristic and overrode that choice. `AuthorizationResult` exists in
            // Excalibur.Dispatch (no factories), in Excalibur.Dispatch.Middleware.Auth (with
            // Success/Failure) and in Microsoft.AspNetCore.Authorization; a page that writes
            // `using Excalibur.Dispatch.Middleware.Auth;` and a comment saying which one it means
            // was still reported as calling a phantom `Failure`.
            var explicitLive = live.Where(ownImports.Contains).ToList();
            if (explicitLive.Count == 1)
            {
                builder.Append("using ").Append(name).Append(" = ")
                    .Append(explicitLive[0]).Append('.').Append(name).AppendLine(";");
                continue;
            }

            var best = live
                .OrderByDescending(ns => map.Count(kv =>
                    mentioned.Contains(kv.Key) && kv.Value.Count == 1 && kv.Value[0] == ns))
                .ThenBy(ns => ns.Length)
                .ThenBy(ns => ns, StringComparer.Ordinal)
                .First();

            builder.Append("using ").Append(name).Append(" = ")
                .Append(best).Append('.').Append(name).AppendLine(";");
        }

        builder.AppendLine();
        return builder.ToString();
    }

    /// <summary>
    /// True when every type of this simple name is generic, so no alias can be written for it.
    /// </summary>
    private static bool IsGenericOnly(string simpleName) =>
        OurExportedTypes().Where(t =>
        {
            var n = t.Name;
            var tick = n.IndexOf('`', StringComparison.Ordinal);
            return (tick >= 0 ? n[..tick] : n) == simpleName;
        }).All(t => t.IsGenericTypeDefinition);


    [Fact]
    public void NotNameAMemberTheFrameworkDoesNotHave()
    {
        var root = TestHelpers.GetRepositoryRoot();
        var examples = CollectExamples(root).ToList();

        examples.Count.ShouldBeGreaterThan(200,
            "the extractor found almost no examples, which means it is broken rather than that the "
            + "documentation has none — a near-zero population is the failure mode that makes this "
            + "whole test vacuous while reporting green");

        var ourTypeNames = OurExportedTypeNames();
        ourTypeNames.ShouldContain("IDispatcher",
            "the framework assemblies did not load, so no diagnostic could ever be attributed to our "
            + "surface and the test would pass by examining nothing");

        // Diagnosis affordance: DOC_EXAMPLE_DUMP=<path substring> prints EVERY diagnostic for the
        // matching examples, unfiltered, with the fence source. When a finding looks wrong, the
        // question is always "what did the compiler actually see", and this answers it from a test
        // run rather than from a theory.
        // Diagnosis affordance: DOC_EXAMPLE_TYPEPROBE=<metadata name> reports every referenced
        // assembly that DEFINES that type. Grep on a DLL cannot tell a type DEFINITION from a
        // type REFERENCE, so it cannot answer "is this type declared twice in my reference set" —
        // which is the standing hypothesis for the two declared blind spots. Roslyn can.
        // Marker-necessity affordance: DOC_EXAMPLE_LINES=<path> writes `relativePath<TAB>line` for
        // every finding. The baseline deliberately omits the line number — it churns — but the
        // question "is THIS fence's marker necessary" is per-fence, and answering it at FILE
        // granularity cannot see a file whose two markers cover one real finding.
        var lineDump = Environment.GetEnvironmentVariable("DOC_EXAMPLE_LINES");

        // DOC_EXAMPLE_METHODPROBE=<name> reports every referenced assembly type that declares an
        // extension method of that name, with its namespace and receiver. A type probe answers
        // "does this TYPE exist"; this answers "where does this METHOD actually live", which is the
        // question when an extension will not bind and the obvious declaring class does not have it.
        var methodProbe = Environment.GetEnvironmentVariable("DOC_EXAMPLE_METHODPROBE");
        if (!string.IsNullOrWhiteSpace(methodProbe))
        {
            var found = new List<string>();
            foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")
                         .Concat(AspNetCoreSharedFrameworkAssemblies()))
            {
                Assembly assembly;
                try { assembly = Assembly.LoadFrom(path); }
                catch (BadImageFormatException) { continue; }
                catch (FileLoadException) { continue; }
                catch (FileNotFoundException) { continue; }

                Type[] types;
                try { types = assembly.GetExportedTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t is not null).ToArray()!; }
                catch (Exception) { continue; }

                foreach (var type in types)
                {
                    MethodInfo[] methods;
                    try { methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static); }
                    catch (Exception) { continue; }

                    foreach (var method in methods)
                    {
                        if (!string.Equals(method.Name, methodProbe, StringComparison.Ordinal)
                            || !method.IsDefined(typeof(ExtensionAttribute), inherit: false))
                        {
                            continue;
                        }

                        var ps = method.GetParameters();
                        found.Add(
                            $"  {type.Namespace}.{type.Name}"
                            + $"  recv={(ps.Length > 0 ? ps[0].ParameterType.Name : "-")}"
                            + $"  generic={method.IsGenericMethod}"
                            + $"  asm={assembly.GetName().Name}");
                    }
                }
            }

            Assert.Fail(
                $"METHODPROBE '{methodProbe}' — {found.Count} declaration(s):"
                + Environment.NewLine + string.Join(Environment.NewLine, found.Distinct().Take(20)));
        }

        var probe = Environment.GetEnvironmentVariable("DOC_EXAMPLE_TYPEPROBE");
        if (!string.IsNullOrWhiteSpace(probe))
        {
            var probeCompilation = CSharpCompilation.Create(
                "probe",
                references: MetadataReferences(),
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var found = probeCompilation.GetTypesByMetadataName(probe);
            var lines = found.Select(t =>
                $"  DEFINED IN {t.ContainingAssembly.Identity.GetDisplayName()}");

            var members = found
                .SelectMany(t => t.GetMembers().Select(mm =>
                    $"  member: {mm.DeclaredAccessibility,-9} {mm.Name}"
                    + (mm is IMethodSymbol ms
                        ? $"  ext={ms.IsExtensionMethod} recv="
                          + (ms.Parameters.Length > 0 ? ms.Parameters[0].Type.ToDisplayString() : "-")
                        : string.Empty)))
                .Distinct()
                .Take(40);

            found = found
                .Select(t =>
                {
                    Console.WriteLine($"  TYPE {t.Name} accessibility={t.DeclaredAccessibility}");
                    return t;
                })
                .ToImmutableArray();

            Assert.Fail(
                $"TYPEPROBE '{probe}' — {found.Length} definition(s):"
                + Environment.NewLine + string.Join(Environment.NewLine, lines)
                + Environment.NewLine + string.Join(Environment.NewLine, members));
        }

        var dump = Environment.GetEnvironmentVariable("DOC_EXAMPLE_DUMP");
        if (!string.IsNullOrWhiteSpace(dump))
        {
            var selected = examples
                .Where(e => e.RelativePath.Contains(dump, StringComparison.OrdinalIgnoreCase))
                .ToList();

            Assert.Fail(
                $"DUMP for '{dump}' — {selected.Count} example(s):"
                + Environment.NewLine
                + string.Join(Environment.NewLine, selected.Select(e =>
                    $"=== {e.RelativePath}:{e.Line}{Environment.NewLine}"
                    + $"--- ASSEMBLED SOURCE (exactly what the compiler saw):{Environment.NewLine}"
                    + UsingsFor(e.Code) + e.Code
                    + $"--- diagnostics:{Environment.NewLine}"
                    + AllErrors(e))));
        }

        var findings = Compile(examples, ourTypeNames);

        if (!string.IsNullOrWhiteSpace(lineDump))
        {
            File.WriteAllLines(
                lineDump,
                findings.Select(f => $"{f.RelativePath}\t{f.Line}").Distinct(StringComparer.Ordinal));
            return;
        }

        // Regeneration goes through the same code that checks, so the two cannot drift:
        //   DOC_EXAMPLE_BASELINE=write dotnet test --filter NotNameAMemberTheFrameworkDoesNotHave
        // Use it to record a REDUCTION. A commit that grows the file owes an explanation.
        if (Environment.GetEnvironmentVariable("DOC_EXAMPLE_BASELINE") == "write")
        {
            WriteBaseline(findings);
            return;
        }

        var baseline = LoadBaseline();
        baseline.Count.ShouldBeGreaterThan(0,
            "the baseline file is missing or empty, so every known finding would be reported as new "
            + "and the failure would be unreadable — which is how a gate gets disabled rather than fixed");

        // UNMEASURED examples are tracked by COUNT, not by key: an example the checker cannot bind
        // has no stable finding to key on. The count is allowed to fall and never to rise, so a
        // change that makes MORE of the docs unmeasurable fails here rather than looking like a
        // reduction in findings.
        var allowedUnmeasured = baseline
            .Where(l => l.StartsWith("UNMEASURED\t", StringComparison.Ordinal))
            .Select(l => int.TryParse(l.Split('\t')[1], out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

        _unmeasured.Count.ShouldBeLessThanOrEqualTo(allowedUnmeasured,
            $"{_unmeasured.Count} example(s) cannot be bound, up from {allowedUnmeasured}. These are "
            + "NOT clean — their findings are unknown, so this is a loss of coverage, not a fix:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, _unmeasured.Take(15).Select(c => c.Text)));

        var regressions = findings
            .Where(f => !baseline.Contains(BaselineKey(f)))
            .ToList();

        regressions.ShouldBeEmpty(
            $"a published example names a member the framework does not have. {regressions.Count} "
            + $"finding(s) are not in the baseline of {baseline.Count}. Fix the example, or — only if "
            + "the example is a deliberate counter-example or a foreign API — mark its fence "
            + "```csharp ignore. Regenerate the baseline ONLY to record a reduction."
            + Environment.NewLine
            + string.Join(Environment.NewLine, regressions.Select(r => r.Text)));
    }

    /// <summary>
    /// The known-finding baseline. 694 distinct findings existed when this test landed, across 158
    /// files; the test would otherwise have arrived red and been skipped or deleted rather than
    /// acted on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// SHRINK-ONLY IS A REVIEW PROPERTY, NOT A GATE PROPERTY, and that is stated rather than implied.
    /// Nothing here can tell a legitimate reduction from someone deleting rows to silence a
    /// regression — that is a diff property, unknowable from inside one run. <c>git diff</c> on this
    /// file is the reviewable act, and a commit that GROWS it owes an explanation.
    /// </para>
    /// <para>
    /// The key deliberately excludes the LINE NUMBER, so editing prose elsewhere in a page does not
    /// churn the baseline. It keeps the diagnostic id and the compiler's message, which name the
    /// types involved, so a different defect in the same file is still a new finding.
    /// </para>
    /// </remarks>
    private static string BaselineKey(Finding finding) =>
        string.Join('\t', finding.RelativePath, finding.DiagnosticId, finding.Message);

    private static void WriteBaseline(IReadOnlyList<Finding> findings)
    {
        var keys = findings.Select(BaselineKey).Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal).ToList();

        var header = new[]
        {
            "# Known findings for PublishedDocExamplesBindToTheRealSurfaceShould.",
            "# Each row: relative path, tab, diagnostic id, tab, the compiler's message.",
            "# The LINE NUMBER is deliberately excluded so editing prose does not churn this file.",
            "#",
            "# SHRINK-ONLY IS A REVIEW PROPERTY, NOT A GATE PROPERTY. Nothing can tell a real",
            "# reduction from rows deleted to silence a regression; `git diff` on this file is the",
            "# reviewable act, and a commit that GROWS it owes an explanation in its body.",
            "#",
            "# Regenerate only to record a reduction:",
            "#   DOC_EXAMPLE_BASELINE=write dotnet test tests/architecture/Boundary.Tests/Boundary.Tests.csproj \\",
            "#     -p:BuildExamplesAndTests=true --filter NotNameAMemberTheFrameworkDoesNotHave",
            $"# rows: {keys.Count}",
            "#",
            "# UNMEASURED is a COUNT of examples the checker could not bind (a type name ambiguous",
            "# between one of ours and one the example itself imports). They are neither clean nor",
            "# broken - their findings are UNKNOWN. The count may fall, never rise.",
            $"UNMEASURED\t{_unmeasured.Count}",
        };

        File.WriteAllLines(BaselinePath(), header.Concat(keys));
    }

    private static string BaselinePath() => Path.Combine(
        TestHelpers.GetRepositoryRoot(),
        "tests", "architecture", "Boundary.Tests", "PublishedDocExamples.baseline.tsv");

    private static HashSet<string> LoadBaseline()
    {
        var path = Path.Combine(
            TestHelpers.GetRepositoryRoot(),
            "tests", "architecture", "Boundary.Tests", "PublishedDocExamples.baseline.tsv");

        if (!File.Exists(path))
        {
            return [];
        }

        return File.ReadAllLines(path)
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Proves the detector can FAIL. A green run of the test above is meaningless unless a planted
    /// phantom is actually reported, and the two shapes planted here are the two that five grep scans
    /// could not see: a member no Excalibur type has, and a real member called with the wrong
    /// arguments.
    /// </summary>
    [Fact]
    public void ReportAPlantedPhantomMemberAndAPlantedSignatureMismatch()
    {
        var ourTypeNames = OurExportedTypeNames();

        var phantomMember = new DocExample(
            "__planted__.md", 1,
            "var services = (IServiceCollection)null!;\n"
            + "services.AddDispatch().AddHandlers(h => h.DiscoverFromEntryAssembly());\n");

        var signatureMismatch = new DocExample(
            "__planted__.md", 2,
            "public sealed record Ping : IDispatchAction;\n"
            + "public sealed class PingHandler : IActionHandler<Ping>\n"
            + "{\n"
            + "    public System.Threading.Tasks.ValueTask HandleAsync(Ping a, CancellationToken ct)\n"
            + "        => default;\n"
            + "}\n");

        var benign = new DocExample(
            "__planted__.md", 3,
            "var services = (IServiceCollection)null!;\n"
            + "services.AddDispatch(d => d.AddHandlersFromEntryAssembly());\n");

        Compile([phantomMember], ourTypeNames)
            .ShouldNotBeEmpty("AddHandlers does not exist on the dispatch builder, so it must be "
                + "reported. Every error the compiler actually produced for this snippet:"
                + Environment.NewLine + AllErrors(phantomMember));

        Compile([signatureMismatch], ourTypeNames)
            .ShouldNotBeEmpty("IActionHandler<T>.HandleAsync takes an IMessageContext before the "
                + "cancellation token, so a two-parameter implementation must be reported. Every "
                + "error the compiler actually produced for this snippet:"
                + Environment.NewLine + AllErrors(signatureMismatch));

        Compile([benign], ourTypeNames)
            .ShouldBeEmpty("this is the real registration shape and must not be reported, or the "
                + "detector is simply noisy rather than discriminating");

        // The BASELINE is the second thing that can make this gate inert: a baseline that absorbs
        // everything reports green forever. Prove a new finding is not absorbed.
        var baseline = LoadBaseline();
        var plantedKeys = Compile([phantomMember], ourTypeNames).Select(BaselineKey).ToList();

        plantedKeys.ShouldNotBeEmpty();
        plantedKeys.ShouldAllBe(k => !baseline.Contains(k),
            "a planted finding is already in the baseline, so the baseline would swallow a genuine "
            + "regression and the main test could never fail");
    }

    private static readonly Regex QuotedSubject = new(@"'([^']+)'", RegexOptions.Compiled);

    /// <summary>
    /// True when the type the diagnostic is ABOUT appears in the example's own text.
    /// </summary>
    /// <remarks>
    /// The subject is the first quoted name in the compiler's message: the receiver for CS1061 /
    /// CS0117 / CS1929, the declaring type for CS0535 / CS0738, the member for CS7036. A subject
    /// absent from the source is error-recovery substitution, not a defect the author can fix.
    /// Generic arity and type arguments are stripped, so `IActionHandler&lt;Foo, Bar&gt;` matches a
    /// fence that writes `IActionHandler&lt;Foo, Bar&gt;` or just `IActionHandler`.
    /// </remarks>
    private static bool SubjectAppearsInExample(string message, string code)
    {
        var m = QuotedSubject.Match(message);
        if (!m.Success)
        {
            return true; // no identifiable subject — keep it rather than silently drop it
        }

        var subject = m.Groups[1].Value;

        // Strip a generic argument list and any trailing nullable marker.
        var angle = subject.IndexOf('<', StringComparison.Ordinal);
        if (angle > 0)
        {
            subject = subject[..angle];
        }

        subject = subject.TrimEnd('?');

        // A dotted subject (`ILeaderElection.StartAsync`) is keyed on its last segment, since the
        // example writes the member, not the qualified name.
        var dot = subject.LastIndexOf('.');
        if (dot >= 0 && dot < subject.Length - 1)
        {
            subject = subject[(dot + 1)..];
        }

        return subject.Length == 0
            || code.Contains(subject, StringComparison.Ordinal);
    }

    private sealed record DocExample(string RelativePath, int Line, string Code);

    /// <summary>One compiler diagnostic, attributed back to the page that published the example.</summary>
    private sealed record Finding(string RelativePath, int Line, string DiagnosticId, string Message)
    {
        public string Text => $"  {RelativePath}:{Line}  {DiagnosticId}: {Message}";
    }

    /// <summary>
    /// Every error the compiler produced for one example, unfiltered. Used only in an assertion
    /// message: when the detector reports nothing, the question is always "what did the compiler
    /// actually say", and answering it from the failure output beats guessing.
    /// </summary>
    private static string AllErrors(DocExample example)
    {
        var tree = CSharpSyntaxTree.ParseText(
            UsingsFor(example.Code) + example.Code,
            new CSharpParseOptions(LanguageVersion.Preview, kind: SourceCodeKind.Script,
                documentationMode: DocumentationMode.None),
            "__probe__.csx",
            Encoding.UTF8);

        var compilation = CSharpCompilation.Create(
            "Probe", [tree], MetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

        var errors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => $"    {d.Id}: {d.GetMessage()}")
            .ToList();

        return errors.Count == 0
            ? "    (the compiler reported NO errors at all, so the snippet bound cleanly)"
            : string.Join(Environment.NewLine, errors);
    }

    private static IEnumerable<DocExample> CollectExamples(string root)
    {
        foreach (var rootDoc in RootDocs)
        {
            var path = Path.Combine(root, rootDoc);
            if (!File.Exists(path))
            {
                continue;
            }

            var text = File.ReadAllText(path);
            foreach (Match m in Fence.Matches(text))
            {
                if (m.Groups["info"].Value.Contains("ignore", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                yield return new DocExample(rootDoc, LineOf(text, m.Index), m.Groups["code"].Value);
            }
        }

        foreach (var relativeRoot in DocRoots)
        {
            var full = Path.Combine(root, relativeRoot);
            if (!Directory.Exists(full))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(full, "*.*", SearchOption.AllDirectories))
            {
                if (SkipDirectories.Any(d => file.Contains(Path.DirectorySeparatorChar + d + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                {
                    continue;
                }

                var extension = Path.GetExtension(file);
                var isMarkdown = extension is ".md" or ".mdx";
                var isTypeScript = extension is ".tsx" or ".jsx";
                if (!isMarkdown && !isTypeScript)
                {
                    continue;
                }

                var text = File.ReadAllText(file);
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');

                if (isMarkdown)
                {
                    foreach (Match m in Fence.Matches(text))
                    {
                        // The existing opt-out, honoured here for the first time.
                        if (m.Groups["info"].Value.Contains("ignore", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        yield return new DocExample(relative, LineOf(text, m.Index), m.Groups["code"].Value);
                    }
                }
                else
                {
                    foreach (Match m in TsLiteral.Matches(text))
                    {
                        var code = m.Groups["code"].Value;
                        if (code.Contains("HandleAsync", StringComparison.Ordinal)
                            || code.Contains("AddDispatch", StringComparison.Ordinal)
                            || code.Contains("IActionHandler", StringComparison.Ordinal))
                        {
                            yield return new DocExample(relative, LineOf(text, m.Index), code);
                        }
                    }
                }
            }
        }
    }

    private static int LineOf(string text, int index) => text.Take(index).Count(c => c == '\n') + 1;

    /// <summary>
    /// Compiles the examples and returns one line per diagnostic that implicates OUR surface. Each
    /// example is its own syntax tree, parsed as a script so that a fence may legitimately mix type
    /// declarations with bare statements, which markdown examples routinely do.
    /// </summary>
    private static IReadOnlyList<Finding> Compile(
        IReadOnlyList<DocExample> examples, ImmutableHashSet<string> ourTypeNames)
    {
        var parseOptions = new CSharpParseOptions(
            LanguageVersion.Preview, kind: SourceCodeKind.Script, documentationMode: DocumentationMode.None);
        var compilationOptions = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true);
        var references = MetadataReferences();

        var findings = new List<Finding>();
        var confusion = new List<Finding>();

        foreach (var example in examples)
        {
            var tree = CSharpSyntaxTree.ParseText(
                UsingsFor(example.Code) + example.Code, parseOptions, "__doc__.csx", Encoding.UTF8);

            var compilation = CSharpCompilation.Create(
                "PublishedDocExample", [tree], references, compilationOptions);

            var diagnostics = compilation.GetDiagnostics();

            // Does this example name a type it never declares? Routine and legitimate in docs, and
            // the trigger for Roslyn's error recovery to substitute a type the author never wrote.
            // On its own this is NOT grounds to discard anything — suppressing every diagnostic
            // from such an example pushed UNMEASURED from 4 to 1,775, silencing 40% of the corpus.
            //
            // CS0103 — an undeclared NAME — belongs here for the same reason, and leaving it out is
            // what produced both declared blind spots. A fence that opens at `builder.Services…`
            // without the preceding `var builder = WebApplication.CreateBuilder(args);` has an
            // ERROR-TYPED receiver, so extension lookup against it fails and Roslyn reports CS1061
            // naming the INFERRED type: "'IOpenTelemetryBuilder' does not contain a definition for
            // 'WithMetrics'". Measured against that exact case: `WithMetrics` is Public, is an
            // extension method, takes `OpenTelemetry.IOpenTelemetryBuilder` as its receiver, has
            // exactly one definition in the referenced OpenTelemetry assembly, and the assembled
            // source carries `using OpenTelemetry;`. Every precondition for binding held — the
            // receiver expression was simply poisoned by the undeclared variable.
            var hasUnresolvedType = diagnostics.Any(
                d => d.Severity == DiagnosticSeverity.Error
                     && (d.Id == "CS0246" || d.Id == "CS0103"));

            foreach (var diagnostic in diagnostics)
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error)
                {
                    continue;
                }

                if (CheckerConfusion.Contains(diagnostic.Id))
                {
                    confusion.Add(new Finding(
                        example.RelativePath, example.Line, diagnostic.Id, diagnostic.GetMessage()));
                    continue;
                }

                if (!MemberResolutionFailures.Contains(diagnostic.Id))
                {
                    continue;
                }

                var message = diagnostic.GetMessage();

                // A member a source generator emits into the consumer's compilation cannot be in
                // our assemblies, so its absence here is not a documentation defect.
                if (SourceGeneratedMembers.Any(m =>
                        message.Contains($"'{m}'", StringComparison.Ordinal)))
                {
                    continue;
                }

                // A FINDING MUST BE ABOUT SOMETHING THE AUTHOR ACTUALLY WROTE. When an example
                // names a type it never declares (CS0246 — routine in documentation and excluded
                // above), Roslyn's error recovery substitutes some other type in scope, and the
                // member diagnostics that follow name a receiver the example never mentions.
                //
                // Measured: a fence whose OrderCreated/OrderCreatedV1/Order/InMemoryEventStore are
                // all undeclared produced `'IEventStoreOptions' does not contain a definition for
                // 'OrderId'`. `IEventStoreOptions` appears nowhere in that fence. Six such findings
                // survived three passes; two independent agents called them false before the
                // mechanism was understood.
                //
                // The earlier attempt at this discarded EVERY diagnostic from an example carrying
                // any CS0246. That cut findings 28 -> 10 and pushed UNMEASURED from 4 to 1,775 —
                // 40% of the corpus silenced, a zero bought by not looking. This is the narrow
                // form: drop only the diagnostics whose subject is absent from the source text.
                if (hasUnresolvedType && !SubjectAppearsInExample(message, example.Code))
                {
                    continue;
                }

                // Attribute the diagnostic to our surface, so an example's own domain types cannot
                // produce a finding. Without this the output is dominated by types the docs never
                // declare.
                if (!ourTypeNames.Any(t => message.Contains(t, StringComparison.Ordinal)))
                {
                    continue;
                }

                // Collapse whitespace so a baseline key cannot churn on line wrapping.
                var normalized = string.Join(
                    ' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                findings.Add(new Finding(example.RelativePath, example.Line, diagnostic.Id, normalized));
            }
        }

        // A checker problem is NOT a documentation finding and is never reported as one. These
        // examples are UNMEASURED: not clean, not broken — unknown. They are recorded in the
        // baseline under their own heading so the number is visible and cannot grow unnoticed,
        // which is the honest label for a check that could not run.
        _unmeasured = confusion;
        return findings;
    }

    private static IReadOnlyList<Finding> _unmeasured = [];

    private static IReadOnlyList<MetadataReference>? _references;

    /// <summary>
    /// The reference set: the runtime's own assemblies plus every managed assembly beside the test
    /// binary. The project reference-includes every <c>src/**</c> project, so the whole framework
    /// surface is present without naming a package here.
    /// </summary>
    /// <remarks>
    /// <para>
    /// TWO THINGS HERE ARE LOAD-BEARING, and the non-vacuity test above is what proved it. Without
    /// either, the compilation fails at <c>CS0518 Predefined type 'System.Object' is not defined</c>,
    /// nothing binds, and <b>no member diagnostic is ever produced</b> — so the detector reports a
    /// clean documentation set while examining nothing. That is the exact shape of a check that
    /// cannot fail.
    /// </para>
    /// <para>
    /// 1. <c>TRUSTED_PLATFORM_ASSEMBLIES</c> supplies the BCL. A framework-dependent test's output
    /// directory does not contain the runtime, so referencing only its own folder cannot resolve
    /// <c>System.Object</c>.
    /// </para>
    /// <para>
    /// 2. Native libraries must be excluded EAGERLY. The output directory holds
    /// <c>vcruntime140.dll</c>, <c>msvcp140.dll</c> and the Cosmos interop stubs, and
    /// <c>MetadataReference.CreateFromFile</c> is LAZY — it does not read the PE header, so a
    /// try/catch around it never fires. The failure instead arrives later as <c>CS0009</c> and
    /// poisons the whole compilation. <see cref="AssemblyName.GetAssemblyName"/> reads the header
    /// now and throws now, which is the behaviour this needs.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Every assembly in the newest installed ASP.NET Core shared framework, or nothing if it is
    /// not installed. Resolved from the running runtime's own location so it follows the SDK rather
    /// than hard-coding a path.
    /// </summary>
    private static IEnumerable<string> AspNetCoreSharedFrameworkAssemblies()
    {
        // System.Private.CoreLib lives in .../shared/Microsoft.NETCore.App/<ver>/ — walk up to
        // `shared` and across to the ASP.NET Core bundle.
        var netCoreDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        var sharedDir = Path.GetDirectoryName(Path.GetDirectoryName(netCoreDir));

        if (sharedDir is null)
        {
            return [];
        }

        var aspNetRoot = Path.Combine(sharedDir, "Microsoft.AspNetCore.App");
        if (!Directory.Exists(aspNetRoot))
        {
            return [];
        }

        // Newest version wins, matched to the runtime's major where possible.
        var newest = Directory.EnumerateDirectories(aspNetRoot)
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .LastOrDefault();

        return newest is null ? [] : Directory.EnumerateFiles(newest, "*.dll");
    }

    private static IReadOnlyList<MetadataReference> MetadataReferences()
    {
        if (_references is not null)
        {
            return _references;
        }

        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string trusted)
        {
            foreach (var path in trusted.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                {
                    paths[Path.GetFileName(path)] = path;
                }
            }
        }

        // THE ASP.NET CORE SHARED FRAMEWORK, which is NOT in the output directory and NOT in the
        // test host's trusted-platform list. The project already carries
        // `<FrameworkReference Include="Microsoft.AspNetCore.App" />`, but a framework reference is
        // not copied locally and the vstest host runs on Microsoft.NETCore.App, so neither source
        // above offers Mvc.Core, Routing or the HealthChecks assemblies.
        //
        // Without them an example that declares `: ControllerBase` or takes a `RouteGroupBuilder`
        // parameter cannot resolve that type, the parameter becomes an error-type, and a
        // BYTE-IDENTICAL correct implementation still reports CS0535 "does not implement". Four
        // names were suppressed by hand to paper over exactly that, and this replaces the patch:
        // the docs host on ASP.NET Core, so the checker references ASP.NET Core.
        foreach (var path in AspNetCoreSharedFrameworkAssemblies())
        {
            var name = Path.GetFileName(path);
            if (!paths.ContainsKey(name))
            {
                paths[name] = path;
            }
        }

        // Ours and our packages' assemblies win over a same-named platform assembly.
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll"))
        {
            paths[Path.GetFileName(path)] = path;
        }

        var references = new List<MetadataReference>(paths.Count);
        foreach (var path in paths.Values)
        {
            try
            {
                _ = AssemblyName.GetAssemblyName(path); // eager managed-assembly check
            }
            catch (BadImageFormatException)
            {
                continue; // native: vcruntime140, msvcp140, Cosmos.CRTCompat, ...
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            references.Add(MetadataReference.CreateFromFile(path));
        }

        _references = references;
        return references;
    }

    /// <summary>
    /// The exported type names of our own assemblies, read from the loaded assemblies rather than
    /// guessed from a naming convention. A vocabulary guess is what suppressed <c>AddHandlers</c> in
    /// the previous instrument: the name contains none of our domain nouns.
    /// </summary>
    /// <summary>
    /// Every namespace our own assemblies export a type from, read from the assemblies rather than
    /// listed by hand. See <see cref="InjectedUsings"/> for why the hand-written list was a defect.
    /// </summary>
    private static IEnumerable<string> OurNamespaces()
    {
        var namespaces = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var type in OurExportedTypes())
        {
            if (!string.IsNullOrEmpty(type.Namespace))
            {
                namespaces.Add(type.Namespace);
            }
        }

        return namespaces;
    }

    private static IEnumerable<Type> OurExportedTypes()
    {
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "Excalibur*.dll"))
        {
            Assembly assembly;
            try
            {
                assembly = Assembly.LoadFrom(path);
            }
            catch (BadImageFormatException)
            {
                continue;
            }
            catch (FileLoadException)
            {
                continue;
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            Type[] types;
            try
            {
                types = assembly.GetExportedTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t is not null).ToArray()!;
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            foreach (var type in types)
            {
                yield return type;
            }
        }
    }

    private static ImmutableHashSet<string> OurExportedTypeNames()
    {
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);

        foreach (var type in OurExportedTypes())
        {
            var name = type.Name;
            var tick = name.IndexOf('`', StringComparison.Ordinal);
            names.Add(tick >= 0 ? name[..tick] : name);
        }

        return names.ToImmutable();
    }

    /// <summary>
    /// Members a doc example may legitimately call that CANNOT exist in our assemblies, because a
    /// source generator emits them into the CONSUMER's compilation.
    /// </summary>
    /// <remarks>
    /// This is not a convenience allowlist and must not be used to silence an awkward finding. A
    /// member belongs here only when the generator that emits it is identified in source. These are
    /// structurally invisible to any check that reads our compiled assemblies — the example is
    /// correct and the surface genuinely does not contain the member until the consumer builds.
    /// Each entry names the generator that proves it.
    /// </remarks>
    private static readonly ImmutableHashSet<string> SourceGeneratedMembers = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "AddDiscoveredHandlers",                   // HandlerRegistrySourceGenerator
        "AddDiscoveredTools",                      // AgentToolRegistrationGenerator.cs:104
        "UseSourceGeneration",                     // HandlerRegistrySourceGenerator.cs:40 — emitted
                                                   // only where a JsonSerializerContext exists, so it
                                                   // is in no PublicAPI.Shipped.txt (verified: 0 rows)
        "AddGeneratedFluentValidationDispatcher"); // FluentValidation generator

    /// <summary>
    /// Diagnostics that mean THE CHECKER is confused rather than the documentation being wrong.
    /// Reported separately so a checker regression can never be read as a documentation finding —
    /// the hand-written using list taught us that the two are easy to confuse and that the
    /// confusion is silent.
    /// </summary>
    private static readonly ImmutableHashSet<string> CheckerConfusion = ImmutableHashSet.Create(
        "CS0104", // ambiguous between two namespaces we injected
        "CS0433"); // the type exists in two assemblies we referenced
}
