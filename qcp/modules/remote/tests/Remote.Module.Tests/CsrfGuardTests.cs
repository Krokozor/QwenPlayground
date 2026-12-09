using Xunit;
namespace Remote.Module.Tests;

/// <summary>
/// WebUiServer.IsTrustedBrowserPost (bug S1): the CSRF guard for state-changing POST endpoints.
/// A foreign page must not be able to activate the gate (with the attacker's token) or toggle
/// the tunnel via a drive-by form POST from the owner's browser.
/// </summary>
public class CsrfGuardTests
{
    private const int Port = 8767;

    [Theory]
    // Bodyless requests (no Origin, no Content-Type) — curl / same-page fetch without body.
    [InlineData(null, null, true)]
    [InlineData("", "", true)]
    // Same-origin requests (the real WebUI page).
    [InlineData("http://127.0.0.1:8767", "application/json", true)]
    [InlineData("http://localhost:8767", "application/json", true)]
    [InlineData("http://127.0.0.1:8767", null, true)]
    [InlineData("http://127.0.0.1:8767", "application/json; charset=utf-8", true)]
    // Foreign origins — drive-by CSRF.
    [InlineData("http://evil.com", "application/json", false)]
    [InlineData("https://evil.com", "application/json", false)]
    [InlineData("http://127.0.0.1:9999", "application/json", false)]   // wrong port
    [InlineData("http://localhost:8766", "application/json", false)]   // QCP port, not WebUI
    [InlineData("null", "application/json", false)]                    // sandboxed iframe
    // Form POSTs (text/plain / urlencoded are what a browser form can send WITHOUT preflight).
    [InlineData(null, "text/plain", false)]
    [InlineData(null, "application/x-www-form-urlencoded", false)]
    [InlineData("http://127.0.0.1:8767", "text/plain", false)]
    [InlineData("http://evil.com", "text/plain", false)]
    public void GuardDecisions(string? origin, string? contentType, bool expected)
    {
        Assert.Equal(expected, WebUiServer.IsTrustedBrowserPost(origin, contentType, Port));
    }

    [Fact]
    public void CaseInsensitiveOriginAndType()
    {
        Assert.True(WebUiServer.IsTrustedBrowserPost("HTTP://LOCALHOST:8767", "Application/JSON", Port));
    }
}
