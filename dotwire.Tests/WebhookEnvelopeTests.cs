using System.Security.Cryptography;
using Dotwire.Nats;
using Xunit;

namespace dotwire.Tests;

public class WebhookEnvelopeTests
{
    private static readonly byte[] Secret = RandomNumberGenerator.GetBytes(32);
    private static readonly byte[] Json = """{"roomId":"r","content":"hi"}"""u8.ToArray();
    private const long Timestamp = 1_800_000_000;

    [Fact]
    public void Request_RoundTrips_InTheV1Layout()
    {
        var envelope = WebhookEnvelope.SealRequest(Secret, "presend", Timestamp, Json);

        Assert.Equal(1 + 32 + Json.Length + 16, envelope.Length);
        Assert.Equal(0x01, envelope[0]);
        Assert.Equal(Json, WebhookEnvelope.OpenRequest(Secret, "presend", Timestamp, envelope));
    }

    [Fact]
    public void Request_SealedTwice_UsesTwoSalts() =>
        Assert.NotEqual(
            WebhookEnvelope.SaltOf(WebhookEnvelope.SealRequest(Secret, "presend", Timestamp, Json)),
            WebhookEnvelope.SaltOf(WebhookEnvelope.SealRequest(Secret, "presend", Timestamp, Json)));

    [Theory]
    [InlineData("postsend", Timestamp)]
    [InlineData("presend", Timestamp + 1)]
    public void Request_WithAnotherEventOrTimestamp_DoesNotOpen(string eventName, long timestamp)
    {
        var envelope = WebhookEnvelope.SealRequest(Secret, "presend", Timestamp, Json);

        Assert.Null(WebhookEnvelope.OpenRequest(Secret, eventName, timestamp, envelope));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(40)]
    [InlineData(-1)]
    public void Request_WithOneFlippedBit_DoesNotOpen(int index)
    {
        var envelope = WebhookEnvelope.SealRequest(Secret, "presend", Timestamp, Json);
        envelope[index < 0 ? envelope.Length + index : index] ^= 1;

        Assert.Null(WebhookEnvelope.OpenRequest(Secret, "presend", Timestamp, envelope));
    }

    [Fact]
    public void Request_WithAnotherSecret_DoesNotOpen() =>
        Assert.Null(WebhookEnvelope.OpenRequest(
            RandomNumberGenerator.GetBytes(32), "presend", Timestamp,
            WebhookEnvelope.SealRequest(Secret, "presend", Timestamp, Json)));

    [Fact]
    public void Reply_OpensOnlyForTheRequestItWasSealedFor()
    {
        var requestA = WebhookEnvelope.SealRequest(Secret, "presend", Timestamp, Json);
        var requestB = WebhookEnvelope.SealRequest(Secret, "presend", Timestamp, Json);
        var reply = WebhookEnvelope.SealReply(Secret, Timestamp, WebhookEnvelope.SaltOf(requestA), """{"allow":true}"""u8);

        Assert.NotNull(WebhookEnvelope.OpenReply(Secret, Timestamp, WebhookEnvelope.SaltOf(requestA), reply));
        Assert.Null(WebhookEnvelope.OpenReply(Secret, Timestamp, WebhookEnvelope.SaltOf(requestB), reply));
    }

    [Fact]
    public void ARequestEnvelope_IsNotAValidReply()
    {
        var request = WebhookEnvelope.SealRequest(Secret, "presend", Timestamp, Json);

        Assert.Null(WebhookEnvelope.OpenReply(Secret, Timestamp, WebhookEnvelope.SaltOf(request), request));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x02, 1, 2, 3 })]
    public void ShortOrWrongVersion_DoesNotOpen(byte[] envelope) =>
        Assert.Null(WebhookEnvelope.OpenRequest(Secret, "presend", Timestamp, envelope));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("s3cret")]
    [InlineData("AAAA")]
    public void DecodeSecret_RefusesMissingInvalidOrShort_WithoutEchoingIt(string? secret)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => WebhookEnvelope.DecodeSecret(secret, "Dotwire:Webhooks:Secret"));

        Assert.Contains("Dotwire:Webhooks:Secret", ex.Message);
        if (!string.IsNullOrEmpty(secret))
            Assert.DoesNotContain(secret, ex.Message);
    }

    [Fact]
    public void DecodeSecret_Accepts32RandomBytes() =>
        Assert.Equal(32, WebhookEnvelope.DecodeSecret(Convert.ToBase64String(Secret), "x").Length);
}