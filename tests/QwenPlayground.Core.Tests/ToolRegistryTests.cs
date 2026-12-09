using System.Text.Json.Nodes;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Tools;

namespace QwenPlayground.Core.Tests;

public sealed class ToolRegistryTests : IDisposable
{
    private readonly string _root;
    private readonly ToolRegistry _registry = new();
    private readonly ToolContext _context;

    public ToolRegistryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "qwen_playground_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _context = new ToolContext(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void Definitions_ContainsBuiltinTools()
    {
        var names = _registry.Definitions.Select(d => d.Name).ToList();

        Assert.Contains("read_file", names);
        Assert.Contains("write_file", names);
        Assert.Contains("edit_file", names);
        Assert.Contains("glob", names);
        Assert.Contains("grep", names);
        Assert.Contains("shell", names);
    }

    [Fact]
    public void Definitions_GeneratesSchemaWithSnakeCaseParameters()
    {
        var shell = _registry.Definitions.Single(d => d.Name == "shell");
        var properties = shell.Parameters["properties"]!.AsObject();

        Assert.True(properties.ContainsKey("command"));
        Assert.True(properties.ContainsKey("timeout_seconds"));
        Assert.Equal("integer", properties["timeout_seconds"]!["type"]!.GetValue<string>());
        // command — необязательный: для action=list команда не нужна (решение 2026-11-19).
        var required = shell.Parameters["required"] is { } req
            ? req.AsArray().Select(n => n!.GetValue<string>()).ToList()
            : new List<string>();
        Assert.DoesNotContain("command", required);
        Assert.True(properties.ContainsKey("interpreter"));
        Assert.True(properties.ContainsKey("action"));
    }

    [Fact]
    public async Task Execute_RefusesToolNotInAllowedTools()
    {
        // Фаза 2 (план 2026-09-28): авторизация в диспетчере — инструмент, которого нет
        // в рекламируемом множестве хода, не выполняется даже если зарегистрирован
        // (субагент: spawn_subagent/rebuild_self из DeniedTools профиля).
        var context = new ToolContext(_root,
            allowedTools: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "read_file" });

        var result = await _registry.ExecuteAsync("shell", new JsonObject { ["command"] = "echo hi" }, context);

        Assert.Contains("not available in this scope", result);
    }

    [Fact]
    public async Task Execute_AllowedTool_Runs()
    {
        var context = new ToolContext(_root,
            allowedTools: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "read_file", "write_file" });

        await _registry.ExecuteAsync("write_file",
            new JsonObject { ["path"] = "sub/allowed.txt", ["content"] = "ok" }, context);
        var read = await _registry.ExecuteAsync("read_file", new JsonObject { ["path"] = "sub/allowed.txt" }, context);

        // read_file возвращает нумерованные строки («1: ok»), не сырой контент.
        Assert.Contains("ok", read);
    }

    [Fact]
    public async Task WriteThenRead_RoundTrips()
    {
        var write = await _registry.ExecuteAsync("write_file",
            new JsonObject { ["path"] = "sub/test.txt", ["content"] = "hello world" }, _context);
        Assert.Contains("wrote", write);

        var read = await _registry.ExecuteAsync("read_file", new JsonObject { ["path"] = "sub/test.txt" }, _context);
        Assert.Contains("hello world", read);
        Assert.Contains("1: hello world", read);
    }

    [Fact]
    public async Task EditFile_ReplacesExactMatch()
    {
        await _registry.ExecuteAsync("write_file",
            new JsonObject { ["path"] = "a.txt", ["content"] = "foo bar foo" }, _context);

        var ambiguous = await _registry.ExecuteAsync("edit_file",
            new JsonObject { ["path"] = "a.txt", ["old_string"] = "foo", ["new_string"] = "baz" }, _context);
        Assert.Contains("matches 2 times", ambiguous);

        var ok = await _registry.ExecuteAsync("edit_file",
            new JsonObject { ["path"] = "a.txt", ["old_string"] = "bar foo", ["new_string"] = "baz" }, _context);
        Assert.Contains("edited", ok);
        Assert.Equal("foo baz", File.ReadAllText(Path.Combine(_root, "a.txt")));
    }

    [Fact]
    public async Task Glob_FindsFiles()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(Path.Combine(_root, "src", "a.cs"), "");
        File.WriteAllText(Path.Combine(_root, "b.txt"), "");

        var result = await _registry.ExecuteAsync("glob", new JsonObject { ["pattern"] = "**/*.cs" }, _context);

        Assert.Contains("src/a.cs", result.Replace('\\', '/'));
        Assert.DoesNotContain("b.txt", result);
    }

    [Fact]
    public async Task Grep_FindsMatchingLines()
    {
        File.WriteAllText(Path.Combine(_root, "g.txt"), "alpha\nbeta\ngamma");

        var result = await _registry.ExecuteAsync("grep", new JsonObject { ["pattern"] = "et" }, _context);

        Assert.Contains("g.txt:2: beta", result.Replace('\\', '/'));
    }

    [Fact]
    public async Task Shell_RunsCommand()
    {
        var result = await _registry.ExecuteAsync("shell",
            new JsonObject { ["command"] = "echo hi", ["timeout_seconds"] = "10" }, _context);

        Assert.Contains("exit code: 0", result);
        Assert.Contains("hi", result);
    }

    [Fact]
    public async Task UnknownTool_ReturnsError()
    {
        var result = await _registry.ExecuteAsync("nope", new JsonObject(), _context);

        Assert.Equal("Error: unknown tool 'nope'", result);
    }

    [Fact]
    public async Task MissingRequiredParameter_ReturnsError()
    {
        var result = await _registry.ExecuteAsync("read_file", new JsonObject(), _context);

        Assert.Contains("missing required parameter 'path'", result);
    }

    [Fact]
    public async Task RelativePathEscape_IsBlocked()
    {
        // Относительный путь не должен выходить из рабочей папки (..): честная ошибка
        // подсказывает использовать абсолютный путь.
        var result = await _registry.ExecuteAsync("read_file",
            new JsonObject { ["path"] = "../../outside.txt" }, _context);

        Assert.Contains("relative path escapes the working folder", result);
    }

    [Fact]
    public async Task AbsolutePath_OutsideWorkingFolder_IsAllowed()
    {
        // Абсолютный путь за пределами рабочей папки разрешён (песочницы нет): отказа по
        // пути не будет — либо успех, либо «file not found», но НЕ «escapes».
        var abs = Path.Combine(Path.GetTempPath(), "qpw_abs_outside_" + Guid.NewGuid().ToString("N") + ".txt");
        var result = await _registry.ExecuteAsync("read_file",
            new JsonObject { ["path"] = abs }, _context);

        Assert.DoesNotContain("escapes", result);
    }

    [Fact]
    public async Task Collections_ArrayParams_ParsedFromJsonStrings()
    {
        var registry = new ToolRegistry(typeof(ToolRegistryTests).Assembly);

        var result = await registry.ExecuteAsync("collections_probe",
            new JsonObject
            {
                ["files"] = "[\"a.txt\",\"b.txt\"]",
                ["counts"] = "[1,2,3]",
                ["mapping"] = "{\"k\":\"v\"}",
                ["flag"] = "True"
            }, _context);

        Assert.Equal("files=a.txt|b.txt;counts=1|2|3;map=k=v;flag=True", result);
    }

    [Fact]
    public async Task Collections_SingleValue_FallsBackToSingleElement()
    {
        var registry = new ToolRegistry(typeof(ToolRegistryTests).Assembly);

        var result = await registry.ExecuteAsync("collections_probe",
            new JsonObject { ["files"] = "only.txt" }, _context);

        Assert.Contains("files=only.txt", result);
        Assert.Contains("counts=;map=;flag=False", result);
    }

    [Fact]
    public async Task Concurrency_RegisterWhileReading_NoCrash_ConsistentSnapshots()
    {
        // MCP-регистрация/отключение идут с фоновых потоков, Definitions читает
        // сборка промпта — реестр должен пережить параллельные мутации и чтения,
        // а каждый снапшот быть целым (отсортированным) на момент выдачи.
        var registry = new ToolRegistry(Array.Empty<IToolProvider>());
        ToolEntry MakeEntry(string name) => new()
        {
            Definition = new ToolDefinition { Name = name, Description = "t", Parameters = new JsonObject() },
            Execute = (_, _, _) => Task.FromResult(new ToolExecutionResult("ok", null))
        };

        var tasks = new List<Task>();
        // Писатели: регистрация + снятие префикса с разных потоков.
        for (var w = 0; w < 4; w++)
        {
            var id = w;
            tasks.Add(Task.Run(async () =>
            {
                for (var i = 0; i < 200; i++)
                {
                    registry.TryRegister(MakeEntry($"tool_{id}_{i % 50:D3}"));
                    registry.UnregisterByPrefix($"tool_{id}_");
                    await Task.Yield();
                }
            }));
        }
        // Читатели: перечисление (как сборка промпта) — без лока, по снапшотам.
        for (var r = 0; r < 4; r++)
        {
            tasks.Add(Task.Run(async () =>
            {
                for (var i = 0; i < 500; i++)
                {
                    var snapshot = registry.Definitions;
                    for (var j = 1; j < snapshot.Count; j++)
                    {
                        Assert.True(string.CompareOrdinal(snapshot[j - 1].Name, snapshot[j].Name) <= 0,
                            $"снапшот не отсортирован: {snapshot[j - 1].Name} > {snapshot[j].Name}");
                    }
                    _ = registry.DefinitionsByGroup(ToolGroup.Core);
                    await Task.Yield();
                }
            }));
        }
        await Task.WhenAll(tasks);
    }
}

[Tool("collections_probe", "test tool with collection parameters")]
public sealed class CollectionsProbeTool : AgentTool
{
    [ToolParameter("files")]
    public string[] Files { get; set; } = Array.Empty<string>();

    [ToolParameter("counts")]
    public List<int> Counts { get; set; } = new();

    [ToolParameter("mapping")]
    public Dictionary<string, string> Mapping { get; set; } = new();

    [ToolParameter("flag")]
    public bool Flag { get; set; }

    public override Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken) =>
        Task.FromResult(
            $"files={string.Join('|', Files)};counts={string.Join('|', Counts)};" +
            $"map={string.Join('|', Mapping.Select(p => p.Key + "=" + p.Value))};flag={Flag}");
}
