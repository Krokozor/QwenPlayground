using Xunit;

namespace Remote.Module.Tests;

/// <summary>
/// GateService.IsTrustedWsOrigin — the WS Origin guard (bughunt iter-3 H3). Without it, ANY
/// webpage the owner visits could open ws://127.0.0.1:&lt;wsport&gt; (browsers treat loopback as
/// a trusted origin, so mixed-content blocking does not apply) and, in free-entry mode, get a
/// full QCP channel (shell/desktop). Non-browser clients (harness, cloudflared, CLI) send no
/// Origin and must pass through.
/// </summary>
public class WsOriginGuardTests
{
    private const int Port = 8768;

    [Theory]
    // Non-browser clients (harness, cloudflared, CLI) send NO Origin — accept.
    [InlineData(null, true)]
    [InlineData("", true)]
    // Loopback origins addressing our WS port — accept (only a page actually served from this
    // machine could carry one; browsers set Origin from the page's real URL).
    [InlineData("http://127.0.0.1:8768", true)]
    [InlineData("http://localhost:8768", true)]
    [InlineData("http://[::1]:8768", true)]
    // Port-less loopback forms (some clients omit it).
    [InlineData("http://127.0.0.1", true)]
    [InlineData("http://localhost", true)]
    [InlineData("http://[::1]", true)]
    // Case-insensitive (host part of the Origin URI).
    [InlineData("HTTP://LOCALHOST:8768", true)]
    // Foreign origins — drive-by from a webpage. REFUSE.
    [InlineData("http://evil.com", false)]
    [InlineData("https://evil.com", false)]
    [InlineData("http://evil.com:8768", false)]
    [InlineData("https://attacker.trycloudflare.com", false)]
    // Loopback on the WRONG port (another local service must not impersonate the WS port).
    [InlineData("http://127.0.0.1:9999", false)]
    [InlineData("http://localhost:8766", false)]
    // A non-loopback host that merely CONTAINS "localhost" must not slip through (exact match).
    [InlineData("http://notlocalhost.com", false)]
    [InlineData("http://localhost.evil.com", false)]
    public void GuardDecisions(string? origin, bool expected) =>
        Assert.Equal(expected, GateService.IsTrustedWsOrigin(origin, Port));
}
