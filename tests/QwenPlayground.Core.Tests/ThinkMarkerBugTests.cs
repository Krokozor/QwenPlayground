using QwenPlayground.Core.Templates;

namespace QwenPlayground.Core.Tests;

public sealed class ThinkMarkerBugTests
{
    [Fact]
    public void SingleThinkMarker_SplitsCorrectly()
    {
        // Воспроизведение бага: модель выдаёт текст с одним </think>
        var raw = "Yes, I'm here! What's up?</think>Тут, на связи! Чем могу помочь?";

        var parsed = QwenOutputParser.ParseAssistant(raw);

        Assert.Equal("Yes, I'm here! What's up?", parsed.Reasoning);
        Assert.Equal("Тут, на связи! Чем могу помочь?", parsed.Content);
        Assert.True(parsed.ThinkingClosed);
    }

    [Fact]
    public void ThinkMarkerWithNewlines_SplitsCorrectly()
    {
        var raw = "Thinking...\n</think>\n\nAnswer here";

        var parsed = QwenOutputParser.ParseAssistant(raw);

        Assert.Equal("Thinking...", parsed.Reasoning);
        Assert.Equal("Answer here", parsed.Content);
        Assert.True(parsed.ThinkingClosed);
    }

    [Fact]
    public void NoThinkMarker_AllIsReasoning()
    {
        var raw = "Just thinking without closing marker";

        var parsed = QwenOutputParser.ParseAssistant(raw);

        Assert.Equal("Just thinking without closing marker", parsed.Reasoning);
        Assert.Equal(string.Empty, parsed.Content);
        Assert.False(parsed.ThinkingClosed);
    }
}