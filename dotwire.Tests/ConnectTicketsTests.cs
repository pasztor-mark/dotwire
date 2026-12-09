using System.Text.RegularExpressions;
using Dotwire.Auth;
using Dotwire.Configuration;
using Xunit;

namespace dotwire.Tests;

public class ConnectTicketsTests
{
    private static readonly byte[] Secret = Convert.FromBase64String("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=");
    private static readonly DateTimeOffset Start = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly long Now = Start.ToUnixTimeSeconds();
    private const int Skew = 30;

    private static (ConnectTickets Tickets, ManualTimeProvider Time) New(int maxRedeemed = ConnectTickets.MaxRedeemed, byte[]? secret = null)
    {
        var time = new ManualTimeProvider(Start);
        return (new ConnectTickets(secret ?? Secret, time, Skew, maxRedeemed), time);
    }

    [Fact]
    public void RoundTrip_ReturnsTheIssuedClaims()
    {
        var (tickets, _) = New();
        var claims = tickets.Redeem(tickets.Issue("u1", "member", "a1", Now, Now + 900), out var failure);
        Assert.Equal(new ConnectTicketClaims("u1", "member", "a1", Now, Now + 900, Now + 30), claims);
        Assert.Equal(ConnectTicketFailure.None, failure);
    }

    [Fact]
    public void Ticket_HasPrefix_AndIsUrlSafe()
    {
        var (tickets, _) = New();
        var ticket = tickets.Issue("u1", "member", null, Now, Now + 900);
        Assert.StartsWith("dwt1.", ticket, StringComparison.Ordinal);
        Assert.Matches(new Regex("^[A-Za-z0-9_-]+$"), ticket["dwt1.".Length..]);
    }

    [Fact]
    public void NullActor_RoundTripsAsNull()
    {
        var (tickets, _) = New();
        var claims = tickets.Redeem(tickets.Issue("u1", "admin", null, Now, Now + 900), out _);
        Assert.NotNull(claims);
        Assert.Null(claims.Actor);
    }

    [Fact]
    public void LongIds_StayUnder1500Characters()
    {
        var (tickets, _) = New();
        var ticket = tickets.Issue(new string('s', 256), "member", new string('a', 256), Now, Now + 900);
        Assert.True(ticket.Length < 1500, $"length {ticket.Length}");
    }

    [Fact]
    public void Tex_IsCappedAtTokenExpiry()
    {
        var (tickets, _) = New();
        var claims = tickets.Redeem(tickets.Issue("u1", "member", null, Now, Now + 10), out _);
        Assert.Equal(Now + 10, claims!.Tex);
    }

    [Fact]
    public void Tampered_IsInvalid()
    {
        var (tickets, _) = New();
        var ticket = tickets.Issue("u1", "member", null, Now, Now + 900);
        var middle = ticket.Length / 2;
        var tampered = ticket[..middle] + (ticket[middle] == 'A' ? 'B' : 'A') + ticket[(middle + 1)..];
        Assert.Null(tickets.Redeem(tampered, out var failure));
        Assert.Equal(ConnectTicketFailure.Invalid, failure);
    }

    [Fact]
    public void WrongSecret_IsInvalid()
    {
        var (issuer, _) = New();
        var (other, _) = New(secret: Enumerable.Repeat((byte)7, 32).ToArray());
        Assert.Null(other.Redeem(issuer.Issue("u1", "member", null, Now, Now + 900), out var failure));
        Assert.Equal(ConnectTicketFailure.Invalid, failure);
    }

    [Theory]
    [InlineData("")]
    [InlineData("dwt1.")]
    [InlineData("dwt1.!!!")]
    [InlineData("dwt1.AAAA")]
    [InlineData("eyJhbGciOi.x.y")]
    public void Garbage_IsInvalid(string credential)
    {
        var (tickets, _) = New();
        Assert.Null(tickets.Redeem(credential, out var failure));
        Assert.Equal(ConnectTicketFailure.Invalid, failure);
    }

    [Fact]
    public void SameSecret_OpensAcrossInstances()
    {
        var (a, _) = New();
        var (b, _) = New();
        Assert.NotNull(b.Redeem(a.Issue("u1", "member", null, Now, Now + 900), out var failure));
        Assert.Equal(ConnectTicketFailure.None, failure);
    }

    [Fact]
    public void WithinSkew_StillOpens()
    {
        var (tickets, time) = New();
        var ticket = tickets.Issue("u1", "member", null, Now, Now + 900);
        time.Advance(TimeSpan.FromSeconds(30 + 30));
        Assert.NotNull(tickets.Redeem(ticket, out var failure));
        Assert.Equal(ConnectTicketFailure.None, failure);
    }

    [Fact]
    public void PastSkew_IsExpired()
    {
        var (tickets, time) = New();
        var ticket = tickets.Issue("u1", "member", null, Now, Now + 900);
        time.Advance(TimeSpan.FromSeconds(30 + 30 + 1));
        Assert.Null(tickets.Redeem(ticket, out var failure));
        Assert.Equal(ConnectTicketFailure.Expired, failure);
    }

    [Fact]
    public void SecondRedeem_IsReplayed()
    {
        var (tickets, _) = New();
        var ticket = tickets.Issue("u1", "member", null, Now, Now + 900);
        Assert.NotNull(tickets.Redeem(ticket, out _));
        Assert.Null(tickets.Redeem(ticket, out var failure));
        Assert.Equal(ConnectTicketFailure.Replayed, failure);
    }

    [Fact]
    public void ConcurrentRedeem_SucceedsExactlyOnce()
    {
        var (tickets, _) = New();
        var ticket = tickets.Issue("u1", "member", null, Now, Now + 900);
        var successes = 0;
        Parallel.For(0, 32, new ParallelOptions { MaxDegreeOfParallelism = 32 }, i =>
        {
            if (tickets.Redeem(ticket, out _) is not null)
                Interlocked.Increment(ref successes);
        });
        Assert.Equal(1, successes);
    }

    [Fact]
    public void FullStore_RefusesThenRecovers()
    {
        var (tickets, time) = New(maxRedeemed: 2);
        Assert.NotNull(tickets.Redeem(tickets.Issue("u1", "member", null, Now, Now + 900), out _));
        Assert.NotNull(tickets.Redeem(tickets.Issue("u2", "member", null, Now, Now + 900), out _));
        Assert.Null(tickets.Redeem(tickets.Issue("u3", "member", null, Now, Now + 900), out var failure));
        Assert.Equal(ConnectTicketFailure.StoreFull, failure);

        time.Advance(TimeSpan.FromSeconds(61));
        Assert.NotNull(tickets.Redeem(tickets.Issue("u4", "member", null, Now + 61, Now + 900), out failure));
        Assert.Equal(ConnectTicketFailure.None, failure);
    }

    [Fact]
    public void FullStore_ReplayStillReportsReplayed()
    {
        var (tickets, _) = New(maxRedeemed: 1);
        var ticket = tickets.Issue("u1", "member", null, Now, Now + 900);
        Assert.NotNull(tickets.Redeem(ticket, out _));

        Assert.Null(tickets.Redeem(ticket, out var failure));

        Assert.Equal(ConnectTicketFailure.Replayed, failure);
    }

    [Fact]
    public void FullStore_KeepsAnEntryUntilItsLastSecondHasPassed()
    {
        var (tickets, time) = New(maxRedeemed: 1);
        var first = tickets.Issue("u1", "member", null, Now, Now + 900);
        Assert.NotNull(tickets.Redeem(first, out _));

        time.Advance(TimeSpan.FromSeconds(30 + Skew));
        Assert.Null(tickets.Redeem(tickets.Issue("u2", "member", null, Now, Now + 900), out var failure));
        Assert.Equal(ConnectTicketFailure.StoreFull, failure);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(tickets.Redeem(tickets.Issue("u3", "member", null, Now + 61, Now + 900), out failure));
        Assert.Equal(ConnectTicketFailure.None, failure);
    }

    [Fact]
    public void FullStore_ConcurrentRedeemsNeverExceedTheCap()
    {
        const int cap = 64;
        var (tickets, _) = New(maxRedeemed: cap);
        var issued = Enumerable.Range(0, 1024)
            .Select(i => tickets.Issue($"u{i}", "member", null, Now, Now + 900)).ToArray();
        var successes = 0;
        using var start = new Barrier(16);
        Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 16 }, worker =>
        {
            start.SignalAndWait();
            for (var i = worker; i < issued.Length; i += 16)
                if (tickets.Redeem(issued[i], out _) is not null)
                    Interlocked.Increment(ref successes);
        });

        Assert.Equal(cap, successes);
    }

    [Fact]
    public void IsTicket_ChecksThePrefix()
    {
        Assert.True(ConnectTickets.IsTicket("dwt1.x"));
        Assert.False(ConnectTickets.IsTicket("eyJhbGciOi.x.y"));
        Assert.False(ConnectTickets.IsTicket(""));
        Assert.False(ConnectTickets.IsTicket(null));
    }

    [Fact]
    public void Secret_GatewayRequiresIt()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => TicketSecretRules.Resolve(new AuthOptions(), NodeRole.Gateway));
        Assert.Contains("Auth:TicketSecret", ex.Message);
        Assert.Contains("openssl rand -base64 32", ex.Message);
    }

    [Fact]
    public void Secret_GatewayRejectsShort()
    {
        var auth = new AuthOptions { TicketSecret = Convert.ToBase64String(new byte[16]) };
        Assert.Throws<InvalidOperationException>(() => TicketSecretRules.Resolve(auth, NodeRole.Gateway));
    }

    [Fact]
    public void Secret_ConfiguredIsUsed()
    {
        var auth = new AuthOptions { TicketSecret = Convert.ToBase64String(Secret) };
        Assert.Equal(Secret, TicketSecretRules.Resolve(auth, NodeRole.Gateway));
        Assert.Equal(Secret, TicketSecretRules.Resolve(auth, NodeRole.All));
        Assert.False(TicketSecretRules.IsNodeLocal(auth));
    }

    [Fact]
    public void Secret_AllGeneratesOnePerCall()
    {
        var auth = new AuthOptions();
        var first = TicketSecretRules.Resolve(auth, NodeRole.All);
        var second = TicketSecretRules.Resolve(auth, NodeRole.All);
        Assert.Equal(32, first.Length);
        Assert.Equal(32, second.Length);
        Assert.NotEqual(first, second);
        Assert.True(TicketSecretRules.IsNodeLocal(auth));
    }

    [Fact]
    public void Secret_InvalidThrowsForAnyRole()
    {
        var auth = new AuthOptions { TicketSecret = "not base64" };
        Assert.Throws<InvalidOperationException>(() => TicketSecretRules.Resolve(auth, NodeRole.All));
    }
}
