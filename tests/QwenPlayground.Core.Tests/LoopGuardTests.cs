using System.Text.Json.Nodes;
using QwenPlayground.Core.Agent;
using QwenPlayground.Core.Chat;

namespace QwenPlayground.Core.Tests;

/// <summary>
/// Loop-guard (2026-11-05, область v3 2026-11-12): хеш распарсенного тул-вызова —
/// основа дедупликации в пределах ОДНОГО сообщения (AgentLoop создаёт свежий seen-набор
/// на каждое сообщение). Повторный вызов с тем же именем и аргументами должен давать
/// тот же хеш — независимо от порядка ключей в JSON.
/// </summary>
public class LoopGuardTests
{
    [Fact]
    public void Hash_SameCall_SameHash()
    {
        var a = new JsonObject { ["path"] = "x.cs", ["old_string"] = "1" };
        var b = new JsonObject { ["path"] = "x.cs", ["old_string"] = "1" };
        Assert.Equal(LoopGuard.Hash("edit_file", a), LoopGuard.Hash("edit_file", b));
    }

    [Fact]
    public void Hash_DifferentArgs_DifferentHash()
    {
        var a = new JsonObject { ["path"] = "x.cs" };
        var b = new JsonObject { ["path"] = "y.cs" };
        Assert.NotEqual(LoopGuard.Hash("edit_file", a), LoopGuard.Hash("edit_file", b));
    }

    [Fact]
    public void Hash_DifferentName_DifferentHash()
    {
        var args = new JsonObject { ["path"] = "x.cs" };
        Assert.NotEqual(LoopGuard.Hash("read_file", args), LoopGuard.Hash("edit_file", args));
    }

    [Fact]
    public void Hash_KeyOrderDoesNotMatter()
    {
        var a = new JsonObject { ["b"] = "2", ["a"] = "1" };
        var b = new JsonObject { ["a"] = "1", ["b"] = "2" };
        Assert.Equal(LoopGuard.Hash("t", a), LoopGuard.Hash("t", b));
    }

    [Fact]
    public void Hash_EmptyAndNullArgs_Equal()
    {
        Assert.Equal(LoopGuard.Hash("t", new JsonObject()), LoopGuard.Hash("t", null));
        Assert.Equal(LoopGuard.Hash("t", null), LoopGuard.Hash("t", (JsonObject?)null));
    }

    private static ToolCall Call(string name, string key, string value) =>
        new() { Name = name, Arguments = new JsonObject { [key] = value } };

    [Fact]
    public void RemoveDuplicates_IntraMessage_KeepsFirstOccurrence()
    {
        var a = Call("read_file", "path", "x");
        var b = Call("read_file", "path", "y");
        var a2 = Call("read_file", "path", "x");
        var seen = new HashSet<string>();
        var result = LoopGuard.RemoveDuplicates(new[] { a, b, a2 }, seen);
        Assert.NotNull(result);
        Assert.Equal(2, result!.Count);
        Assert.Same(a, result[0]);
        Assert.Same(b, result[1]);
    }

    [Fact]
    public void RemoveDuplicates_DifferentMessages_NewSetPerMessage_SecondMessageKept()
    {
        var a = Call("read_file", "path", "x");
        // v3 (2026-11-12): AgentLoop создаёт свежий набор на каждое сообщение —
        // идентичный вызов в «другом сообщении» НЕ дубликат (легитимный повтор,
        // например kill + restart того же shell-вызова). Per-turn набор вырезал его
        // и цикл мог завершиться молча — инцидент 2026-11-12.
        LoopGuard.RemoveDuplicates(new[] { a }, new HashSet<string>());
        var a2 = Call("read_file", "path", "x");
        var second = LoopGuard.RemoveDuplicates(new[] { a2 }, new HashSet<string>());
        Assert.NotNull(second);
        Assert.Same(a2, second![0]);
    }

    [Fact]
    public void RemoveDuplicates_NoDuplicates_ReturnsSameReference()
    {
        var list = new[] { Call("t1", "a", "1"), Call("t2", "b", "2") };
        var seen = new HashSet<string>();
        Assert.Same(list, LoopGuard.RemoveDuplicates(list, seen));
    }

    [Fact]
    public void RemoveDuplicates_AllDuplicates_ReturnsNull()
    {
        var seen = new HashSet<string> { LoopGuard.Hash("t", new JsonObject { ["x"] = "1" }) };
        Assert.Null(LoopGuard.RemoveDuplicates(new[] { Call("t", "x", "1") }, seen));
    }
}
