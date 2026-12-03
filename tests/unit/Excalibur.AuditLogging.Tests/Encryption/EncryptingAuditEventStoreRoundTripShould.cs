using System.Text;

using Excalibur.AuditLogging.Encryption;
using Excalibur.Compliance;

using Microsoft.Extensions.Options;


using Excalibur.AuditLogging;namespace Excalibur.AuditLogging.Tests.Encryption;

/// <summary>
/// Integration-style tests verifying the full encrypt/store/retrieve/decrypt round-trip
/// using InMemoryAuditStore and a fake IEncryptionProvider.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class EncryptingAuditEventStoreRoundTripShould : IDisposable
{
    private readonly InMemoryAuditStore _innerStore = new(AuditIntegrityTestStrategy.Create(), TestTenantHosts.UntenantedAuditHost());
    public void Dispose() => _innerStore.Dispose();
    private readonly IEncryptionProvider _encryption = A.Fake<IEncryptionProvider>();

    public EncryptingAuditEventStoreRoundTripShould()
    {
        // Simple XOR-style fake encryption for round-trip testing
        A.CallTo(() => _encryption.EncryptAsync(A<byte[]>._, A<EncryptionContext>._, A<CancellationToken>._))
            .ReturnsLazily((byte[] plaintext, EncryptionContext _, CancellationToken _) =>
            {
                // Simple reversible transformation for testing
                var ciphertext = new byte[plaintext.Length];
                for (var i = 0; i < plaintext.Length; i++)
                {
                    ciphertext[i] = (byte)(plaintext[i] ^ 0x42);
                }

                return Task.FromResult(new EncryptedData
                {
                    Ciphertext = ciphertext,
                    KeyId = "test-key",
                    KeyVersion = 1,
                    Algorithm = EncryptionAlgorithm.Aes256Gcm,
                    Iv = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]
                });
            });

        A.CallTo(() => _encryption.DecryptAsync(A<EncryptedData>._, A<EncryptionContext>._, A<CancellationToken>._))
            .ReturnsLazily((EncryptedData data, EncryptionContext _, CancellationToken _) =>
            {
                // Reverse the XOR transformation
                var plaintext = new byte[data.Ciphertext.Length];
                for (var i = 0; i < data.Ciphertext.Length; i++)
                {
                    plaintext[i] = (byte)(data.Ciphertext[i] ^ 0x42);
                }

                return Task.FromResult(plaintext);
            });
    }

    private EncryptingAuditEventStore CreateSut(AuditEncryptionOptions? options = null) =>
        new(
            _innerStore,
            _encryption,
            Microsoft.Extensions.Options.Options.Create(options ?? new AuditEncryptionOptions()),
            TestTenantHosts.UntenantedAuditHost());

    [Fact]
    public async Task Refuse_to_hand_back_a_stored_value_it_could_not_read_as_an_envelope()
    {
        // THE STORED VALUE IS PLANTED IN THE INNER STORE, not written through the decorator, because the
        // decorator's own write always produces a well-formed envelope. The case under test is a value that
        // is already in the store and is NOT one: corrupt, truncated, or written before encryption was
        // enabled. That is reachable by ordinary means and nothing about it is exotic.
        //
        // Base64 of the four characters "null" is the precise reachable shape, and this is narrower than
        // it first appears: a value that is not valid Base64 throws at Convert.FromBase64String, and one
        // that decodes to text which is not valid JSON throws inside the deserializer. Only the JSON literal
        // null deserializes SUCCESSFULLY to a null reference, which is the branch that used to return the
        // stored value to the caller.
        var notAnEnvelope = Convert.ToBase64String(Encoding.UTF8.GetBytes("null"));

        await _innerStore.StoreAsync(
            new AuditEvent
            {
                EventId = "evt-unreadable",
                EventType = AuditEventType.DataAccess,
                Action = "Read",
                Outcome = AuditOutcome.Success,
                Timestamp = DateTimeOffset.UtcNow,
                ActorId = notAnEnvelope,
            },
            CancellationToken.None);

        var sut = CreateSut();

        // SAFETY. The old behaviour returned the stored ciphertext as the field value, so a reader could not
        // tell a genuine audit value from an unreadable one - on the record whose entire purpose is to be
        // evidence. Failing is the only outcome that keeps those two distinguishable.
        var thrown = await Should.ThrowAsync<EncryptionException>(
            () => sut.GetByIdAsync("evt-unreadable", CancellationToken.None));

        thrown.Message.ShouldNotBeNullOrWhiteSpace();
        thrown.Message.Contains(notAnEnvelope, StringComparison.Ordinal).ShouldBeFalse(
            "the value that could not be read must not be echoed into the error either - an audit field is "
            + "sensitive whether or not we managed to decrypt it");
    }

    [Fact]
    public async Task Still_decrypt_a_well_formed_envelope_after_the_refusal_was_added()
    {
        // LIVENESS, and it is the arm that separates the fix from an over-fix: a decrypt path that threw on
        // everything would satisfy the arm above and make the store useless. Asserted through the SAME
        // surface so a refusal leaking into the supported path shows up here rather than hiding.
        var sut = CreateSut();

        await sut.StoreAsync(
            new AuditEvent
            {
                EventId = "evt-readable",
                EventType = AuditEventType.DataAccess,
                Action = "Read",
                Outcome = AuditOutcome.Success,
                Timestamp = DateTimeOffset.UtcNow,
                ActorId = "sensitive-user@example.com",
            },
            CancellationToken.None);

        var retrieved = await sut.GetByIdAsync("evt-readable", CancellationToken.None);

        retrieved.ShouldNotBeNull();
        retrieved.ActorId.ShouldBe("sensitive-user@example.com");
    }

    [Fact]
    public async Task Round_trip_actor_id_through_encrypt_store_decrypt()
    {
        var sut = CreateSut();
        var original = new AuditEvent
        {
            EventId = "evt-rt1",
            EventType = AuditEventType.DataAccess,
            Action = "Read",
            Outcome = AuditOutcome.Success,
            Timestamp = DateTimeOffset.UtcNow,
            ActorId = "sensitive-user@example.com",
            IpAddress = "192.168.1.100"
        };

        await sut.StoreAsync(original, CancellationToken.None);

        var retrieved = await sut.GetByIdAsync("evt-rt1", CancellationToken.None);

        retrieved.ShouldNotBeNull();
        retrieved.ActorId.ShouldBe("sensitive-user@example.com");
        retrieved.IpAddress.ShouldBe("192.168.1.100");
    }

    [Fact]
    public async Task Round_trip_all_encrypted_fields()
    {
        var options = new AuditEncryptionOptions
        {
            EncryptActorId = true,
            EncryptIpAddress = true,
            EncryptReason = true,
            EncryptUserAgent = true
        };
        var sut = CreateSut(options);

        var original = new AuditEvent
        {
            EventId = "evt-rt2",
            EventType = AuditEventType.Security,
            Action = "KeyRotation",
            Outcome = AuditOutcome.Success,
            Timestamp = DateTimeOffset.UtcNow,
            ActorId = "admin@corp.com",
            IpAddress = "10.0.0.1",
            Reason = "Scheduled rotation",
            UserAgent = "AdminTool/2.0"
        };

        await sut.StoreAsync(original, CancellationToken.None);
        var retrieved = await sut.GetByIdAsync("evt-rt2", CancellationToken.None);

        retrieved.ShouldNotBeNull();
        retrieved.ActorId.ShouldBe("admin@corp.com");
        retrieved.IpAddress.ShouldBe("10.0.0.1");
        retrieved.Reason.ShouldBe("Scheduled rotation");
        retrieved.UserAgent.ShouldBe("AdminTool/2.0");
    }

    [Fact]
    public async Task Preserve_non_encrypted_fields()
    {
        var sut = CreateSut();
        var timestamp = DateTimeOffset.UtcNow;

        var original = new AuditEvent
        {
            EventId = "evt-rt3",
            EventType = AuditEventType.Authentication,
            Action = "Login",
            Outcome = AuditOutcome.Failure,
            Timestamp = timestamp,
            ActorId = "user-1",
            ResourceId = "login-page",
            ResourceType = "Page",
            CorrelationId = "corr-123",
            SessionId = "sess-456"
        };

        await sut.StoreAsync(original, CancellationToken.None);
        var retrieved = await sut.GetByIdAsync("evt-rt3", CancellationToken.None);

        retrieved.ShouldNotBeNull();
        retrieved.EventType.ShouldBe(AuditEventType.Authentication);
        retrieved.Action.ShouldBe("Login");
        retrieved.Outcome.ShouldBe(AuditOutcome.Failure);
        retrieved.ResourceId.ShouldBe("login-page");
        retrieved.ResourceType.ShouldBe("Page");
        retrieved.CorrelationId.ShouldBe("corr-123");
        retrieved.SessionId.ShouldBe("sess-456");
    }

    [Fact]
    public async Task Round_trip_query_with_decryption()
    {
        var sut = CreateSut();

        for (var i = 0; i < 3; i++)
        {
            await sut.StoreAsync(new AuditEvent
            {
                EventId = $"evt-rq{i}",
                EventType = AuditEventType.DataAccess,
                Action = "Read",
                Outcome = AuditOutcome.Success,
                Timestamp = DateTimeOffset.UtcNow.AddMinutes(i),
                ActorId = $"user-{i}",
                IpAddress = $"10.0.0.{i}"
            }, CancellationToken.None);
        }

        var results = (await sut.QueryAsync(new AuditQuery(), CancellationToken.None)).Records;

        results.Count.ShouldBe(3);
        for (var i = 0; i < 3; i++)
        {
            var evt = results.First(e => e.EventId == $"evt-rq{i}");
            evt.ActorId.ShouldBe($"user-{i}");
            evt.IpAddress.ShouldBe($"10.0.0.{i}");
        }
    }

    [Fact]
    public async Task Round_trip_get_last_event_with_decryption()
    {
        var sut = CreateSut();

        await sut.StoreAsync(new AuditEvent
        {
            EventId = "evt-last-rt",
            EventType = AuditEventType.DataAccess,
            Action = "Read",
            Outcome = AuditOutcome.Success,
            Timestamp = DateTimeOffset.UtcNow,
            ActorId = "last-actor@company.com",
            IpAddress = "172.16.0.1"
        }, CancellationToken.None);

        var result = await sut.GetLastEventAsync(CancellationToken.None);

        result.ShouldNotBeNull();
        result.ActorId.ShouldBe("last-actor@company.com");
        result.IpAddress.ShouldBe("172.16.0.1");
    }
}
