using System.Text.Json;
using Dotwire.Api;
using Xunit;

namespace dotwire.Tests;

public class UndecryptablePayloadTests
{
    private static readonly DateTimeOffset Time = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void HistoryMessage_OmitsTheFlagForReadableMessages()
    {
        var json = JsonSerializer.Serialize(new HistoryMessage(1, Time, "a", "hi"), DotwireJsonContext.Default.HistoryMessage);

        Assert.Equal("""{"seq":1,"time":"2026-01-01T00:00:00+00:00","senderId":"a","content":"hi"}""", json);
    }

    [Fact]
    public void HistoryMessage_PlaceholderHasNullContentAndTheFlag()
    {
        var json = JsonSerializer.Serialize(new HistoryMessage(2, Time, "a", null, Undecryptable: true), DotwireJsonContext.Default.HistoryMessage);

        Assert.Equal("""{"seq":2,"time":"2026-01-01T00:00:00+00:00","senderId":"a","content":null,"undecryptable":true}""", json);
    }

    [Fact]
    public void SsePayload_PlaceholderHasNullContentAndTheFlag()
    {
        var roomId = Guid.Empty;
        var live = JsonSerializer.Serialize(new SseMessagePayload(roomId, 1, "a", Time, "hi", Replayed: false), DotwireJsonContext.Default.SseMessagePayload);
        var placeholder = JsonSerializer.Serialize(
            new SseMessagePayload(roomId, 2, "a", Time, null, Replayed: true, Undecryptable: true), DotwireJsonContext.Default.SseMessagePayload);

        Assert.DoesNotContain("undecryptable", live);
        Assert.Contains("\"content\":null", placeholder);
        Assert.Contains("\"undecryptable\":true", placeholder);
    }
}
