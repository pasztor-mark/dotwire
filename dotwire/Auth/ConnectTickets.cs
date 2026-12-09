using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dotwire.Api;
using Dotwire.Nats;

namespace Dotwire.Auth;

public sealed record ConnectTicketClaims(
    string Sub, string Role,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Actor,
    long Iat, long Exp, long Tex);

public enum ConnectTicketFailure { None, Invalid, Expired, Replayed, StoreFull }

public sealed class ConnectTickets(byte[] secret, TimeProvider time, int clockSkewSeconds, int maxRedeemed = ConnectTickets.MaxRedeemed)
{
    public const string Prefix = "dwt1.";
    public const int LifetimeSeconds = 30;
    public const int MaxRedeemed = 262_144;

    private static ReadOnlySpan<byte> Info => "dotwire/ticket/v1"u8;
    private static readonly byte[] Aad = Encoding.ASCII.GetBytes("dotwire-ticket-v1");

    private readonly ConcurrentDictionary<Guid, long> _redeemed = new();
    private int _redeemedCount;
    private long _lastSweep = long.MinValue;

    public static bool IsTicket(string? credential) =>
        credential is not null && credential.StartsWith(Prefix, StringComparison.Ordinal);

    public string Issue(string sub, string role, string? actor, long iat, long exp)
    {
        var tex = Math.Min(Now() + LifetimeSeconds, exp);
        var json = JsonSerializer.SerializeToUtf8Bytes(
            new ConnectTicketClaims(sub, role, actor, iat, exp, tex), DotwireJsonContext.Default.ConnectTicketClaims);
        return Prefix + Base64Url.EncodeToString(WebhookEnvelope.Seal(secret, Info, Aad, json));
    }

    public ConnectTicketClaims? Redeem(string ticket, out ConnectTicketFailure failure)
    {
        failure = ConnectTicketFailure.Invalid;
        if (!IsTicket(ticket))
            return null;

        byte[] envelope;
        try
        {
            envelope = Base64Url.DecodeFromChars(ticket.AsSpan(Prefix.Length));
        }
        catch (FormatException)
        {
            return null;
        }

        var json = WebhookEnvelope.Open(secret, Info, Aad, envelope);
        if (json is null)
            return null;

        ConnectTicketClaims? claims;
        try
        {
            claims = JsonSerializer.Deserialize(json, DotwireJsonContext.Default.ConnectTicketClaims);
        }
        catch (JsonException)
        {
            return null;
        }

        if (claims is null
            || !IdValidation.IsValid(claims.Sub)
            || claims.Role is not ("member" or "auditor" or "admin")
            || (claims.Actor is not null && !IdValidation.IsValid(claims.Actor)))
            return null;

        var now = Now();
        var rememberUntil = claims.Tex + clockSkewSeconds;
        if (now > rememberUntil)
        {
            failure = ConnectTicketFailure.Expired;
            return null;
        }

        var id = new Guid(envelope.AsSpan(1, 16));
        if (_redeemed.ContainsKey(id))
        {
            failure = ConnectTicketFailure.Replayed;
            return null;
        }

        if (Interlocked.Increment(ref _redeemedCount) > maxRedeemed)
        {
            Sweep(now);
            if (Volatile.Read(ref _redeemedCount) > maxRedeemed)
            {
                Interlocked.Decrement(ref _redeemedCount);
                failure = ConnectTicketFailure.StoreFull;
                return null;
            }
        }

        if (!_redeemed.TryAdd(id, rememberUntil))
        {
            Interlocked.Decrement(ref _redeemedCount);
            failure = ConnectTicketFailure.Replayed;
            return null;
        }

        failure = ConnectTicketFailure.None;
        return claims;
    }

    private void Sweep(long now)
    {
        if (Interlocked.Exchange(ref _lastSweep, now) == now)
            return;

        foreach (var entry in _redeemed)
        {
            if (entry.Value < now && _redeemed.TryRemove(entry))
                Interlocked.Decrement(ref _redeemedCount);
        }
    }

    private long Now() => time.GetUtcNow().ToUnixTimeSeconds();
}
