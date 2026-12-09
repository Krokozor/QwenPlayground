using System.Xml;
using Microsoft.CodeAnalysis;
using QwenPlayground.Core.Crash;
using QwenPlayground.Core.Tools;

namespace QwenPlayground.Core.SelfBuild;

/// <summary>
/// rebuild_self — рискованная операция: приложение пересобирает СОБСТВЕННЫЙ рантайм.
///
/// МОДЕЛЬ БЕЗОПАСНОСТИ (почему операция допустима и что её охраняет):
///
/// Ничего изнутри приложения не гарантирует, что новая версия будет работать. Тест-гейт
/// покрывает тупые ошибки в лучшем случае; логический краш новой версии старая версия
/// увидеть не может — она уже мёртва к моменту, когда новый код пошёл бы в исполнение.
///
/// Единственная гарантия — ЛАУНЧЕР (внешний процесс, «следующий островок безопасности»).
/// Деплоер — headless-инстанс лаунчера (pointer-режим), который приложение запускает
/// САМО перед выходом (MainViewModel.RestartRequested; fallback — turn-end-путь
/// TurnPipeline.RestartInto): ждёт exit старого процесса → pointer → старт новой версии
/// → handshake (30 с, ok.marker в MainWindow Loaded) → либо OK, либо kill + rollback.
/// Прыжок либо на новый островок, либо назад на старый — третьего исхода нет. GUI-лаунчер
/// в деплое НЕ участвует (он не наблюдает выход приложения — ошибка модели 2026-10-02,
/// когда «закрытый GUI» считали причиной; реальные инциденты 01:07 и 03:51 — mid-turn-
/// выход без деплоера, фикс: деплоер запускается в общем RestartRequested). Гарантию
/// НЕЛЬЗЯ воспроизвести изнутри приложения: self-launch без handshake/rollback
/// (попытка 2026-10-02, отклонена владельцем) скомпрометировал бы её.
///
/// Поэтому ПЕРЕД ребилдом проверяется страховка (CheckRestartSafety, в самом начале
/// ExecuteAsync): GUI-лаунчер запущен (точка контроля владельца) и инстанс ровно ОДИН
/// (два лаунчера ломали deploy — 2026-10-01 15:27, MSB3027), watchdog в строю (фиксирует
/// смерть процесса). Без исправной страховки ребилд НЕ выполняется: приложение живо,
/// объяснение — открыть лаунчер и повторить rebuild_self.
/// </summary>
[Tool("rebuild_self",
    "Rebuild the QwenPlayground application itself from source and restart into the new version. " +
    "Use after modifying the application's own code. Runs a pre-check (XAML XML validation + Roslyn " +
    "C# diagnostics), then the full dotnet build (runs the XAML compiler) and the test gate. " +
    "On failure returns the errors; fix them and call again. " +
    "SAFETY: the restart is guaranteed by the launcher — a headless instance (pointer mode) the app " +
    "starts before exiting: wait for old process exit → pointer → start → handshake (30s) → OK or " +
    "rollback to the old version. Pre-rebuild check: the launcher GUI must be running (exactly one " +
    "instance) and the watchdog alive; otherwise the tool REFUSES to build. " +
    "XAML: invalid XML (e.g. a raw '<' in an attribute) is reported directly with file:line:col. " +
    "XAML bindings / x:Name issues are caught by the full build with MC#### codes.", Order = 460)]
public sealed class RebuildSelfTool : AgentTool
{
    // Общий Roslyn-воркспейс (см. RoslynService.Shared). Pre-check гоняет его в отдельном
    // потоке с жёстким таймаутом (CollectRoslynErrors), чтобы висящий MSBuild-воркспейс
    // не блокировал rebuild_self.
    private static readonly Roslyn.RoslynService Service = Roslyn.RoslynService.Shared;

    public override async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        // ПРОВЕРКА СТРАХОВКИ — ПЕРВОЕ, до любой работы (см. safety model в шапке класса):
        // без исправного лаунчера ребилд оставляет приложение без возврата на старую версию.
        var safety = CheckRestartSafety();
        if (safety is not null)
        {
            RebuildEventLog.App($"rebuild_self: REFUSED — {safety}");
            return $"Error: {safety}";
        }
        RebuildEventLog.App("rebuild_self: requested — safety OK (launcher GUI: 1 instance, watchdog: alive)");

        // СНАПШОТ ДО БИЛДА: коммит всего дерева в refs/snapshots/<ts> (последние 10).
        // Страховка от «новая версия сломала код» (инцидент: Muse 1.3 в OpenCode
        // уничтожил переносы строк в MainViewModel.cs через shell-regex — владелец
        // чинил руками). Не блокирует билд при сбое — лог + отчёт.
        RebuildEventLog.App("rebuild_self: snapshot started");
        var snapshotRef = TakePreBuildSnapshot();
        RebuildEventLog.App($"rebuild_self: snapshot done ({snapshotRef})");

        // XAML-валидация: Roslyn не гоняет XAML-компилятор, поэтому невалидный XML в .xaml
        // (сырой '<' в атрибуте и т.п.) проявляется как ложный CS0103 'InitializeComponent'.
        // Проверяем XML напрямую — корневая причина с точной строкой/колонкой.
        RebuildEventLog.App("rebuild_self: XAML check started");
        var xamlErrors = CollectXamlXmlErrors();
        RebuildEventLog.App($"rebuild_self: XAML check done ({xamlErrors.Count} error(s))");
        var roslynErrors = await CollectRoslynErrors(cancellationToken);
        var allErrors = xamlErrors.Concat(roslynErrors).ToList();
        RebuildEventLog.App($"rebuild_self: pre-check done ({xamlErrors.Count} XAML, {roslynErrors.Count} Roslyn problem(s))");
        if (allErrors.Count > 0)
        {
            return $"Error: {allErrors.Count} problem(s) found; fix them before rebuilding:\n" +
                   string.Join('\n', allErrors);
        }

        // Rebuild-окно в rebuild_self НЕ открывается: деплой инструментов (единственная
        // причина убивать watchdog) из app-сборки убран — GUI-лаунчер должен быть жив
        // (страховка), а он держит лок на бинари launcher/. Окно остаётся в
        // rebuild_launcher (там GUI закрыт).
        var result = await SelfBuildService.BuildNextAsync(cancellationToken);
        if (result.ExitCode != 0)
        {
            return $"Error: build failed (exit code {result.ExitCode}). Fix the errors and call rebuild_self again.\n{result.OutputTail}";
        }

        // Git status: где мы, что запушено. Пуш — только если включён в настройках.
        var gitInfo = GetGitStatus();
        var pushInfo = MaybePush();

        SelfBuildService.RequestRestart(result.Id);
        RebuildEventLog.App($"rebuild_self: restart requested for build {result.Id} — app exits now; launcher deploys (handshake 30s + rollback)");
        // Приложение само выходит (App-хук): если продолжить ход, UI-поток останется занят —
        // graceful-kill watchdog'а не дождётся закрытия, и новый процесс запустится рядом со
        // старым (два процесса, общие сессии — инцидент 2026-09-23).
        QwenPlayground.Core.Main.Main.Instance?.RestartRequested?.Invoke();
        // Ворнинги (если были) — в конце отчёта: не блокируют, но должны быть видны.
        var warningsInfo = result.Warnings is null ? string.Empty : $"\n{result.Warnings}";
        return $"Build {result.Id} succeeded. The application will now restart into the new version.\n" +
               $"Git: {gitInfo}\nSnapshot: {snapshotRef}" +
               (pushInfo is null ? string.Empty : $"\n{pushInfo}") + warningsInfo;
    }

    /// <summary>
    /// Проверка страховки перед ребилдом (safety model в шапке класса). null — страховка
    /// в строю; иначе — причина отказа (приложение продолжает жить, ничего не сломано).
    /// </summary>
    private static string? CheckRestartSafety()
    {
        var launchers = System.Diagnostics.Process.GetProcessesByName("QwenPlayground.Launcher");
        try
        {
            if (launchers.Length == 0)
            {
                return "launcher GUI is not running. The launcher is the guarantee of a safe restart " +
                       "(handshake 30s + rollback to the old version); without it the app would exit and " +
                       "nobody would start the new version (incident 2026-10-02 01:07). Open the launcher " +
                       "and call rebuild_self again.";
            }
            if (launchers.Length > 1)
            {
                return $"there are {launchers.Length} launcher instances — exactly one is required " +
                       "(two simultaneous launchers broke the watchdog deploy on 2026-10-01 15:27, MSB3027). " +
                       "Close the extra ones and call rebuild_self again.";
            }
        }
        finally
        {
            foreach (var launcher in launchers)
            {
                launcher.Dispose();
            }
        }

        // Watchdog — стража процесса (фиксирует нативную смерть в crash-лог). В dev-сборке
        // exe может отсутствовать (TryStart — no-op) — тогда не блокируем.
        var watchdogExe = Path.Combine(SelfBuildPaths.LauncherDir, WatchdogLauncher.WatchdogExeName);
        if (File.Exists(watchdogExe) && !WatchdogLauncher.IsWatchdogRunning())
        {
            return "the watchdog is not running (the guardian that records process death). This is " +
                   "abnormal — EnsureAlive (20s heartbeat) should have started it. Restart the app and " +
                   "call rebuild_self again.";
        }
        return null;
    }

    /// <summary>
    /// Краткий git-статус для логирования в результат rebuild: где HEAD и сколько коммитов
    /// не запушено (только КОНСТАТАЦИЯ — пуш не делает; пуш — MaybePush по настройке).
    /// </summary>
    private static string GetGitStatus()
    {
        var root = SelfBuildPaths.WorkspaceRoot;
        var (_, head) = RunGit(root, "log -1 --oneline");
        if (string.IsNullOrEmpty(head))
        {
            return "not a git repo";
        }
        var (_, upstream) = RunGit(root, "rev-parse --verify -q @{u}");
        if (string.IsNullOrEmpty(upstream))
        {
            return $"{head} (no upstream)";
        }
        var (_, unpushed) = RunGit(root, "rev-list --count @{u}..HEAD");
        return unpushed == "0"
            ? $"{head} (up-to-date with origin)"
            : $"{head} ({unpushed} unpushed commit(s))";
    }

    /// <summary>
    /// Пуш после успешного билда, только если включён в настройках (PushOnRebuild, по умолчанию
    /// выкл): git push уже закоммиченных коммитов. Инструмент НЕ коммитит — коммиты делает
    /// владелец/агент явно. null — пуш выключен.
    /// Направление: PushRepo (URL/remote, например форк) — если задан; иначе текущий upstream.
    /// </summary>
    private static string? MaybePush()
    {
        var settings = Settings.AppSettings.Get();
        if (!settings.PushOnRebuild)
        {
            return null;
        }
        var root = SelfBuildPaths.WorkspaceRoot;

        string[] pushArgs;
        if (!string.IsNullOrWhiteSpace(settings.PushRepo))
        {
            var repo = settings.PushRepo.Trim();
            // PushRepo — модель-управляемая настройка: значение, начинающееся с '-',
            // git распарсит как ОПЦИЮ (например --upload-pack=...) — инъекция поведения
            // git через «куда пушить». Отклоняем явно.
            if (repo.StartsWith('-'))
            {
                return $"push: refused — PushRepo starts with '-' (git would parse it as an option): {repo}";
            }
            // Явное направление (форк): HEAD текущей ветки → main цели.
            // ArgumentList (не строка): значения не склеиваются в командную строку.
            pushArgs = new[] { "push", repo, "HEAD:main" };
        }
        else
        {
            var (_, upstream) = RunGit(root, "rev-parse --verify -q @{u}");
            if (string.IsNullOrEmpty(upstream))
            {
                return "push: no upstream — skipped (укажите «куда пушить» в настройках или установите upstream)";
            }
            pushArgs = new[] { "push" };
        }

        var (code, output) = RunGit(root, pushArgs, timeoutMs: 60000);
        return code == 0
            ? $"push: ok ({(output.Length > 0 ? output : "nothing to push")})"
            : $"push: FAILED (exit {code}) — {output}";
    }

    /// <summary>
    /// Снапшот рабочего дерева перед ребилдом: коммит ВСЕГО (tracked + untracked, включая
    /// незакоммиченные правки) в refs/snapshots/&lt;timestamp&gt; — точка возврата, если новая
    /// версия или её эффекты сломают код. Механика: ВРЕМЕННЫЙ индекс (GIT_INDEX_FILE) —
    /// индекс/HEAD владельца не трогаем; write-tree + commit-tree (родитель — HEAD) +
    /// update-ref. GC: держим последние 10 (имена ref'ов сортируются по timestamp-префиксу).
    /// Возвращает имя ref'а (или причину пропуска/сбоя) — в отчёт и RebuildEventLog.
    /// </summary>
    private static string TakePreBuildSnapshot()
    {
        var root = SelfBuildPaths.WorkspaceRoot;
        var (_, inside) = RunGit(root, "rev-parse --is-inside-work-tree");
        if (inside != "true")
        {
            return "skipped (workspace is not a git repo)";
        }
        var tempIndex = Path.Combine(Path.GetTempPath(), $"qp-snap-{Guid.NewGuid():N}.idx");
        try
        {
            var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = tempIndex };
            var (addCode, addOut) = RunGit(root, new[] { "add", "-A" }, timeoutMs: 60000, env: env);
            if (addCode != 0)
            {
                return $"FAILED (git add -A exit {addCode}: {addOut})";
            }
            var (_, tree) = RunGit(root, new[] { "write-tree" }, env: env);
            if (string.IsNullOrEmpty(tree))
            {
                return "FAILED (git write-tree returned empty)";
            }
            var (_, head) = RunGit(root, "rev-parse HEAD");
            var message = $"pre-rebuild snapshot {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
            var commitArgs = string.IsNullOrEmpty(head)
                ? new[] { "commit-tree", tree, "-m", message }
                : new[] { "commit-tree", tree, "-p", head, "-m", message };
            var (commitCode, commit) = RunGit(root, commitArgs);
            if (commitCode != 0 || string.IsNullOrEmpty(commit))
            {
                return $"FAILED (git commit-tree exit {commitCode}: {commit})";
            }
            var refName = $"refs/snapshots/{DateTime.Now:yyyyMMdd-HHmmssfff}";
            var (refCode, refOut) = RunGit(root, new[] { "update-ref", refName, commit });
            if (refCode != 0)
            {
                return $"FAILED (git update-ref exit {refCode}: {refOut})";
            }
            // GC: держим последние 10 снапшотов (остальное — старые, откат уже маловероятен).
            var (_, refs) = RunGit(root, new[] { "for-each-ref", "--format=%(refname)", "refs/snapshots/" });
            var names = refs.Split('\n', StringSplitOptions.RemoveEmptyEntries).OrderBy(n => n).ToList();
            for (var i = 0; i < names.Count - 10; i++)
            {
                RunGit(root, new[] { "update-ref", "-d", names[i] });
            }
            RebuildEventLog.App($"rebuild_self: snapshot {refName} → {commit[..Math.Min(8, commit.Length)]}");
            return refName;
        }
        catch (Exception exception)
        {
            return $"FAILED ({exception.Message})";
        }
        finally
        {
            try
            {
                File.Delete(tempIndex);
            }
            catch
            {
                // временный файл в temp — не критично.
            }
        }
    }

    private static (int ExitCode, string Output) RunGit(string workingDir, string[] args, int timeoutMs = 10000,
        IDictionary<string, string>? env = null)
        => RunGitCore(workingDir, args, timeoutMs, env);

    private static (int ExitCode, string Output) RunGit(string workingDir, string args, int timeoutMs = 10000)
        => RunGitCore(workingDir, args.Split(' ', StringSplitOptions.RemoveEmptyEntries), timeoutMs, null);

    private static (int ExitCode, string Output) RunGitCore(string workingDir, string[] args, int timeoutMs,
        IDictionary<string, string>? env)
    {
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo("git")
            {
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (env is not null)
            {
                foreach (var (key, value) in env)
                {
                    startInfo.Environment[key] = value;
                }
            }
            // ArgumentList (не строка Arguments): значения не склеиваются в командную
            // строку — инъекция аргументов через модель-управляемые значения невозможна
            // (в дополнение к проверке «не начинается с -» в MaybePush).
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }
            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process is null) return (-1, "");
            // НЕБЛОКИРУЮЩЕЕ чтение (BeginOutputReadLine/BeginErrorReadLine) + WaitForExit(timeout).
            // Старый ReadToEnd() блокировал вызывающий поток до EOF БЕЗ таймаута: если git-процесс
            // виси́т (лок/медленный диск), ReadToEnd висел вечно и WaitForExit(timeout) не
            // достигался (инциденты rebuild_self 21:48/01:25/12:00/13:17 — висяк до "pre-check done").
            var stdoutSb = new System.Text.StringBuilder();
            var stderrSb = new System.Text.StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdoutSb.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderrSb.AppendLine(e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var exited = process.WaitForExit(timeoutMs);
            if (!exited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (-2, $"git TIMED OUT after {timeoutMs}ms: {string.Join(' ', args)}");
            }
            // Короткая пауза: DataReceived-потоки могут доесть хвост буфера после exit.
            Thread.Sleep(200);
            var stdout = stdoutSb.ToString().Trim();
            var stderr = stderrSb.ToString().Trim();
            var output = (stdout + (stderr.Length > 0 ? (stdout.Length > 0 ? " " : "") + stderr : "")).Trim();
            return (process.ExitCode, output);
        }
        catch
        {
            return (-1, "");
        }
    }

    /// <summary>
    /// Прямая валидация .xaml как XML: ловит невалидный XML (сырой '&lt;'/'&gt;' в атрибуте,
    /// незакрытый тег) с точной строкой/колонкой ДО того, как Roslyn покажет ложный каскад
    /// 'InitializeComponent не существует'. Только синтаксис XML — привязки/x:Name судит
    /// реальный dotnet build (MC####).
    /// </summary>
    private static List<string> CollectXamlXmlErrors()
    {
        var errors = new List<string>();
        var srcDir = Path.Combine(SelfBuildPaths.WorkspaceRoot, "src");
        if (!Directory.Exists(srcDir))
        {
            return errors;
        }
        foreach (var file in Directory.EnumerateFiles(srcDir, "*.xaml", SearchOption.AllDirectories))
        {
            try
            {
                using var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
                while (reader.Read())
                {
                }
            }
            catch (XmlException ex)
            {
                var rel = Path.GetRelativePath(SelfBuildPaths.WorkspaceRoot, file);
                var line = ex.LineNumber > 0 ? ex.LineNumber.ToString() : "?";
                var col = ex.LinePosition > 0 ? ex.LinePosition.ToString() : "?";
                errors.Add($"XAML {rel}:{line}:{col}: {ex.Message}");
            }
            catch
            {
                // файл не прочитался — пропускаем (не ломаем гейт)
            }
            if (errors.Count >= 50)
            {
                break;
            }
        }
        return errors;
    }

    private static async Task<List<string>> CollectRoslynErrors(CancellationToken cancellationToken)
    {
        // Pre-check в отдельном потоке + жёсткий WaitAsync(60s). Висящий MSBuild-воркспейс
        // (file lock / состояние после правок) не должен вешать rebuild_self: превысили —
        // пропускаем pre-check (dotnet build — настоящий гейт, всё равно всё поймает).
        // Остаточный риск: если MSBuild starve-ит thread-pool, WaitAsync может не зафайрить
        // (инцидент 2026-10-24 12:00) — но настоящий корень висяков (git-снапшот,
        // блокирующий ReadToEnd) уже починен, так что pre-check больше не вешает rebuild.
        var preCheckTask = Task.Run(() => CollectRoslynErrorsCore(cancellationToken));
        try
        {
            return await preCheckTask.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
        }
        catch (TimeoutException)
        {
            RebuildEventLog.App("rebuild_self: Roslyn pre-check HARD TIMED OUT (60 s) — skipped (MSBuild workspace stuck); build is the real gate and will catch errors");
            return new List<string>();
        }
        // OperationCanceledException (отмена хода) и прочие ошибки — прокидываем (не глотаем).
    }

    /// <summary>
    /// Тело pre-check; выполняется в отдельном потоке (жёсткий таймаут — снаружи, в
    /// <see cref="CollectRoslynErrors"/>). MSBuild-оценка может блокировать поток без
    /// наблюдения token — поэтому асинхронные методы здесь дожидаются синхронно
    /// (GetAwaiter().GetResult), а прерывание обеспечивает только внешний WaitAsync.
    /// </summary>
    private static List<string> CollectRoslynErrorsCore(CancellationToken cancellationToken)
    {
        var solution = Service.GetSolutionAsync(cancellationToken).GetAwaiter().GetResult();
        var errors = new List<string>();

        // Граф билда (фаза 2, 2026-11-04): pre-check гоняет ТОЛЬКО проекты, которые
        // компилирует `dotnet build <AppProject>` — App + транзитивные ProjectReferences
        // (Core, Pigeon.Client). Остальные проекты солюшена (Pigeon.Server/Bridge,
        // Launcher, Watchdog, Harness, тесты) в билд приложения НЕ входят: их ошибки
        // не должны блокировать rebuild (противоречие, найденное аудитом 2026-11-04),
        // а их чистота — не гарантия. Граф строим по ссылкам, а не хардкодом имён:
        // владелец добавит ProjectReference — pre-check сам подхватит новый проект.
        var appProject = solution.Projects.FirstOrDefault(p =>
            string.Equals(p.FilePath, SelfBuildPaths.AppProject, StringComparison.OrdinalIgnoreCase));
        var appPath = appProject?.FilePath;
        IEnumerable<Microsoft.CodeAnalysis.Project> targets;
        if (appProject is null || appPath is null)
        {
            // Консервативно: App в солюшене не найден (или in-memory, без FilePath) — всё.
            targets = solution.Projects;
        }
        else
        {
            var graph = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { appPath };
            var queue = new Queue<Microsoft.CodeAnalysis.Project>();
            queue.Enqueue(appProject);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var reference in current.ProjectReferences)
                {
                    var referenced = solution.GetProject(reference.ProjectId);
                    var referencedPath = referenced?.FilePath;
                    // In-memory проект (без FilePath) в граф по путям не входит — пропускаем.
                    if (referenced is not null && referencedPath is not null && graph.Add(referencedPath))
                    {
                        queue.Enqueue(referenced);
                    }
                }
            }
            targets = solution.Projects.Where(p => p.FilePath is not null && graph.Contains(p.FilePath));
        }

        foreach (var project in targets)
        {
            var compilation = project.GetCompilationAsync(cancellationToken).GetAwaiter().GetResult();
            if (compilation is null)
            {
                continue;
            }
            foreach (var diagnostic in compilation.GetDiagnostics(cancellationToken))
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error)
                {
                    continue;
                }
                var position = diagnostic.Location.GetLineSpan();
                var rawPath = position.Path;
                // Roslyn не гоняет XAML-компилятор: CS0103/CS0117 в code-behind
                // (.xaml.cs) на сгенерированные XAML-члены — ложные; их ловит build.
                if (rawPath is not null &&
                    rawPath.EndsWith(".xaml.cs", StringComparison.OrdinalIgnoreCase) &&
                    (diagnostic.Id == "CS0103" || diagnostic.Id == "CS0117"))
                {
                    continue;
                }
                var path = rawPath is not null
                    ? Path.GetRelativePath(SelfBuildPaths.WorkspaceRoot, rawPath)
                    : "?";
                errors.Add($"{diagnostic.Id} {path}:{position.StartLinePosition.Line + 1}: {diagnostic.GetMessage()}");
                if (errors.Count >= 50)
                {
                    return errors;
                }
            }
        }
        return errors;
    }
}
