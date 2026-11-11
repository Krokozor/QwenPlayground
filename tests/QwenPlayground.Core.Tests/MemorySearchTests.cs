using System.IO;
using QwenPlayground.Core.Memory;

namespace QwenPlayground.Core.Tests;

public sealed class MemorySearchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qpw_search_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ByText_FindsSubstring_CaseInsensitive()
    {
        var store = new MemoryStore(_dir);
        store.Add("the cat sat on the mat", source: "agent");
        store.Add("a dog barked loudly", source: "agent");
        store.Add("the CAT was black", source: "agent");

        var hits = MemorySearch.ByText(store, "cat");

        Assert.Equal(2, hits.Count);
        Assert.All(hits, h => Assert.Contains("cat", h.Content, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ByText_NoMatch_ReturnsEmpty()
    {
        var store = new MemoryStore(_dir);
        store.Add("the cat sat", source: "agent");

        Assert.Empty(MemorySearch.ByText(store, "zebra"));
    }

    [Fact]
    public void ByText_EmptyOrBlankQuery_ReturnsEmpty()
    {
        var store = new MemoryStore(_dir);
        store.Add("the cat sat", source: "agent");

        Assert.Empty(MemorySearch.ByText(store, string.Empty));
        Assert.Empty(MemorySearch.ByText(store, "   "));
    }

    [Fact]
    public void ByParameters_FactsExceedingAllThresholds()
    {
        var store = new MemoryStore(_dir);
        var f1 = store.Add("science fact", source: "agent");
        f1.CategoryLayers = new() { ["A"] = 0.5, ["B"] = 0.3 };
        store.Update(f1);
        var f2 = store.Add("another fact", source: "agent");
        f2.CategoryLayers = new() { ["A"] = 0.2, ["C"] = 0.8 };
        store.Update(f2);
        store.Add("unclassified fact", source: "agent"); // без слоёв

        // A > 0.3 → только f1 (A=0.5); f2 (A=0.2) и неслоевой исключены.
        var hits = MemorySearch.ByParameters(store, "A>0.3");
        Assert.Single(hits);
        Assert.Equal("science fact", hits[0].Content);

        // A > 0.1 И C > 0.5 → только f2 (A=0.2, C=0.8); f1 (нет C) исключён.
        var hits2 = MemorySearch.ByParameters(store, "A>0.1, C>0.5");
        Assert.Single(hits2);
        Assert.Equal("another fact", hits2[0].Content);

        // Пустой/невалидный запрос → пусто.
        Assert.Empty(MemorySearch.ByParameters(store, "   "));
        Assert.Empty(MemorySearch.ByParameters(store, "no valid parts"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
