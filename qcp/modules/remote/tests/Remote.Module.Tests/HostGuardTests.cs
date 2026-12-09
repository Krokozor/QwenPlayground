using Xunit;

namespace Remote.Module.Tests;

/// <summary>
/// WebUiServer.IsTrustedHost — the Host-header guard (bughunt iter-2 H3). Without it, a
/// DNS-rebinding attack (evil.com → 127.0.0.1) lets a foreign page read every GET endpoint
/// same-origin — including /api/gate's clear-text token and the live screen.
/// </summary>
public class HostGuardTests
{
    private const int Port = 8767;

    [Theory]
    // The real console addresses (browser sends the port for non-default ports).
    [InlineData("127.0.0.1:8767", true)]
    [InlineData("localhost:8767", true)]
    [InlineData("[::1]:8767", true)]
    // HTTP/1.0 clients may omit the port.
    [InlineData("127.0.0.1", true)]
    [InlineData("localhost", true)]
    [InlineData("[::1]", true)]
    // Case-insensitive (Host is case-insensitive per RFC).
    [InlineData("LOCALHOST:8767", true)]
    [InlineData("Localhost:8767", true)]
    // Foreign origins — DNS rebinding / drive-by.
    [InlineData("evil.com", false)]
    [InlineData("evil.com:8767", false)]
    [InlineData("attacker.trycloudflare.com", false)]
    // Wrong port (another local service must not impersonate the console).
    [InlineData("127.0.0.1:9999", false)]
    [InlineData("localhost:8766", false)]
    // Missing Host — refuse (fail closed).
    [InlineData(null, false)]
    [InlineData("", false)]
    // Trailing whitespace is tolerated (some stacks add it).
    [InlineData(" 127.0.0.1:8767 ", true)]
    public void GuardDecisions(string? host, bool expected) =>
        Assert.Equal(expected, WebUiServer.IsTrustedHost(host, Port));
}