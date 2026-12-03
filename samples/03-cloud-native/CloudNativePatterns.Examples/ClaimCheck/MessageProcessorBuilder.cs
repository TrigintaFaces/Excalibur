// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

namespace Excalibur.Dispatch.CloudNativePatterns.Examples.ClaimCheck;

public class MessageProcessorBuilder
{
	public MessageProcessorBuilder UseSerializer(object serializer) => this;

	public MessageProcessorBuilder UseMiddleware<T>() => this;

	public IMessageProcessor Build() => new MockProcessor();

	private class MockProcessor : IMessageProcessor
	{
	}
}
