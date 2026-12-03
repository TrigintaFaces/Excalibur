// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using Excalibur.Compliance;
using Excalibur.Compliance.Configuration;
using Excalibur.Compliance.CryptoShredding;
using Excalibur.Compliance.Encryption;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Encryption.Decorators;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Encryption;

[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
[Trait("Pattern", "Regression")]
public sealed class EncryptingEventStoreValidationShould
{
    public static IEnumerable<TheoryDataRow<EncryptionMode, bool, string, string?, bool>> InvalidArguments()
    {
        foreach (var mode in Enum.GetValues<EncryptionMode>())
        foreach (var transactional in new[] { false, true })
        foreach (var canceled in new[] { false, true })
        {
            foreach (var parameter in new[] { "aggregateId", "aggregateType" })
            foreach (var value in new[] { null, "", " " })
            {
                yield return new(mode, transactional, parameter, value, canceled);
            }
            yield return new(mode, transactional, "events", null, canceled);
        }
    }

    [Theory]
    [MemberData(nameof(InvalidArguments))]
    public async Task RejectInvalidArgumentsBeforeEncryption(EncryptionMode mode, bool transactional, string parameter, string? value, bool canceled)
    {
        var fixture = new Fixture(mode);
        var error = await Should.ThrowAsync<ArgumentException>(() => fixture.Append(
            transactional,
            parameter == "aggregateId" ? value! : "aggregate",
            parameter == "aggregateType" ? value! : "Order",
            parameter == "events" ? null! : [fixture.Event],
            static (_, _) => ValueTask.CompletedTask,
            new CancellationToken(canceled)));

        error.ParamName.ShouldBe(parameter);
        error.GetType().ShouldBe(value is null ? typeof(ArgumentNullException) : typeof(ArgumentException));
        fixture.AssertUntouched();
    }

    [Theory]
    [InlineData(EncryptionMode.EncryptAndDecrypt)]
    [InlineData(EncryptionMode.EncryptNewDecryptAll)]
    [InlineData(EncryptionMode.DecryptOnlyWritePlaintext)]
    [InlineData(EncryptionMode.DecryptOnlyReadOnly)]
    [InlineData(EncryptionMode.Disabled)]
    public async Task RejectMissingStagingCallbackBeforeEncryption(EncryptionMode mode)
    {
        foreach (var canceled in new[] { false, true })
        {
            var fixture = new Fixture(mode);
            var error = await Should.ThrowAsync<ArgumentNullException>(() => fixture.Append(
                true, "aggregate", "Order", [fixture.Event], null!, new CancellationToken(canceled)));
            error.ParamName.ShouldBe("stageOutbox");
            fixture.AssertUntouched();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PropagateCancellationBeforeEncryptionInEveryMode(bool transactional)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        foreach (var mode in Enum.GetValues<EncryptionMode>())
        {
            var fixture = new Fixture(mode);
            var error = await Should.ThrowAsync<OperationCanceledException>(() => fixture.Append(
                transactional, "aggregate", "Order", [fixture.Event],
                static (_, _) => ValueTask.CompletedTask, cancellation.Token));
            error.CancellationToken.ShouldBe(cancellation.Token);
            fixture.AssertUntouched();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncryptAndForwardValidCalls(bool transactional)
    {
        var fixture = new Fixture(EncryptionMode.EncryptAndDecrypt);
        await fixture.Append(transactional, "aggregate", "Order", [fixture.Event],
            static (_, _) => ValueTask.CompletedTask, CancellationToken.None);
        Fake.GetCalls(fixture.FieldEncryptor).Count(call => call.Method.Name == "EncryptAsync").ShouldBe(1);
        var target = transactional ? (object)fixture.Transactional : fixture.Inner;
        var append = Fake.GetCalls(target).Single(call => call.Method.Name.StartsWith("Append", StringComparison.Ordinal));

        // The ciphertext is in the bytes that reach the store; the caller's event object is left as raised.
        var written = ((IEnumerable<EventData>)append.Arguments[2]!).ShouldHaveSingleItem();
        Fixture.Serializer.DeserializeEvent(written.Data.ToArray(), typeof(SubjectEvent)).ShouldBeOfType<SubjectEvent>()
            .Email.ShouldNotBe(SubjectEvent.Plaintext);
        fixture.Event.Email.ShouldBe(SubjectEvent.Plaintext);
    }

    private sealed class Fixture
    {
        internal readonly IEventStore Inner = A.Fake<IEventStore>();
        internal readonly ITransactionalEventStore Transactional = A.Fake<ITransactionalEventStore>();
        internal readonly IFieldEncryptor FieldEncryptor = A.Fake<IFieldEncryptor>();
        internal static readonly IEventSerializer Serializer = TestEventSerializer.For(typeof(SubjectEvent));
        internal readonly SubjectEvent Event = new();
        private readonly EncryptingEventStoreDecorator _decorator;

        internal Fixture(EncryptionMode mode)
        {
            A.CallTo(() => Inner.GetService(typeof(ITransactionalEventStore))).Returns(Transactional);
            A.CallTo(() => FieldEncryptor.EncryptAsync("subject", A<RetentionScope>._,
                A<ReadOnlyMemory<byte>>._, A<CancellationToken>._)).Returns(new EncryptedData
                {
                    Ciphertext = [9, 9, 9], KeyId = "key", KeyVersion = 1,
                    Algorithm = EncryptionAlgorithm.Aes256Gcm, Iv = new byte[12]
                });
            _decorator = new EncryptingEventStoreDecorator(Inner, A.Fake<IEncryptionProviderRegistry>(),
                new SubjectFieldCryptor(FieldEncryptor), Serializer,
                Options.Create(new EncryptionOptions { Mode = mode }), UntenantedContext.Instance);
        }

        internal async Task Append(bool transactional, string id, string type, IEnumerable<IDomainEvent> events,
            Func<IDbTransaction, CancellationToken, ValueTask> stage, CancellationToken cancellationToken)
        {
            if (transactional)
            {
                var capability = (ITransactionalEventStore)_decorator.GetService(typeof(ITransactionalEventStore))!;
                await capability.AppendWithOutboxStagingAsync(id, type, events.ToEventData(id, type), -1, stage, cancellationToken);
            }
            else
            {
                await _decorator.AppendAsync(id, type, events.ToEventData(id, type), -1, cancellationToken);
            }
        }

        internal void AssertUntouched()
        {
            Event.Email.ShouldBe(SubjectEvent.Plaintext);
            Fake.GetCalls(FieldEncryptor).ShouldBeEmpty();
            Fake.GetCalls(Inner).ShouldNotContain(call => call.Method.Name == "AppendAsync");
            Fake.GetCalls(Transactional).ShouldNotContain(call => call.Method.Name == "AppendWithOutboxStagingAsync");
        }
    }

    [MessageName("Test.Validation.SubjectEvent")]
    private sealed record SubjectEvent : IDomainEvent
    {
        internal const string Plaintext = "subject@example.test";
        public string EventId { get; init; } = "event";
        public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UnixEpoch;
        public IDictionary<string, object>? Metadata { get; init; }
        [DataSubjectId] public string SubjectId { get; init; } = "subject";
        [PersonalData] public string Email { get; set; } = Plaintext;
    }
}
