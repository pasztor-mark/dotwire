using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace dotwire.Tests;

public static class TestTickets
{
    public const string Secret = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";

    public static string Exchange(WebApplicationFactory<Program> app, string token) =>
        ExchangeAsync(app, token).GetAwaiter().GetResult();

    public static async Task<string> ExchangeAsync(WebApplicationFactory<Program> app, string token, CancellationToken ct = default)
    {
        using var client = app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/realtime/ticket");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return body.GetProperty("ticket").GetString()!;
    }
}
