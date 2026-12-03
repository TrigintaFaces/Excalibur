using Excalibur.Dispatch.Transport;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Messaging;

/// <summary>
/// A transport reports a successful send by the message's identifier, and a success with no identifier cannot
/// be constructed. So a message with no identifier must be refused BEFORE it can be sent: refused afterwards,
/// it would have reached the broker and been reported as failed, and a retry would send it twice.
/// </summary>
[Trait("Category", "Unit")]
public sealed class TransportMessageIdShould
{
	[Fact]
	public void Start_with_a_generated_identifier() =>
		new TransportMessage().Id.ShouldNotBeNullOrEmpty();

	[Theory]
	[InlineData("")]
	[InlineData(null)]
	public void Refuse_a_missing_identifier_when_it_is_assigned(string? id) =>
		Should.Throw<ArgumentException>(() => new TransportMessage { Id = id! });

	[Fact]
	public void Keep_an_assigned_identifier()
	{
		var message = new TransportMessage { Id = "order-42" };

		message.Id.ShouldBe("order-42");
		SendResult.Success(message.Id).MessageId.ShouldBe("order-42");
	}
}
