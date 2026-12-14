// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Generators.Integration;

[Trait("Category", "Unit")]
[Trait("Component", "SourceGenerators")]
[Trait("Pattern", "Regression")]
public sealed class InvocationGenerationContractShould
{
	[Theory]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(true, true)]
	public async Task ExecuteRecordInheritedAndMultipleContractsFromGeneratedConsumer(bool invokers, bool registry)
	{
		const string source = """
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;
			using Excalibur.Dispatch.Delivery.Handlers;
			using Excalibur.Dispatch.Messaging;
			namespace Consumer;
			public sealed record First : IDispatchAction;
			public sealed record Second : IDispatchAction<int?>;
			public sealed record Event : IDispatchEvent;
			public sealed record Document : IDispatchDocument;
			public abstract record BaseHandler : IActionHandler<First>
			{
			    public int Calls { get; protected set; }
			    public ValueTask HandleAsync(First message, IMessageContext context, CancellationToken token)
			    { Calls++; return ValueTask.CompletedTask; }
			}
			public sealed record Handler : BaseHandler, IActionHandler<Second, int?>, IEventHandler<Event>, IDocumentHandler<Document>
			{
			    ValueTask<int?> IActionHandler<Second, int?>.HandleAsync(Second message, IMessageContext context, CancellationToken token)
			    { Calls++; return ValueTask.FromResult<int?>(7); }
			    ValueTask IEventHandler<Event>.HandleAsync(Event message, IMessageContext context, CancellationToken token)
			    { Calls++; return ValueTask.CompletedTask; }
			    Task IDocumentHandler<Document>.HandleAsync(Document message, IMessageContext context, CancellationToken token)
			    { Calls++; return Task.CompletedTask; }
			}
			public static class Entry
			{
			    public static async Task<int> Run()
			    {
			        var invoker = new HandlerInvokerAot();
			        var handler = new Handler();
			        var context = new MessageContext();
			        await invoker.InvokeAsync(handler, new First(), context, CancellationToken.None);
			        var response = await invoker.InvokeAsync(handler, new Second(), context, CancellationToken.None);
			        if (response is not int value || value != 7) throw new System.InvalidOperationException("Wrong response");
			        await invoker.InvokeAsync(handler, new Event(), context, CancellationToken.None);
			        await invoker.InvokeAsync(handler, new Document(), context, CancellationToken.None);
			        return handler.Calls;
			    }
			}
			""";
		var generators = new List<IIncrementalGenerator>();
		if (invokers)
		{
			generators.Add(new HandlerInvokerSourceGenerator());
		}
		if (registry)
		{
			generators.Add(new HandlerRegistrySourceGenerator());
		}
		generators.Add(new MessageResultExtractorGenerator());
		var assembly = CompileConsumer(source, generators);
		var entry = assembly.GetType("Consumer.Entry", throwOnError: true)!;
		var result = (Task<int>)entry.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
		(await result).ShouldBe(4);
	}

	[Fact]
	public void PreserveEveryDeclaredNullableAndInterfaceResultContract()
	{
		const string contracts = """
			using Excalibur.Dispatch;
			namespace Consumer;
			public interface IAnswer;
			public sealed record First : IDispatchAction<int?>;
			public sealed record Second : IDispatchAction<IAnswer>;
			""";
		using var contractImage = new MemoryStream();
		CreateCompilation(contracts).Emit(contractImage).Diagnostics
			.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		const string source = """
			using Excalibur.Dispatch;
			namespace Consumer;
			public abstract class Handler : IActionHandler<First, int?>, IActionHandler<Second, IAnswer>
			{
			    public abstract System.Threading.Tasks.ValueTask<int?> HandleAsync(First message, IMessageContext context, System.Threading.CancellationToken token);
			    public abstract System.Threading.Tasks.ValueTask<IAnswer> HandleAsync(Second message, IMessageContext context, System.Threading.CancellationToken token);
			}
			""";
		var compilation = CreateCompilation(source).AddReferences(MetadataReference.CreateFromImage(contractImage.ToArray()));
		GeneratorDriver driver = CSharpGeneratorDriver.Create(new MessageResultExtractorGenerator());
		driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
		output.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		var generated = driver.GetRunResult().GeneratedTrees.Single().ToString();
		generated.ShouldContain("RegisterFactory<int?>()");
		generated.ShouldContain("RegisterFactory<global::Consumer.IAnswer>()");
		generated.ShouldNotContain("RegisterFactory<int>()");
	}

	[Theory]
	[InlineData(0, false, false)]
	[InlineData(0, false, true)]
	[InlineData(0, true, false)]
	[InlineData(0, true, true)]
	[InlineData(1, false, false)]
	[InlineData(1, false, true)]
	[InlineData(1, true, false)]
	[InlineData(1, true, true)]
	[InlineData(2, false, false)]
	[InlineData(2, false, true)]
	[InlineData(2, true, false)]
	[InlineData(2, true, true)]
	public async Task LeaveAmbiguousPairsForExplicitManualCompositionAfterModuleInitialization(int generatorMode, bool explicitMethods, bool registerManual)
	{
		const string source = """
			using System;
			using Excalibur.Dispatch;
			using Excalibur.Dispatch.Configuration;
			using Excalibur.Dispatch.Delivery.Handlers;
			using Excalibur.Dispatch.Messaging;
			using Microsoft.Extensions.DependencyInjection;
			using System.Threading;
			using System.Threading.Tasks;
			namespace Consumer;
			public sealed record DualMessage : IDispatchAction, IDispatchEvent;
			public sealed record ValidMessage : IDispatchAction;
			public sealed record DualHandler : IActionHandler<DualMessage>, IEventHandler<DualMessage>, IActionHandler<ValidMessage>
			{
			    public static int Calls;
			    public static int ValidCalls;
			    public static int Constructions;
			    public DualHandler() => Constructions++;
			    __METHODS__
			    public ValueTask HandleAsync(ValidMessage message, IMessageContext context, CancellationToken token)
			    { ValidCalls++; return ValueTask.CompletedTask; }
			}
			public static class Entry
			{
			    public static async Task<int> Run(bool manual)
			    {
			        // This method is entered only after the test explicitly completes the module constructor.
			        if (manual) HandlerInvokerRegistry.RegisterInvoker<DualHandler, DualMessage>(
			            static (handler, message, context, token) => ((IActionHandler<DualMessage>)handler).HandleAsync(message, context, token));
			        await new HandlerInvokerAot().InvokeAsync(new DualHandler(), new ValidMessage(), new MessageContext(), CancellationToken.None);
			        var services = new ServiceCollection();
			        services.AddLogging();
			        __COMPOSITION__
			        using var provider = services.BuildServiceProvider();
			        var before = DualHandler.Constructions;
			        if (!manual)
			        {
			            try { _ = provider.GetRequiredService<IDispatcher>(); }
			            catch (InvalidOperationException exception) when (exception.Message.Contains(nameof(DualHandler)) && exception.Message.Contains(nameof(DualMessage)))
			            {
			                if (DualHandler.Constructions != before) throw new InvalidOperationException("Handler activated before missing-plan refusal");
			                return -DualHandler.ValidCalls;
			            }
			            throw new InvalidOperationException("Missing manual registration was accepted");
			        }
			        var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync(new DualMessage(), new MessageContext(), CancellationToken.None);
			        if (!result.Succeeded) throw new InvalidOperationException("Manual dispatch failed");
			        return DualHandler.Calls * 10 + DualHandler.ValidCalls;
			    }
			}
			""";
		var methods = explicitMethods
			? "ValueTask IActionHandler<DualMessage>.HandleAsync(DualMessage message, IMessageContext context, CancellationToken token) { Calls++; return ValueTask.CompletedTask; } ValueTask IEventHandler<DualMessage>.HandleAsync(DualMessage message, IMessageContext context, CancellationToken token) => throw new InvalidOperationException(\"Wrong explicit contract\");"
			: "public ValueTask HandleAsync(DualMessage message, IMessageContext context, CancellationToken token) { Calls++; return ValueTask.CompletedTask; }";
		var composition = generatorMode == 0
			? "services.AddDispatch(); services.AddTransient<DualHandler>(); services.AddTransient<IActionHandler<DualMessage>, DualHandler>();"
			: "services.AddDispatch(builder => builder.AddDiscoveredHandlers());";
		var generators = new List<IIncrementalGenerator>();
		if (generatorMode != 1) generators.Add(new HandlerInvokerSourceGenerator());
		if (generatorMode != 0) generators.Add(new HandlerRegistrySourceGenerator());
		var assembly = CompileConsumer(source.Replace("__METHODS__", methods, StringComparison.Ordinal).Replace("__COMPOSITION__", composition, StringComparison.Ordinal), generators, result =>
		{
			var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "HND002").ToArray();
			diagnostics.Length.ShouldBe(generatorMode == 2 ? 2 : 1);
			foreach (var diagnostic in diagnostics)
			{
				diagnostic.Severity.ShouldBe(DiagnosticSeverity.Info);
				diagnostic.GetMessage().ShouldContain("DualHandler");
				diagnostic.GetMessage().ShouldContain("DualMessage");
				diagnostic.GetMessage().ShouldContain("IActionHandler");
				diagnostic.GetMessage().ShouldContain("IEventHandler");
				diagnostic.GetMessage().ShouldContain("RegisterInvoker");
			}
		});
		RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
		var entry = assembly.GetType("Consumer.Entry", throwOnError: true)!;
		var invocation = (Task<int>)entry.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [registerManual])!;
		(await invocation).ShouldBe(registerManual ? 11 : -1);
	}

	[Fact]
	public async Task AllowAnExplicitResponseContractWithoutAllowingConflictingTypedRegistration()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;
			using Excalibur.Dispatch.Delivery.Handlers;
			using Excalibur.Dispatch.Messaging;
			using Microsoft.Extensions.DependencyInjection;
			namespace Consumer;
			public sealed record Query : IDispatchAction<string>, IDispatchAction<int>;
			public sealed record Handler : IActionHandler<Query, string>, IActionHandler<Query, int>
			{
			    ValueTask<string> IActionHandler<Query, string>.HandleAsync(Query message, IMessageContext context, CancellationToken token) => throw new InvalidOperationException("Manual adapter lost");
			    ValueTask<int> IActionHandler<Query, int>.HandleAsync(Query message, IMessageContext context, CancellationToken token) => throw new InvalidOperationException("Wrong response contract");
			}
			public static class Entry
			{
			    public static async Task<int> Run()
			    {
			        var calls = 0;
			        HandlerInvokerRegistry.RegisterInvoker<Handler, Query, string>((_, _, _, _) => { calls++; return Task.FromResult("chosen"); });
			        var services = new ServiceCollection();
			        services.AddLogging();
			        services.AddDispatch();
			        services.AddActionHandler<Query, string, Handler>();
			        var rejected = false;
			        try { services.AddActionHandler<Query, int, Handler>(); }
			        catch (InvalidOperationException exception) when (exception.Message.Contains("System.String") && exception.Message.Contains("System.Int32")) { rejected = true; }
			        if (!rejected || calls != 0) throw new InvalidOperationException("Conflicting response registration was accepted or invoked effects");
			        using var provider = services.BuildServiceProvider();
			        var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync<Query, string>(new Query(), new MessageContext(), CancellationToken.None);
			        if (!result.Succeeded || result.ReturnValue != "chosen") throw new InvalidOperationException("Chosen response contract failed");
			        return calls;
			    }
			}
			""";
		var assembly = CompileConsumer(source, [new HandlerInvokerSourceGenerator(), new HandlerRegistrySourceGenerator()], result =>
			result.Diagnostics.Count(static diagnostic => diagnostic.Id == "HND002").ShouldBe(2));
		RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
		var entry = assembly.GetType("Consumer.Entry", throwOnError: true)!;
		var invocation = (Task<int>)entry.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
		(await invocation).ShouldBe(1);
	}

	[Theory]
	[InlineData(0, false)]
	[InlineData(0, true)]
	[InlineData(1, false)]
	[InlineData(1, true)]
	[InlineData(2, false)]
	[InlineData(2, true)]
	public async Task OmitInvalidResponseLessActionBridgeWithoutAffectingEventDocumentOrOtherActions(int generatorMode, bool registerManual)
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;
			using Excalibur.Dispatch.Configuration;
			using Excalibur.Dispatch.Delivery.Handlers;
			using Excalibur.Dispatch.Messaging;
			using Microsoft.Extensions.DependencyInjection;
			namespace Consumer;
			public sealed record Query : IDispatchAction<int>;
			public sealed record ValidAction : IDispatchAction;
			public sealed record EventQuery : IDispatchEvent, IDispatchAction<int>;
			public sealed record DocumentQuery : IDispatchDocument, IDispatchAction<int>;
			public sealed record Handler : IActionHandler<Query>, IActionHandler<ValidAction>, IEventHandler<EventQuery>, IDocumentHandler<DocumentQuery>
			{
			    public static int Calls;
			    public static int OtherCalls;
			    public static int Constructions;
			    public Handler() => Constructions++;
			    public ValueTask HandleAsync(Query message, IMessageContext context, CancellationToken token) { Calls++; return ValueTask.CompletedTask; }
			    public ValueTask HandleAsync(ValidAction message, IMessageContext context, CancellationToken token) { OtherCalls++; return ValueTask.CompletedTask; }
			    public ValueTask HandleAsync(EventQuery message, IMessageContext context, CancellationToken token) { OtherCalls++; return ValueTask.CompletedTask; }
			    public Task HandleAsync(DocumentQuery message, IMessageContext context, CancellationToken token) { OtherCalls++; return Task.CompletedTask; }
			}
			public static class Entry
			{
			    public static async Task<int> Run(bool manual)
			    {
			        if (manual)
			        {
			            Func<Handler, Query, IMessageContext, CancellationToken, Task<int>> adapter = static async (handler, message, context, token) =>
			            { await handler.HandleAsync(message, context, token); return 42; };
			            HandlerInvokerRegistry.RegisterInvoker<Handler, Query, int>(adapter);
			        }
			        var invoker = new HandlerInvokerAot();
			        var handler = new Handler();
			        var context = new MessageContext();
			        await invoker.InvokeAsync(handler, new ValidAction(), context, CancellationToken.None);
			        await invoker.InvokeAsync(handler, new EventQuery(), context, CancellationToken.None);
			        await invoker.InvokeAsync(handler, new DocumentQuery(), context, CancellationToken.None);
			        var services = new ServiceCollection();
			        services.AddLogging();
			        __COMPOSITION__
			        using var provider = services.BuildServiceProvider();
			        provider.GetRequiredService<IHandlerRegistry>().Register(typeof(Query), typeof(Handler), true, typeof(int));
			        var before = Handler.Constructions;
			        if (!manual)
			        {
			            try { _ = provider.GetRequiredService<IDispatcher>(); }
			            catch (InvalidOperationException exception) when (exception.Message.Contains(nameof(Handler)) && exception.Message.Contains(nameof(Query)))
			            {
			                if (Handler.Constructions != before || Handler.Calls != 0) throw new InvalidOperationException("Missing plan performed effects");
			                return -Handler.OtherCalls;
			            }
			            throw new InvalidOperationException("Missing response adapter was accepted");
			        }
			        var response = await provider.GetRequiredService<IDispatcher>().DispatchAsync<Query, int>(new Query(), context, CancellationToken.None);
			        if (!response.Succeeded || response.ReturnValue != 42 || Handler.Calls != 1) throw new InvalidOperationException("Chosen response adapter failed");
			        return Handler.OtherCalls;
			    }
			}
			""";
		var composition = generatorMode == 0
			? "services.AddDispatch(); services.AddTransient<Handler>(); services.AddTransient<IActionHandler<Query>, Handler>();"
			: "services.AddDispatch(builder => builder.AddDiscoveredHandlers());";
		var generators = new List<IIncrementalGenerator>();
		if (generatorMode != 1) generators.Add(new HandlerInvokerSourceGenerator());
		if (generatorMode != 0) generators.Add(new HandlerRegistrySourceGenerator());
		var assembly = CompileConsumer(source.Replace("__COMPOSITION__", composition, StringComparison.Ordinal), generators, result =>
		{
			var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "HND003").ToArray();
			diagnostics.Length.ShouldBe(generatorMode == 2 ? 2 : 1);
			foreach (var diagnostic in diagnostics)
			{
				diagnostic.Severity.ShouldBe(DiagnosticSeverity.Info);
				diagnostic.GetMessage().ShouldContain("Handler");
				diagnostic.GetMessage().ShouldContain("Query");
				diagnostic.GetMessage().ShouldContain("int");
			}
		});
		RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
		var entry = assembly.GetType("Consumer.Entry", throwOnError: true)!;
		var invocation = (Task<int>)entry.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [registerManual])!;
		(await invocation).ShouldBe(registerManual ? 3 : -3);
	}

	private static Assembly CompileConsumer(string source, IEnumerable<IIncrementalGenerator> generators, Action<GeneratorDriverRunResult>? inspect = null)
	{
		GeneratorDriver driver = CSharpGeneratorDriver.Create(generators.Select(static generator => generator.AsSourceGenerator()));
		driver = driver.RunGeneratorsAndUpdateCompilation(CreateCompilation(source), out var output, out var diagnostics);
		diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		inspect?.Invoke(driver.GetRunResult());
		output.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		using var stream = new MemoryStream();
		output.Emit(stream).Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		stream.Position = 0;
		return AssemblyLoadContext.Default.LoadFromStream(stream);
	}

	private static CSharpCompilation CreateCompilation(string source)
	{
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
			.Append(typeof(IDispatchMessage).Assembly.Location)
			.Append(typeof(Excalibur.Dispatch.Delivery.Handlers.HandlerInvokerAot).Assembly.Location)
			.Append(typeof(Microsoft.Extensions.DependencyInjection.ServiceCollection).Assembly.Location)
			.Append(typeof(Microsoft.Extensions.DependencyInjection.ServiceDescriptor).Assembly.Location)
			.Distinct(StringComparer.Ordinal)
			.Select(static path => MetadataReference.CreateFromFile(path));
		return CSharpCompilation.Create("InvocationConsumer" + Guid.NewGuid().ToString("N"),
			[CSharpSyntaxTree.ParseText(source)], references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
	}
}
