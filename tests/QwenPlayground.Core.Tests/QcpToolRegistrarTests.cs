using System.Text.Json.Nodes;
using QwenPlayground.Core.Qcp;

namespace QwenPlayground.Core.Tests;

/// <summary>
/// QcpToolRegistrar.CoerceArguments — the bughunt iter-4 BUG 1 fix. The harness tool-call
/// parser (QwenOutputParser) delivers EVERY argument value as a STRING (Qwen special-token
/// wire format is text), but QCP modules parse strictly per their JSON schema (GetInt wants
/// a Number, GetBool wants a bool). Without coercion every numeric/boolean argument silently
/// fell back to the module default (e.g. desktop coordinates collapsed to (0,0)). These tests
/// pin the coercion table so the fix cannot regress.
/// </summary>
public sealed class QcpToolRegistrarTests
{
    private static JsonObject Schema(string type) => JsonNode.Parse($$"""
        { "type": "object", "properties": { "x": { "type": "{{type}}" } } }
        """)!.AsObject();

    private static JsonObject Args(string value) => JsonNode.Parse($$"""
        { "x": "{{value}}" }
        """)!.AsObject();

    [Theory]
    [InlineData("42", 42)]
    [InlineData("-7", -7)]
    [InlineData("0", 0)]
    public void IntegerSchema_CoercesStringToNumber(string input, int expected)
    {
        var result = QcpToolRegistrar.CoerceArguments(Args(input), Schema("integer"));
        Assert.Equal(expected, result!["x"]!.GetValue<int>());
    }

    [Fact]
    public void NumberSchema_CoercesFloatString()
    {
        var result = QcpToolRegistrar.CoerceArguments(Args("3.14"), Schema("number"));
        Assert.Equal(3.14, result!["x"]!.GetValue<double>(), 3);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    public void BooleanSchema_CoercesStringToBool(string input, bool expected)
    {
        var result = QcpToolRegistrar.CoerceArguments(Args(input), Schema("boolean"));
        Assert.Equal(expected, result!["x"]!.GetValue<bool>());
    }

    [Fact]
    public void UnparseableNumber_StaysString()
    {
        // "abc" can't be a number — leave it a string (the module applies its default).
        var result = QcpToolRegistrar.CoerceArguments(Args("abc"), Schema("integer"));
        Assert.Equal("abc", result!["x"]!.GetValue<string>());
    }

    [Fact]
    public void UnparseableBoolean_StaysString()
    {
        var result = QcpToolRegistrar.CoerceArguments(Args("maybe"), Schema("boolean"));
        Assert.Equal("maybe", result!["x"]!.GetValue<string>());
    }

    [Fact]
    public void AlreadyTypedValue_PassesThroughUntouched()
    {
        // A real number/bool (not a string) must NOT be re-coerced or lost.
        var args = JsonNode.Parse("""{ "x": 42 }""")!.AsObject();
        var result = QcpToolRegistrar.CoerceArguments(args, Schema("integer"));
        Assert.Equal(42, result!["x"]!.GetValue<int>());

        var boolArgs = JsonNode.Parse("""{ "x": true }""")!.AsObject();
        var boolResult = QcpToolRegistrar.CoerceArguments(boolArgs, Schema("boolean"));
        Assert.True(boolResult!["x"]!.GetValue<bool>());
    }

    [Fact]
    public void StringSchema_KeepsString()
    {
        var result = QcpToolRegistrar.CoerceArguments(Args("hello"), Schema("string"));
        Assert.Equal("hello", result!["x"]!.GetValue<string>());
    }

    [Fact]
    public void NoSchema_ArgumentsUnchanged()
    {
        var args = Args("42");
        var result = QcpToolRegistrar.CoerceArguments(args, null);
        Assert.Same(args, result); // null schema → same instance, no coercion
    }

    [Fact]
    public void SchemaWithoutProperties_ArgumentsUnchanged()
    {
        var args = Args("42");
        var schema = JsonNode.Parse("""{ "type": "object" }""")!.AsObject();
        var result = QcpToolRegistrar.CoerceArguments(args, schema);
        Assert.Same(args, result);
    }

    [Fact]
    public void NullArguments_ReturnsNull()
    {
        Assert.Null(QcpToolRegistrar.CoerceArguments(null, Schema("integer")));
    }

    [Fact]
    public void KeyNotInSchema_KeepsString()
    {
        // Argument "x" but schema describes "y" → no type found for "x" → stays string.
        var args = Args("42");
        var schema = JsonNode.Parse("""{ "type": "object", "properties": { "y": { "type": "integer" } } }""")!.AsObject();
        var result = QcpToolRegistrar.CoerceArguments(args, schema);
        Assert.Equal("42", result!["x"]!.GetValue<string>());
    }

    // ── Default schema + mime extension mapping (small, but pinned) ──

    [Theory]
    [InlineData(QcpFrame.MimePng, "png")]
    [InlineData(QcpFrame.MimeGlb, "glb")]
    [InlineData(QcpFrame.MimeObj, "obj")]
    [InlineData(QcpFrame.MimeStl, "stl")]
    [InlineData(QcpFrame.MimeTxt, "txt")]
    [InlineData(QcpFrame.MimeUnknown, "bin")]
    public void ExtensionFor_MapsMimeTags(int mimeTag, string expected)
    {
        Assert.Equal(expected, QcpFrame.ExtensionFor(mimeTag));
    }
}
