using Xunit;
using System.Text.Json;
using Remote.Module.Protocol;

namespace Remote.Module.Tests;

/// <summary>QcpEnvelope wire format: field omission, naming policy, the Response helper.</summary>
public class QcpEnvelopeTests
{
    [Fact]
    public void RoundTripKeepsAllFields()
    {
        var env = new QcpEnvelope
        {
            Id = "req-7",
            Type = "request",
            Ref = "q-3",
            Chat = "chat-9",
            Name = "shell",
            Payload = JsonSerializer.SerializeToElement(new { command = "echo hi" }),
            BinaryRefs = ["bin-1", "bin-2"],
        };

        var back = QcpEnvelope.FromJson(env.ToJson());
        Assert.Equal("req-7", back.Id);
        Assert.Equal("request", back.Type);
        Assert.Equal("q-3", back.Ref);
        Assert.Equal("chat-9", back.Chat);
        Assert.Equal("shell", back.Name);
        Assert.Equal("echo hi", back.Payload.GetProperty("command").GetString());
        Assert.Equal(new[] { "bin-1", "bin-2" }, back.BinaryRefs ?? []);
    }

    [Fact]
    public void NullFieldsAreOmittedOnTheWire()
    {
        var env = new QcpEnvelope
        {
            Id = "st-1",
            Type = "state",
            Payload = JsonSerializer.SerializeToElement(new { line = "scene=base" }),
        };

        var json = env.ToJson();
        Assert.DoesNotContain("\"ref\"", json);
        Assert.DoesNotContain("\"chat\"", json);
        Assert.DoesNotContain("\"name\"", json);
        Assert.DoesNotContain("\"binary_refs\"", json);
        Assert.Contains("\"type\":\"state\"", json);
    }

    [Fact]
    public void ResponseHelperBuildsAValidResponse()
    {
        var env = QcpEnvelope.Response("req-1", "shell", "exit_code=0", ["bin-1"]);
        Assert.Equal("response", env.Type);
        Assert.Equal("req-1", env.Ref);
        Assert.Equal("shell", env.Name);
        Assert.StartsWith("resp-", env.Id);
        Assert.Equal("exit_code=0", env.Payload.GetProperty("text").GetString());
        Assert.Equal(new[] { "bin-1" }, env.BinaryRefs ?? []);

        // The id must be unique enough not to collide across responses.
        var env2 = QcpEnvelope.Response("req-1", "shell", "x");
        Assert.NotEqual(env.Id, env2.Id);
    }
}
