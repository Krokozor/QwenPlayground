using System.Diagnostics;
using System.Text;
using System.Xml.Linq;

namespace QwenPlayground.Core.SelfBuild;

public sealed record BuildResult(string Id, int ExitCode, string OutputTail, string? Warnings = null);

/// <summary>Упавший тест (из TRX): имя и первое сообщение ошибки.</summary>
public sealed record FailedTest(string Name, string Error);

public static class SelfBuildService
{
    public static async Task<BuildResult> BuildNextAsync(CancellationToken cancellationToken)
    {
        // Сuffix из GUID (8 hex = 32 бита): две сборки в одну секунду раньше получали
        // один id, а существующий каталог рекурсивно УДАЛЯЛСЯ — вторая сборка могла
        // стирать каталог первой (и активную версию, если она была свежей). С уникальным
        // suffix коллизия исключена, удаление чужого каталога не нужно.
        // Формат id: yyyyMMdd-HHmmss-[0-9a-f]{8} (launcher GC-regex знает оба формата).
        var id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}";

        // Pointer-layout: версия собирается в свой неизменяемый каталог run/<id>.
        // Активацией занимается Launcher (current.txt) — мы каталоги не трогаем.
        var versionDir = SelfBuildPaths.VersionDir(id);
        Directory.CreateDirectory(versionDir);

        var buildLogPath = Path.Combine(versionDir, "build.log");
        var buildSw = System.Diagnostics.Stopwatch.StartNew();
        RebuildEventLog.App($"rebuild: {id}: dotnet build started (→ run/{id})");
        var build = await RunProcessAsync("dotnet",
            $"build \"{SelfBuildPaths.AppProject}\" -c Release -o \"{versionDir}\"",
            cancellationToken);
        File.WriteAllText(buildLogPath, build.Output);
        RebuildEventLog.App($"rebuild: {id}: dotnet build finished (exit {build.ExitCode}, {buildSw.Elapsed.TotalSeconds:F1}s)");

        if (build.ExitCode != 0)
        {
            var tail = Tail(build.Output);
            BuildJournal.Append(SelfBuildPaths.RunRoot, new BuildJournalEntry
            {
                Id = id,
                Timestamp = DateTime.Now,
                BuildExitCode = build.ExitCode,
                BuildOutputTail = tail,
                Status = "failed",
                FailureReason = $"dotnet build exit code {build.ExitCode}",
                Announced = true,
                BuildLogPath = buildLogPath
            });
            return new BuildResult(id, build.ExitCode, tail);
        }

        // verbose-логгер: при падении в журнал попадает текст ошибки (с -v q он обрезался).
        // TRX-логгер: структурированный (локаль-независимый) список упавших тестов — для
        // отчёта «какой тест не прошёл» в начале. Консольный — для читаемого tail.
        var gateTrxPath = Path.Combine(versionDir, "gate-results.trx");
        // Мелкая починка (G): гейт тестирует ТО ЖЕ, что собралось для выкладки:
        // `-c Release` (приложение собрано Release; раньше dotnet test гнал тесты в DEBUG!)
        // + `--filter Category!=Live` (live-тесты на сеть не блокируют гейт; CONTRIBUTING).
        var gateArgs = $"test \"{SelfBuildPaths.TestProject}\" -c Release --nologo -v q --filter \"Category!=Live\" --logger \"console;verbosity=normal\" --logger \"trx;LogFileName={gateTrxPath}\"";

        var gateLogPath = Path.Combine(versionDir, "gate.log");
        var gateSw = System.Diagnostics.Stopwatch.StartNew();
        RebuildEventLog.App($"rebuild: {id}: test gate started (dotnet test, Release, Category!=Live)");
        var gate = await RunProcessAsync("dotnet", gateArgs, cancellationToken);
        var gateAttempt = 1;
        RebuildEventLog.App($"rebuild: {id}: test gate attempt 1 finished (exit {gate.ExitCode}, {gateSw.Elapsed.TotalSeconds:F1}s)");
        if (gate.ExitCode != 0)
        {
            // Flaky-гейт: сразу после build RoslynServiceTests иногда падает на первом прогоне
            // (конкуренция MSBuild). Настоящий сбой упадёт и на повторе.
            File.WriteAllText(gateLogPath, gate.Output);
            RebuildEventLog.App($"rebuild: {id}: test gate retry (flaky-ретрай, +10s пауза)");
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            gateSw.Restart();
            gate = await RunProcessAsync("dotnet", gateArgs, cancellationToken);
            gateAttempt = 2;
            RebuildEventLog.App($"rebuild: {id}: test gate attempt 2 finished (exit {gate.ExitCode}, {gateSw.Elapsed.TotalSeconds:F1}s)");
        }
        File.WriteAllText(gateLogPath, gate.Output);

        if (gate.ExitCode != 0)
        {
            var diag = CaptureDiagnostics();
            var failedTests = ParseFailedTests(gateTrxPath);
            var gateTail = BuildTestFailureReport(gateAttempt, failedTests, gate.Output);
            BuildJournal.Append(SelfBuildPaths.RunRoot, new BuildJournalEntry
            {
                Id = id,
                Timestamp = DateTime.Now,
                BuildExitCode = 0,
                BuildOutputTail = gateTail,
                Status = "failed",
                FailureReason = $"gate: tests failed (exit code {gate.ExitCode}, attempt {gateAttempt}, {failedTests.Count} test(s))",
                Announced = true,
                BuildLogPath = buildLogPath,
                GateLogPath = gateLogPath,
                GateExitCode = gate.ExitCode
            });
            File.WriteAllText(Path.Combine(versionDir, "gate-diagnostics.txt"), diag);
            return new BuildResult(id, gate.ExitCode, gateTail);
        }

        // Ворнинги сборки и гейта — в отчёт (НЕ блокируют: pass остаётся pass для пуша,
        // но предупреждения видны сразу, а не «где-то в build.log»).
        var warnings = ExtractWarnings(build.Output + "\n" + gate.Output);
        var finalTail = Tail(build.Output) + (warnings ?? string.Empty);
        BuildJournal.Append(SelfBuildPaths.RunRoot, new BuildJournalEntry
        {
            Id = id,
            Timestamp = DateTime.Now,
            BuildExitCode = 0,
            BuildOutputTail = finalTail,
            Status = "pending",
            BuildLogPath = buildLogPath,
            GateLogPath = gateLogPath,
            GateExitCode = 0
        });

        // Инструменты (лаунчер/watchdog в launcher/) НЕ деплоятся здесь: rebuild_self
        // требует живого GUI-лаунчера (страховка), а он держит лок на бинари launcher/
        // (MSB3027 — инцидент 2026-10-02 03:34). Деплой инструментов — обязанность
        // rebuild_launcher (GUI закрыт, локов нет). Бинари в launcher/ — self-contained
        // (свои Core.dll), от API приложения в рантайме не зависят.
        RebuildEventLog.App($"rebuild: {id}: build + gate OK — ready for restart (launcher will deploy)");
        return new BuildResult(id, 0, finalTail, warnings);
    }

    /// <summary>
    /// Строки «: warning CODE:» из вывода dotnet, дедуплицированные (одно предупреждение
    /// печатается по разу на каждый проект графа). null — предупреждений нет.
    /// </summary>
    private static string? ExtractWarnings(string dotnetOutput)
    {
        var lines = dotnetOutput.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Contains(": warning ", StringComparison.Ordinal))
            .Distinct()
            .ToList();
        if (lines.Count == 0)
        {
            return null;
        }
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine($"Build warnings: {lines.Count} (non-blocking — pass stays pass, but see them):");
        foreach (var line in lines.Take(20))
        {
            sb.AppendLine("  " + line);
        }
        if (lines.Count > 20)
        {
            sb.AppendLine($"  ... ({lines.Count - 20} more in build.log)");
        }
        return sb.ToString();
    }

    private static async Task<(int ExitCode, string Output)> RunProcessAsync(string fileName, string arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = SelfBuildPaths.WorkspaceRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var process = new Process { StartInfo = startInfo };
        // Два буфера: OutputDataReceived и ErrorDataReceived приходят с РАЗНЫХ потоков
        // (BeginOutputReadLine/BeginErrorReadLine) — общий StringBuilder без синхронизации
        // был data race (потерянные/перепутанные строки в build.log). Порядок между
        // stdout/stderr всё равно не гарантирован — merge в конце тривиальный.
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromMinutes(5), cancellationToken);
        }
        catch (TimeoutException)
        {
            // Без Kill осиротевший dotnet build/test продолжал бы держать obj/ и ломать
            // следующие сборки (см. ShellTool — тот же паттерн).
            TryKillProcessTree(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            // Ход отменён пользователем: процесс-сирота недопустим тем более.
            TryKillProcessTree(process);
            throw;
        }
        return (process.ExitCode, stdout.ToString() + stderr.ToString());
    }

    /// <summary>Процесс мог выйти между исключением и Kill — не мешаем пробросу уборкой.</summary>
    private static void TryKillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string Tail(string text, int cap = 3000) =>
        text.Length <= cap ? text : "...\n" + text[^cap..];

    /// <summary>
    /// Отчёт о падении тест-гейта: НАЧАЛО — список упавших тестов (из TRX, локаль-независимо),
    /// потом tail консоли. Чтобы «что не прошло» было видно сразу, без копания в хвосте.
    /// </summary>
    private static string BuildTestFailureReport(int attempt, List<FailedTest> failedTests, string consoleOutput)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"build OK, gate FAILED (tests, attempt {attempt}): {failedTests.Count} test(s) failed");
        if (failedTests.Count > 0)
        {
            sb.AppendLine("FAILED TESTS:");
            foreach (var (name, error) in failedTests)
            {
                sb.AppendLine($"  - {name}");
                if (!string.IsNullOrWhiteSpace(error))
                {
                    foreach (var line in error.Replace("\r", string.Empty).Split('\n')
                                 .Where(l => l.Trim().Length > 0).Take(3))
                    {
                        sb.AppendLine($"      {line.Trim()}");
                    }
                }
            }
        }
        else
        {
            sb.AppendLine("(TRX не распарсен — детали ниже, в console tail)");
        }
        sb.AppendLine();
        sb.AppendLine("--- console tail ---");
        sb.AppendLine(Tail(consoleOutput, 4000));
        return sb.ToString();
    }

    /// <summary>
    /// Извлечь упавшие тесты из TRX (локаль-независимо: по атрибуту outcome="Failed").
    /// Возвращает (testName, сообщение ошибки). Пустой список — TRX нет/не распарсился.
    /// </summary>
    private static List<FailedTest> ParseFailedTests(string trxPath)
    {
        var failed = new List<FailedTest>();
        try
        {
            if (!File.Exists(trxPath))
            {
                return failed;
            }
            var doc = XDocument.Load(trxPath);
            var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            foreach (var result in doc.Descendants(ns + "UnitTestResult"))
            {
                var outcome = result.Attribute("outcome")?.Value;
                if (!string.Equals(outcome, "Failed", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var name = result.Attribute("testName")?.Value ?? "?";
                var message = result.Descendants(ns + "Message").FirstOrDefault()?.Value ?? string.Empty;
                failed.Add(new FailedTest(name, message));
            }
        }
        catch
        {
            // TRX бит/отсутствует — отчёт упадёт на console tail
        }
        return failed;
    }

    /// <summary>
    /// Снимок окружения при падении гейта: dotnet/MSBuild-процессы, память.
    /// Для диагностики конкуренции (flaky RoslynServiceTests).
    /// </summary>
    private static string CaptureDiagnostics()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Diagnostics captured at {DateTime.Now:O}");
        sb.AppendLine();

        // dotnet и MSBuild процессы
        sb.AppendLine("=== dotnet / MSBuild processes ===");
        try
        {
            var processes = Process.GetProcessesByName("dotnet")
                .Concat(Process.GetProcessesByName("MSBuild"))
                .ToList();
            if (processes.Count == 0)
            {
                sb.AppendLine("(none)");
            }
            foreach (var p in processes)
            {
                using (p)
                {
                    sb.AppendLine($"PID={p.Id} Name={p.ProcessName} WorkingSet={p.WorkingSet64 / 1024 / 1024}MB StartTime={p.StartTime:O}");
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"(error: {ex.Message})");
        }
        sb.AppendLine();

        // Свободная память
        sb.AppendLine("=== Memory ===");
        try
        {
            var gc = GC.GetGCMemoryInfo();
            sb.AppendLine($"TotalAvailableMemoryBytes={gc.TotalAvailableMemoryBytes / 1024 / 1024}MB");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"(error: {ex.Message})");
        }

        return sb.ToString();
    }

    public static void RequestRestart(string buildId, string? file = null) =>
        File.WriteAllText(file ?? SelfBuildPaths.RestartRequestFile, buildId);

    /// <summary>
    /// Прочитать запрос без удаления. Consume — только после успешного запуска
    /// деплоера: если Process.Start упал, запрос остаётся, и turn-end-путь
    /// (TurnPipeline.RestartInto) ещё может запустить деплоера.
    /// </summary>
    public static string? PeekRestartRequest(string? file = null)
    {
        var path = file ?? SelfBuildPaths.RestartRequestFile;
        if (!File.Exists(path))
        {
            return null;
        }
        var buildId = File.ReadAllText(path).Trim();
        return buildId.Length > 0 ? buildId : null;
    }

    public static string? ConsumeRestartRequest(string? file = null)
    {
        var path = file ?? SelfBuildPaths.RestartRequestFile;
        if (!File.Exists(path))
        {
            return null;
        }
        var buildId = File.ReadAllText(path).Trim();
        File.Delete(path);
        return buildId.Length > 0 ? buildId : null;
    }

    public static void WriteHandshake()
    {
        if (SelfBuildPaths.TryGetDeployedRunRoot(out _))
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "ok.marker"), DateTime.Now.ToString("O"));
        }
    }
}
