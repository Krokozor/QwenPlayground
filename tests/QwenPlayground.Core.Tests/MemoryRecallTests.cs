using System.IO;
using QwenPlayground.Core.Memory;

namespace QwenPlayground.Core.Tests;

public sealed class MemoryRecallTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qpw_recall_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void NormalizedOverlap_IsMinSum_NormalizedByQuery()
    {
        var query = new Dictionary<string, double> { ["A"] = 0.6, ["B"] = 0.4 };
        var memory = new Dictionary<string, double> { ["A"] = 0.9, ["C"] = 0.5 };

        var score = MemoryRecall.NormalizedOverlap(query, memory);

        Assert.Equal(0.6, score, 6); // min(0.6,0.9)=0.6 / (0.6+0.4)=1.0
    }

    [Fact]
    public void ScoreSemantic_WeightsCategoriesHigherThanEmoji()
    {
        const double cw = 0.7, ew = 0.3;
        var categories = new Dictionary<string, double> { ["A"] = 1.0 };
        var categoriesOnly = MemoryRecall.ScoreSemantic(
            new MemorySemanticLayers { Categories = new() { ["A"] = 1.0 } }, categories, new Dictionary<string, double>(),
            categoryWeight: cw, emojiWeight: ew);

        var both = MemoryRecall.ScoreSemantic(
            new MemorySemanticLayers { Categories = new() { ["A"] = 1.0 }, Emoji = new() { ["🔥"] = 1.0 } },
            categories, new Dictionary<string, double> { ["🔥"] = 1.0 },
            categoryWeight: cw, emojiWeight: ew);

        Assert.Equal(cw, categoriesOnly, 6);
        Assert.Equal(cw + ew, both, 6);
        Assert.True(both > categoriesOnly);
    }

    /// <summary>
    /// Ядро фикса: неклассифицированные факты в реколл НЕ попадают. Единый механизм
    /// «копим → классифицируем → реколлим» — неслоёные всплывают сами сразу после
    /// классификации фоновым воркером; текстового фолбэка в реколле нет (поиск по тексту —
    /// отдельный режим, MemorySearch.ByText).
    /// </summary>
    [Fact]
    public async Task RecallAsync_SkipsUnclassifiedItems()
    {
        var store = new MemoryStore(_dir);
        store.Add("foo bar baz", source: "compaction"); // без слоёв

        var hits = await MemoryRecall.RecallAsync("foo", store, "http://127.0.0.1:1", topX: 3, minScore: 0.0);

        Assert.Empty(hits);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
