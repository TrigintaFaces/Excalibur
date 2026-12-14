// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Excalibur.Compliance;

namespace Excalibur.Compliance.Tests.Encryption;

[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
[Trait("Pattern", "Encryption")]
public sealed class EncryptedEnvelopeFramingShould
{
	// A frozen stored body, independent of both the frame writer and generated serializer.
	private const string LegacyBody = "{\"Ciphertext\":\"AQID\",\"KeyId\":\"key-legacy\",\"KeyVersion\":7,\"KeyGeneration\":\"generation-retained\",\"FormatVersion\":2,\"Algorithm\":0,\"Iv\":\"BAUG\",\"EncryptedAt\":\"2026-01-02T03:04:05+00:00\",\"TenantId\":\"tenant-retained\"}";

	[Fact]
	public void Copy_the_body_into_the_current_frame_without_mutating_or_sharing_it()
	{
		var body = Encoding.UTF8.GetBytes(LegacyBody);
		var stored = EncryptedData.WrapEnvelope(body);
		stored[..6].ShouldBe(new byte[] { 0x45, 0x58, 0x43, 0x52, 0x00, 0x01 });
		body.ShouldBe(Encoding.UTF8.GetBytes(LegacyBody));
		body[0] = 0xFF;
		EncryptedData.UnwrapEnvelope(stored).ToArray().ShouldBe(Encoding.UTF8.GetBytes(LegacyBody));
		EncryptedData.TryParse(stored, out var envelope).ShouldBeTrue();
		envelope.ShouldNotBeNull();
		envelope.KeyGeneration.ShouldBe("generation-retained");
	}

	[Fact]
	public void Reject_an_empty_body_before_writing_a_frame()
	{
		Should.Throw<ArgumentException>(() => EncryptedData.WrapEnvelope([])).ParamName.ShouldBe("body");
	}

	[Fact]
	public void Leave_body_validation_to_the_consumer_serializer()
	{
		byte[] body = [0xFF, 0x00, 0x12];
		var stored = EncryptedData.WrapEnvelope(body);
		EncryptedData.UnwrapEnvelope(stored).ToArray().ShouldBe(body);
		EncryptedData.TryParse(stored, out var envelope).ShouldBeFalse();
		envelope.ShouldBeNull();
	}

	[Fact]
	public void Read_the_versioned_frame_without_changing_its_body()
	{
		var body = Encoding.UTF8.GetBytes(LegacyBody);
		byte[] stored = [0x45, 0x58, 0x43, 0x52, 0x00, 0x01, .. body];

		EncryptedData.UnwrapEnvelope(stored).ToArray().ShouldBe(body);
	}

	[Fact]
	public void Read_generation_metadata_through_the_public_parser_from_a_versioned_frame()
	{
		byte[] stored = [0x45, 0x58, 0x43, 0x52, 0x00, 0x01, .. Encoding.UTF8.GetBytes(LegacyBody)];

		EncryptedData.TryParse(stored, out var envelope).ShouldBeTrue();
		envelope.ShouldNotBeNull();
		envelope.KeyGeneration.ShouldBe("generation-retained");
		envelope.KeyId.ShouldBe("key-legacy");
		envelope.KeyVersion.ShouldBe(7);
		envelope.TenantId.ShouldBe("tenant-retained");
		envelope.Ciphertext.ShouldBe(new byte[] { 1, 2, 3 });
	}

	[Theory]
	[InlineData(0)]
	[InlineData(2)]
	[InlineData(255)]
	public void Recognize_but_refuse_an_unsupported_frame_version(int version)
	{
		byte[] stored = [0x45, 0x58, 0x43, 0x52, 0x00, (byte)version, .. Encoding.UTF8.GetBytes(LegacyBody)];

		EncryptedData.IsFieldEncrypted(stored).ShouldBeTrue();
		Should.Throw<EncryptionException>(() => EncryptedData.UnwrapEnvelope(stored).ToArray());
		EncryptedData.TryParse(stored, out var envelope).ShouldBeFalse();
		envelope.ShouldBeNull();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Recognize_but_refuse_a_truncated_versioned_header_or_missing_body(bool includeVersion)
	{
		byte[] stored = includeVersion
			? [0x45, 0x58, 0x43, 0x52, 0x00, 0x01]
			: [0x45, 0x58, 0x43, 0x52, 0x00];

		EncryptedData.IsFieldEncrypted(stored).ShouldBeTrue();
		Should.Throw<EncryptionException>(() => EncryptedData.UnwrapEnvelope(stored).ToArray());
		EncryptedData.TryParse(stored, out var envelope).ShouldBeFalse();
		envelope.ShouldBeNull();
	}

	[Theory]
	[InlineData("")]
	[InlineData(" ")]
	[InlineData("\t")]
	[InlineData("\n")]
	[InlineData("\r")]
	public void Keep_valid_legacy_frames_readable_permanently_including_json_whitespace(string whitespace)
	{
		var body = Encoding.UTF8.GetBytes(whitespace + LegacyBody);
		byte[] stored = [0x45, 0x58, 0x43, 0x52, .. body];

		EncryptedData.UnwrapEnvelope(stored).ToArray().ShouldBe(body);
		EncryptedData.TryParse(stored, out var envelope).ShouldBeTrue();
		envelope.ShouldNotBeNull();
		envelope.KeyGeneration.ShouldBe("generation-retained");
		envelope.FormatVersion.ShouldBe(2);
	}
}
