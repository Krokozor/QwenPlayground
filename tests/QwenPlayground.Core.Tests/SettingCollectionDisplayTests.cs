using QwenPlayground.Core.Mcp;
using QwenPlayground.Core.SelfBuild;
using QwenPlayground.Core.Settings;
using QwenPlayground.Core.Tools;
using QwenPlayground.Core.Tools.Builtins;

namespace QwenPlayground.Core.Tests;

/// <summary>
/// Агентское отображение коллекций в get_settings: List&lt;string&gt;, List&lt;Poco&gt;,
/// Dictionary — содержимым, а не «System.Collections.Generic.List`1[...]».
/// </summary>
public sealed class SettingCollectionDisplayTests
{
    [Fact]
    public void FormatValueLines_NullAndEmpty()
    {
        Assert.Equal(["(null)"], SettingDisplay.FormatValueLines(null));
        Assert.Equal(["(empty)"], SettingDisplay.FormatValueLines(new List<string>()));
        Assert.Equal(["(empty)"], SettingDisplay.FormatValueLines(new Dictionary<string, string>()));
    }

    [Fact]
    public void FormatValueLines_StringList_OneLine()
    {
        var lines = SettingDisplay.FormatValueLines(new List<string> { "V:\\Projects\\Game", "D:\\Data" });

        Assert.Equal(["[V:\\Projects\\Game, D:\\Data]"], lines);
    }

    [Fact]
    public void FormatValueLines_StringList_TruncatesLongEntries()
    {
        var longPath = "V:\\" + new string('x', 100);
        var lines = SettingDisplay.FormatValueLines(new List<string> { longPath });

        Assert.Single(lines);
        // Обрезка — внутри скобок: [V:\xxx…], полный путь не печатается.
        Assert.Contains("…", lines[0]);
        Assert.DoesNotContain(longPath, lines[0]);
    }

    [Fact]
    public void FormatValueLines_PocoList_CounterPlusItemLines()
    {
        var servers = new List<McpServerConfig>
        {
            new() { Name = "test", Enabled = true, Transport = "stdio", Command = "python mcp_test_server.py", Description = "Local test server" },
            new() { Name = "hf", Transport = "http", Url = "https://huggingface.co/mcp" },
        };

        var lines = SettingDisplay.FormatValueLines(servers);

        Assert.Equal("2 entries", lines[0]);
        Assert.Equal(3, lines.Length);
        // Name — меткой, пустые поля (Enabled=false по дефолту? нет — true; Command/Url пустые) пропускаются.
        Assert.StartsWith("test: ", lines[1]);
        Assert.Contains("stdio", lines[1]);
        Assert.Contains("python mcp_test_server.py", lines[1]);
        Assert.StartsWith("hf: ", lines[2]);
        Assert.Contains("https://huggingface.co/mcp", lines[2]);
        // Пустые строки (Command у hf, Url у test) не печатаются.
        Assert.DoesNotContain("Command=", lines[2]);
    }

    [Fact]
    public void FormatValueLines_PocoItem_NestedCollections_AsCount()
    {
        var server = new McpServerConfig
        {
            Name = "unity",
            Enabled = true,
            Transport = "stdio",
            Command = "dotnet relay.dll",
            Args = new List<string> { "--project-path", "V:\\Game" },
            Env = new Dictionary<string, string> { ["PATH"] = "C:\\bin" },
        };

        var lines = SettingDisplay.FormatValueLines(new List<McpServerConfig> { server });

        Assert.Equal("1 entries", lines[0]);
        Assert.Contains("unity:", lines[1]);
        // Вложенные коллекции — счётчиком, не развёрнутым ToString.
        Assert.Contains("(2)", lines[1]);
        Assert.Contains("(1)", lines[1]);
        Assert.DoesNotContain("System.Collections", lines[1]);
    }

    [Fact]
    public void FormatValueLines_Dictionary_KeyEqualsValue()
    {
        var lines = SettingDisplay.FormatValueLines(new Dictionary<string, string> { ["A"] = "1", ["B"] = "2" });

        Assert.Equal(["{A=1, B=2}"], lines);
    }

    [Fact]
    public void FormatLines_SecretProperty_StillMasked()
    {
        var prop = typeof(SecretProbeSettings).GetProperty(nameof(SecretProbeSettings.ApiToken))!;

        Assert.Equal(["<hidden — set, 7 chars>"], SettingDisplay.FormatLines(prop, "secret1"));
        Assert.Equal(["<hidden — empty>"], SettingDisplay.FormatLines(prop, string.Empty));
    }

    [Fact]
    public async Task GetSettings_Output_NeverPrintsGenericTypeNames()
    {
        var result = await new GetSettingTool().ExecuteAsync(
            new ToolContext(SelfBuildPaths.WorkspaceRoot), CancellationToken.None);

        // До фикса: «System.Collections.Generic.List`1[...]» в строках коллекций.
        Assert.DoesNotContain("System.Collections.Generic", result);
        // Списки POCO — счётчиком + построчно.
        var mcpLine = result.Split('\n').First(l => l.StartsWith("- McpServers ("));
        Assert.DoesNotContain("List`1[", mcpLine);
    }

    [Fact]
    public async Task GetSettings_McpServers_ListedPerEntry()
    {
        var settings = AppSettings.Get();
        if (settings.McpServers.Count == 0)
        {
            return; // без серверов проверять нечего
        }
        var result = await new GetSettingTool().ExecuteAsync(
            new ToolContext(SelfBuildPaths.WorkspaceRoot), CancellationToken.None);

        Assert.Contains($"{settings.McpServers.Count} entries", result);
        foreach (var server in settings.McpServers)
        {
            if (!string.IsNullOrEmpty(server.Name))
            {
                Assert.Contains($"- {server.Name}: ", result);
            }
        }
    }
}
