// Functional tests for MessageSigningMiddleware — incoming verification, outgoing signing, disabled bypass, tenant override

using System.Globalization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Routing;
using Excalibur.Security;

#pragma warning disable CA2012

namespace Excalibur.Dispatch.Security.Tests.Security.Functional;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Security)]
public sealed class MessageSigningMiddlewareFunctionalShould
{
    private static MessageSigningMiddleware CreateMiddleware(
        IMessageSigningService? signingService = null,
        SigningOptions? opts = null)
    {
        signingService ??= A.Fake<IMessageSigningService>();
        opts ??= new SigningOptions
        {
            Enabled = true,
            DefaultAlgorithm = SigningAlgorithm.HMACSHA256,
            DefaultKeyId = "default-key",
            RequireValidSignature = true,
        };

        return new MessageSigningMiddleware(
            signingService,
            Microsoft.Extensions.Options.Options.Create(opts),
            NullLogger<MessageSigningMiddleware>.Instance);
    }

    // "Incoming" marks the context as received (the pipeline's typed direction, plus the signing time and
    // nonce a sender transmits); "Outgoing" routes it to a transport endpoint. Neither is an Items entry,
    // because direction never comes from anything a sender can write.
    private static (IDispatchMessage Message, IMessageContext Context, IDictionary<string, object> Items, DispatchRequestDelegate Next, IMessageResult SuccessResult)
        CreatePipelineFakes(string? direction = null, string? existingSignature = null)
    {
        var message = A.Fake<IDispatchMessage>();
        var context = CreateContext(direction);
        var items = context.Items;

        if (existingSignature != null)
        {
            items["MessageSignature"] = existingSignature;
        }

        var successResult = A.Fake<IMessageResult>();
        A.CallTo(() => successResult.Succeeded).Returns(true);

        DispatchRequestDelegate next = (msg, ctx, ct) => new ValueTask<IMessageResult>(successResult);

        return (message, context, items, next, successResult);
    }

    private static MessageContext CreateContext(string? direction)
    {
        var context = new MessageContext();
        if (direction == "Incoming")
        {
            context.SetMessageDirection(MessageDirection.Inbound);
            context.Items["SignedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            context.Items["SignatureNonce"] = "nonce";
        }
        else if (direction == "Outgoing")
        {
            context.GetOrCreateRoutingFeature().RoutingDecision = RoutingDecision.Success("rabbitmq", ["rabbitmq"]);
        }

        return context;
    }

    [Fact]
    public async Task PassThroughWhenDisabled()
    {
        var middleware = CreateMiddleware(opts: new SigningOptions { Enabled = false });
        var (message, context, _, next, successResult) = CreatePipelineFakes();

        var result = await middleware.InvokeAsync(message, context, next, CancellationToken.None);

        result.ShouldBe(successResult);
    }

    [Fact]
    public async Task SignOutgoingMessageBeforeItIsSent()
    {
        var signingService = A.Fake<IMessageSigningService>();
        SigningContext? signedWith = null;
        A.CallTo(() => signingService.SignMessageAsync(A<string>._, A<SigningContext>._, A<CancellationToken>._))
            .Invokes((string _, SigningContext ctx, CancellationToken _) => signedWith = ctx)
            .Returns("test-signature-base64");

        var middleware = CreateMiddleware(signingService);
        var (message, context, items, next, _) = CreatePipelineFakes(direction: "Outgoing");

        var result = await middleware.InvokeAsync(message, context, next, CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        // Verify signing was called
        A.CallTo(() => signingService.SignMessageAsync(A<string>._, A<SigningContext>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();

        // The signature and the EXACT signing time it authenticates travel as propagated items, which is what a
        // transport writes as headers. The algorithm does not travel: the receiver chooses it.
        context.GetPropagatedItem("MessageSignature").ShouldBe("test-signature-base64");
        context.GetPropagatedItem("SignedAt").ShouldBe(
            signedWith!.SignedAt!.Value.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        context.GetPropagatedItem("SignatureNonce").ShouldNotBeNullOrEmpty();
        items.ContainsKey("SignatureAlgorithm").ShouldBeFalse();
    }

    [Fact]
    public async Task VerifyIncomingMessageSignature()
    {
        var signingService = A.Fake<IMessageSigningService>();
        A.CallTo(() => signingService.VerifySignatureAsync(A<string>._, A<string>._, A<SigningContext>._, A<CancellationToken>._))
            .Returns(true);

        var middleware = CreateMiddleware(signingService);
        var (message, context, _, next, successResult) = CreatePipelineFakes(direction: "Incoming", existingSignature: "valid-sig");

        var result = await middleware.InvokeAsync(message, context, next, CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        A.CallTo(() => signingService.VerifySignatureAsync(A<string>._, A<string>._, A<SigningContext>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task RejectIncomingMessageWithInvalidSignature()
    {
        var signingService = A.Fake<IMessageSigningService>();
        A.CallTo(() => signingService.VerifySignatureAsync(A<string>._, A<string>._, A<SigningContext>._, A<CancellationToken>._))
            .Returns(false);

        var middleware = CreateMiddleware(signingService, new SigningOptions
        {
            Enabled = true,
            RequireValidSignature = true,
            DefaultAlgorithm = SigningAlgorithm.HMACSHA256,
            DefaultKeyId = "key",
        });
        var (message, context, _, next, _) = CreatePipelineFakes(direction: "Incoming", existingSignature: "bad-sig");

        var result = await middleware.InvokeAsync(message, context, next, CancellationToken.None);

        result.Succeeded.ShouldBeFalse();
    }

    [Fact]
    public async Task RejectIncomingMessageWithMissingSignatureWhenRequired()
    {
        var signingService = A.Fake<IMessageSigningService>();
        var middleware = CreateMiddleware(signingService, new SigningOptions
        {
            Enabled = true,
            RequireValidSignature = true,
            DefaultAlgorithm = SigningAlgorithm.HMACSHA256,
            DefaultKeyId = "key",
        });
        // Incoming message with no signature
        var (message, context, _, next, _) = CreatePipelineFakes(direction: "Incoming");

        var result = await middleware.InvokeAsync(message, context, next, CancellationToken.None);

        result.Succeeded.ShouldBeFalse();
    }

    [Fact]
    public async Task AllowIncomingMessageWithMissingSignatureWhenNotRequired()
    {
        var signingService = A.Fake<IMessageSigningService>();
        var middleware = CreateMiddleware(signingService, new SigningOptions
        {
            Enabled = true,
            RequireValidSignature = false,
            DefaultAlgorithm = SigningAlgorithm.HMACSHA256,
            DefaultKeyId = "key",
        });
        var (message, context, _, next, successResult) = CreatePipelineFakes(direction: "Incoming");

        var result = await middleware.InvokeAsync(message, context, next, CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task SignOutgoingMessageBeforeTheSend_EvenWhenTheSendFails()
    {
        var signingService = A.Fake<IMessageSigningService>();

        var middleware = CreateMiddleware(signingService);

        var message = A.Fake<IDispatchMessage>();
        var context = CreateContext("Outgoing");

        var failedResult = A.Fake<IMessageResult>();
        A.CallTo(() => failedResult.Succeeded).Returns(false);
        DispatchRequestDelegate next = (msg, ctx, ct) => new ValueTask<IMessageResult>(failedResult);

        var result = await middleware.InvokeAsync(message, context, next, CancellationToken.None);

        result.Succeeded.ShouldBeFalse();
        // The signature must exist before the transport sends, so it is produced whatever the send then does
        A.CallTo(() => signingService.SignMessageAsync(A<string>._, A<SigningContext>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task HandleSigningExceptionGracefully()
    {
        var signingService = A.Fake<IMessageSigningService>();
        A.CallTo(() => signingService.SignMessageAsync(A<string>._, A<SigningContext>._, A<CancellationToken>._))
            .ThrowsAsync(new SigningException("Key not found"));

        var middleware = CreateMiddleware(signingService);
        var (message, context, _, next, _) = CreatePipelineFakes(direction: "Outgoing");

        var result = await middleware.InvokeAsync(message, context, next, CancellationToken.None);

        result.Succeeded.ShouldBeFalse();
    }

    [Fact]
    public void HaveCorrectStage()
    {
        var middleware = CreateMiddleware();
        middleware.Stage.ShouldBe(DispatchMiddlewareStage.Validation);
    }

    [Fact]
    public void HaveCorrectApplicableMessageKinds()
    {
        var middleware = CreateMiddleware();
        middleware.ApplicableMessageKinds.ShouldBe(MessageKinds.All);
    }

    [Fact]
    public async Task ThrowOnNullMessage()
    {
        var middleware = CreateMiddleware();
        var (_, context, _, next, _) = CreatePipelineFakes();

        await Should.ThrowAsync<ArgumentNullException>(async () =>
            await middleware.InvokeAsync(null!, context, next, CancellationToken.None));
    }

    [Fact]
    public async Task ThrowOnNullContext()
    {
        var middleware = CreateMiddleware();
        var (message, _, _, next, _) = CreatePipelineFakes();

        await Should.ThrowAsync<ArgumentNullException>(async () =>
            await middleware.InvokeAsync(message, null!, next, CancellationToken.None));
    }

    [Fact]
    public async Task ThrowOnNullNextDelegate()
    {
        var middleware = CreateMiddleware();
        var (message, context, _, _, _) = CreatePipelineFakes();

        await Should.ThrowAsync<ArgumentNullException>(async () =>
            await middleware.InvokeAsync(message, context, null!, CancellationToken.None));
    }

    [Fact]
    public async Task UseTenantAlgorithmOverrideForSigningContext()
    {
        var signingService = A.Fake<IMessageSigningService>();
        A.CallTo(() => signingService.SignMessageAsync(A<string>._, A<SigningContext>._, A<CancellationToken>._))
            .Returns("sig");

        var signingOptions = new SigningOptions
        {
            Enabled = true,
            DefaultAlgorithm = SigningAlgorithm.HMACSHA256,
            DefaultKeyId = "key",
        };
        signingOptions.TenantAlgorithms["premium-tenant"] = SigningAlgorithm.HMACSHA512;
        var middleware = CreateMiddleware(signingService, signingOptions);

        var message = A.Fake<IDispatchMessage>();
        var context = CreateContext("Outgoing");
        context.GetOrCreateIdentityFeature().TenantId = "premium-tenant";

        var successResult = A.Fake<IMessageResult>();
        A.CallTo(() => successResult.Succeeded).Returns(true);
        DispatchRequestDelegate next = (msg, ctx, ct) => new ValueTask<IMessageResult>(successResult);

        await middleware.InvokeAsync(message, context, next, CancellationToken.None);

        // Verify signing was called with SHA512 for the premium tenant
        A.CallTo(() => signingService.SignMessageAsync(
            A<string>._,
            A<SigningContext>.That.Matches(sc => sc.Algorithm == SigningAlgorithm.HMACSHA512),
            A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }
}
