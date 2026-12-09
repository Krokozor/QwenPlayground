using System.Text.Json;
using QwenPlayground.Core.MetaInfo;

namespace QwenPlayground.Core.Tests;

public sealed class StateBlockTests : IDisposable
{
    private readonly IDisposable _markers = StateBlock.PushMarkers(StateBlock.DefaultOpen, StateBlock.DefaultClose);
    public void Dispose() => _markers.Dispose();

    private static StateBlock Sample() => new()
    {
        MsgId = 2,
        Time = new DateTime(2026, 8, 17, 13, 15, 26),
        ContextUsed = 12345,
        ContextMax = 32768,
        BuildId = "20260817-102607",
        BuildStatus = "success",
        Memories =
        {
            new StateBlock.MemoryRef { Id = "mem1", Relevance = 0.95, Content = "fact one" },
            new StateBlock.MemoryRef { Id = "mem2", Relevance = 0.42, Content = "fact two" }
        },
        MemoryNag = "do memory management",
        Nag = "call sanity_check",
        Notes =
        {
            "note board: dedupe memories when idle",
            "second note"
        }
    };

    [Fact]
    public void ToString_RendersCanonicalFormat()
    {
        var expected =
            "<state>\n" +
            "msg_id=2\n" +
            "time=2026-08-17 13:15:26\n" +
            "context=12345/32768\n" +
            "build=20260817-102607:success\n" +
            "mem=mem1 | relevance ~0.95 | fact one\n" +
            "mem=mem2 | relevance ~0.42 | fact two\n" +
            "mem_nag=do memory management\n" +
            "nag=call sanity_check\n" +
            "note=note board: dedupe memories when idle\n" +
            "note=second note\n" +
            "</state>";

        Assert.Equal(expected, Sample().ToString());
    }

    [Fact]
    public void ToString_SkipsEmptyFields()
    {
        var state = new StateBlock { MsgId = 5 };

        Assert.Equal("<state>\nmsg_id=5\n</state>", state.ToString());
    }

    [Fact]
    public void ToString_EmptyState_StillHasTags()
    {
        Assert.Equal("<state>\n</state>", new StateBlock().ToString());
    }

    [Fact]
    public void Parse_RoundTripsSimilarPairs()
    {
        var original = new StateBlock
        {
            MsgId = 9,
            SimilarPairs =
            {
                new StateBlock.MemoryPair("mem_aaa", "mem_bbb"),
                new StateBlock.MemoryPair("mem_ccc", "mem_ddd")
            }
        };

        var parsed = StateBlock.Parse(original.ToString());

        Assert.NotNull(parsed);
        Assert.Equal(2, parsed!.SimilarPairs.Count);
        Assert.Equal("mem_aaa", parsed.SimilarPairs[0].A);
        Assert.Equal("mem_bbb", parsed.SimilarPairs[0].B);
        Assert.Equal("mem_ccc", parsed.SimilarPairs[1].A);
        // msg_id тоже сохранился: блок целиком round-trip
        Assert.Equal(9, parsed.MsgId);
    }

    [Fact]
    public void Parse_BrokenPairLine_DoesNotPoisonBlock()
    {
        var block = "<state>\nmsg_id=1\npair=garbage-without-tilde\n</state>";

        var parsed = StateBlock.Parse(block);

        Assert.NotNull(parsed);
        Assert.Equal(1, parsed!.MsgId);
        Assert.Empty(parsed.SimilarPairs);
    }

    [Fact]
    public void Parse_RoundTripsFullBlock()
    {
        var rendered = Sample().ToString();

        var parsed = StateBlock.Parse(rendered);

        Assert.NotNull(parsed);
        Assert.Equal(2, parsed.MsgId);
        Assert.Equal(new DateTime(2026, 8, 17, 13, 15, 26), parsed.Time);
        Assert.Equal(12345, parsed.ContextUsed);
        Assert.Equal(32768, parsed.ContextMax);
        Assert.Equal("20260817-102607", parsed.BuildId);
        Assert.Equal("success", parsed.BuildStatus);
        Assert.Equal(2, parsed.Memories.Count);
        Assert.Equal("mem1", parsed.Memories[0].Id);
        Assert.Equal(0.95, parsed.Memories[0].Relevance);
        Assert.Equal("fact one", parsed.Memories[0].Content);
        Assert.Equal("do memory management", parsed.MemoryNag);
        Assert.Equal("call sanity_check", parsed.Nag);
        Assert.Equal(2, parsed.Notes.Count);
        Assert.Equal("note board: dedupe memories when idle", parsed.Notes[0]);
        Assert.Equal("second note", parsed.Notes[1]);
        Assert.Equal(rendered, parsed.ToString());
    }

    [Fact]
    public void Parse_ReturnsNull_WhenNotABlock()
    {
        Assert.Null(StateBlock.Parse("just text"));
        Assert.Null(StateBlock.Parse("<state>without close"));
        Assert.Null(StateBlock.Parse(null));
        Assert.Null(StateBlock.Parse(""));
    }

    [Fact]
    public void WithNag_MutatesExistingBlock()
    {
        var state = Sample();

        var result = StateBlock.WithNag(state, "nag text");

        Assert.Same(state, result);
        Assert.Equal("nag text", state.Nag);
        Assert.Equal("nag text", result.Nag);
    }

    [Fact]
    public void WithNag_CreatesBlockWhenNull()
    {
        var result = StateBlock.WithNag(null, "nag text");

        Assert.NotNull(result);
        Assert.Equal("nag text", result.Nag);
    }

    [Fact]
    public void Json_RoundTripsObject()
    {
        var json = JsonSerializer.Serialize(Sample());
        var back = JsonSerializer.Deserialize<StateBlock>(json);

        Assert.NotNull(back);
        Assert.Equal(2, back.MsgId);
        Assert.Equal(new DateTime(2026, 8, 17, 13, 15, 26), back.Time);
        Assert.Equal(12345, back.ContextUsed);
        Assert.Equal(32768, back.ContextMax);
        Assert.Equal("20260817-102607", back.BuildId);
        Assert.Equal("success", back.BuildStatus);
        Assert.Equal(2, back.Memories.Count);
        Assert.Equal("mem1", back.Memories[0].Id);
        Assert.Equal(0.95, back.Memories[0].Relevance);
        Assert.Equal("fact one", back.Memories[0].Content);
        Assert.Equal("do memory management", back.MemoryNag);
        Assert.Equal("call sanity_check", back.Nag);
        Assert.Equal(2, back.Notes.Count);
        Assert.Equal(Sample().ToString(), back.ToString());
    }

    [Fact]
    public void Json_RoundTripsEmptyStateBlock()
    {
        var json = JsonSerializer.Serialize(new StateBlock());
        var back = JsonSerializer.Deserialize<StateBlock>(json);

        Assert.NotNull(back);
        Assert.Null(back.MsgId);
        Assert.Null(back.Time);
        Assert.Empty(back.Memories);
    }

    [Fact]
    public void Json_DeserializesNull()
    {
        Assert.Null(JsonSerializer.Deserialize<StateBlock>("null"));
    }

    [Fact]
    public void Todo_RendersRepeatingField_AfterNotes()
    {
        var state = new StateBlock
        {
            MsgId = 7,
            TodoLines = { "1. [ ] fix the bug", "2. [x] add tests" },
            TodoSource = "edited by user (not by the agent)"
        };

        var rendered = state.ToString();

        Assert.Equal(
            "<state>\n" +
            "msg_id=7\n" +
            "todo=1. [ ] fix the bug\n" +
            "todo=2. [x] add tests\n" +
            "todo_src=edited by user (not by the agent)\n" +
            "</state>",
            rendered);
    }

    [Fact]
    public void Todo_ParsesBack_RoundTrip()
    {
        var state = new StateBlock
        {
            MsgId = 8,
            Notes = { "some note" },
            TodoLines = { "1. [ ] a", "2. [ ] b", "+3 more" },
            TodoSource = "periodic reminder"
        };

        var parsed = StateBlock.Parse(state.ToString());

        Assert.NotNull(parsed);
        Assert.Equal(3, parsed!.TodoLines.Count);
        Assert.Equal("1. [ ] a", parsed.TodoLines[0]);
        Assert.Equal("+3 more", parsed.TodoLines[2]);
        Assert.Equal("periodic reminder", parsed.TodoSource);
        Assert.Single(parsed.Notes); // доска не затёрта
    }

    [Fact]
    public void Todo_AbsentByDefault_NoFieldRendered()
    {
        var rendered = new StateBlock { MsgId = 1 }.ToString();

        // «todo=» (с равертом), а не «todo»: слово может встретиться в другом поле блока
        // (контент памяти, note) — проверяем именно отсутствие поля.
        Assert.DoesNotContain("todo=", rendered);
    }

    // ── Heartbeat (режим state_field): причина пробуждения в state-блоке ──────────────

    [Fact]
    public void Heartbeat_RendersAfterNag()
    {
        var state = new StateBlock
        {
            MsgId = 3,
            Nag = "call sanity_check",
            Heartbeat = "ты проснулся: плановый heartbeat"
        };

        Assert.Equal(
            "<state>\n" +
            "msg_id=3\n" +
            "nag=call sanity_check\n" +
            "heartbeat=ты проснулся: плановый heartbeat\n" +
            "</state>",
            state.ToString());
    }

    [Fact]
    public void Heartbeat_ParsesBack_RoundTrip()
    {
        var state = new StateBlock
        {
            MsgId = 4,
            Heartbeat = "ты проснулся: [wake:file] проверь сборку"
        };

        var parsed = StateBlock.Parse(state.ToString());

        Assert.NotNull(parsed);
        Assert.Equal(4, parsed!.MsgId);
        Assert.Equal("ты проснулся: [wake:file] проверь сборку", parsed.Heartbeat);
        Assert.Equal(state.ToString(), parsed.ToString());
    }

    [Fact]
    public void WithHeartbeat_MutatesExistingBlock()
    {
        var state = new StateBlock { MsgId = 5 };

        var result = StateBlock.WithHeartbeat(state, "ты проснулся: heartbeat");

        Assert.Same(state, result);
        Assert.Equal("ты проснулся: heartbeat", state.Heartbeat);
    }

    [Fact]
    public void WithHeartbeat_CreatesBlockWhenNull()
    {
        var result = StateBlock.WithHeartbeat(null, "ты проснулся: heartbeat");

        Assert.NotNull(result);
        Assert.Equal("ты проснулся: heartbeat", result.Heartbeat);
    }

    [Fact]
    public void Heartbeat_AbsentByDefault_NoFieldRendered()
    {
        var rendered = new StateBlock { MsgId = 1 }.ToString();

        Assert.DoesNotContain("heartbeat", rendered);
    }
}