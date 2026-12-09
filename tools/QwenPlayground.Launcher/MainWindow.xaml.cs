using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QwenPlayground.Core.SelfBuild;

namespace QwenPlayground.Launcher;

public partial class MainWindow : Window
{
    private LauncherConfig _config = null!;

    public MainWindow()
    {
        InitializeComponent();
        _config = LauncherConfig.Load();
        RefreshStatus();
        BuildToolsPanel();
        BuildEnvPanel();
        LoadPigeonPanel();
        LoadRigPanel();
        LoadSettingsTab();
        _ = AutoSyncCheckAsync();
        _ = FillRepoFromOriginAsync();
        _ = RigAutoStartCheckAsync();
    }

    /// <summary>
    /// Автозапуск QwenRig (RigAutoStart): если харнесс не запущен и rig не отвечает —
    /// поднимается standalone. Если харнесс запущен — ничего: его MCP-вотчдог owns rig.
    /// </summary>
    private async Task RigAutoStartCheckAsync()
    {
        if (!_config.RigAutoStart) return;
        if (RigService.IsAppRunning()) return;
        var (ok, msg) = await RigService.StartAsync(ToolRoot);
        RigStatusText.Text = msg;
        _ = LogAsync("rig autostart: " + msg);
    }

    /// <summary>
    /// Если в конфиге репозиторий не задан — показываем origin текущего клона
    /// (форк видит свой remote, а не URL владельца). Только отображение: в конфиг
    /// значение пишется при явном сохранении настроек.
    /// </summary>
    private async Task FillRepoFromOriginAsync()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_config.Repo))
            {
                return;
            }
            if (!GitService.IsGitRepo(SelfBuildPaths.WorkspaceRoot))
            {
                return;
            }
            var url = await GitService.GetRemoteUrlAsync();
            if (!string.IsNullOrWhiteSpace(url))
            {
                Dispatcher.Invoke(() => RepoUrlBox.Text = url);
            }
        }
        catch
        {
            // Отображение — best-effort.
        }
    }

    // ===== Статус =====

    private void RefreshStatus()
    {
        var versionId = SwapService.CurrentVersionId();
        VersionText.Text = versionId is null
            ? "активной версии нет"
            : $"активная версия: {versionId}";

        var last = BuildJournal.Load(SelfBuildPaths.RunRoot).LastOrDefault();
        BuildStatusText.Text = last is null
            ? string.Empty
            : $"последняя сборка: {last.Id} — {last.Status}" + (last.FailureReason is null ? "" : $" ({last.FailureReason})");

        if (GitService.IsGitRepo(SelfBuildPaths.WorkspaceRoot))
        {
            _ = UpdateGitStatusAsync();
        }
        else
        {
            GitStatusText.Text = "git: не инициализирован";
        }

        var logPath = Path.Combine(SelfBuildPaths.RunRoot, "launcher.log");
        if (File.Exists(logPath))
        {
            var lines = File.ReadAllLines(logPath);
            LogBox.Text = string.Join(Environment.NewLine, lines.TakeLast(20));
            LogBox.ScrollToEnd();
        }
    }

    private async Task UpdateGitStatusAsync()
    {
        try
        {
            var head = await GitService.GetHeadCommitAsync();
            var hasUpdates = await GitService.HasRemoteUpdatesAsync();
            GitStatusText.Text = head is null
                ? "git: ?"
                : $"git: {head}" + (hasUpdates ? "  ⬇ есть обновления" : "");
        }
        catch
        {
            GitStatusText.Text = "git: ошибка";
        }
    }

    // ===== Инструменты =====

    /// <summary>
    /// Корень, относительно которого живут инструменты. Из настроек (поле «Корень проекта»),
    /// иначе autodetect по QwenPlayground.slnx — раньше поле было no-op: сохранялось, но
    /// пути инструментов всегда считались от SelfBuildPaths.
    /// </summary>
    private string ToolRoot => _config.EffectiveWorkspaceRoot;

    private void BuildToolsPanel()
    {
        ToolsPanel.Children.Clear();
        var successBrush = (Brush)FindResource("SuccessBrush");
        var errorBrush = (Brush)FindResource("ErrorBrush");
        var dimBrush = (Brush)FindResource("DimBrush");

        foreach (var (name, tool) in _config.Tools)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };

            // Имя + статус
            var installed = ToolManager.IsInstalled(tool, ToolRoot);
            var nameBlock = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            nameBlock.Children.Add(new TextBlock
            {
                Text = installed ? "● " : "○ ",
                Foreground = installed ? successBrush : errorBrush,
                FontSize = 12
            });
            nameBlock.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold
            });
            row.Children.Add(nameBlock);

            // Версия / статус
            var statusText = new TextBlock
            {
                Text = installed ? "установлен" : "не установлен",
                FontSize = 11,
                Foreground = dimBrush,
                Margin = new Thickness(8, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(statusText);

            // Установленному инструменту место в строке отдаёт зонду версии: «Проверить
            // обновления» — про сборку, а не про наличие. Не установленному — «Скачать».
            // Если проверка найдёт обновление (или метаданных нет), кнопка ПЕРЕКЛЮЧАЕТСЯ
            // в «Скачать» — сообщение проверки обещает именно эту кнопку (баг 2026-09-29:
            // «нажмите «Скачать»», а кнопки нет).
            Button actionBtn;
            if (installed)
            {
                actionBtn = new Button { Content = "Проверить обновления", Padding = new Thickness(10, 3, 10, 3), FontSize = 11 };
                actionBtn.Click += async (_, _) =>
                {
                    if (actionBtn.Tag is true)
                    {
                        await InstallToolAsync(name, tool, actionBtn);
                    }
                    else
                    {
                        await CheckToolUpdateAsync(name, tool, actionBtn);
                    }
                };
            }
            else
            {
                actionBtn = new Button { Content = "Скачать", Padding = new Thickness(10, 3, 10, 3), FontSize = 11 };
                actionBtn.Click += async (_, _) => await InstallToolAsync(name, tool, actionBtn);
            }
            row.Children.Add(actionBtn);

            ToolsPanel.Children.Add(row);

            // Версия показывается и показывается: зонд вызывается всегда, результат приходит
            // в statusText (в т.ч. «ошибка»/«?»), чтобы пустая строка не выглядела как «установлен».
            _ = ShowToolVersionAsync(name, tool, statusText);
        }
    }

    private async Task ShowToolVersionAsync(string name, ToolConfig tool, TextBlock statusText)
    {
        var version = await ToolManager.GetInstalledVersionAsync(tool, ToolRoot);
        Dispatcher.Invoke(() =>
        {
            if (version is null)
            {
                // Раньше пустой вывод молча оставлял ячейку версии пустой — выглядело как
                // «установлен, версия неизвестна». Теперь это явно сказано.
                statusText.Text = "установлен (версия недоступна)";
                statusText.ToolTip = $"{tool.BinPathFor(ToolRoot)} — не ответил на {tool.VersionArgs}";
                return;
            }
            // Обрезать длинную строку: "ffmpeg version N-126229-gf101fce22d-20260820 Copyright..." → "N-126229"
            statusText.Text = ShortenVersion(version);
            statusText.ToolTip = version;
        });
    }

    /// <summary>Обрезать версию до читаемого фрагмента (первое слово после "version" или первые 20 символов).</summary>
    private static string ShortenVersion(string full)
    {
        // "ffmpeg version N-126229-gf101fce22d-20260820 Copyright (c)..." → "N-126229"
        var idx = full.IndexOf("version", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var rest = full[(idx + 7)..].Trim();
            var parts = rest.Split(' ');
            if (parts.Length > 0 && parts[0].Length > 0)
            {
                return parts[0];
            }
        }
        return full.Length <= 30 ? full : full[..30] + "…";
    }

    private async Task InstallToolAsync(string name, ToolConfig tool, Button btn)
    {
        btn.IsEnabled = false;
        btn.Content = "Скачивание…";
        SetBusy(true);
        StatusText.Text = $"Установка {name}…";

        var progress = new Progress<string>(msg =>
        {
            StatusText.Text = msg;
            btn.Content = msg;
        });

        try
        {
            var (success, message) = await ToolManager.InstallAsync(tool, progress, ToolRoot);
            StatusText.Text = success ? $"{name}: {message}" : $"{name}: ОШИБКА — {message}";
            LogBox.AppendText($"\n[{DateTime.Now:HH:mm:ss}] {name}: {message}");
            LogBox.ScrollToEnd();
        }
        catch (Exception ex)
        {
            // InstallAsync глотает исключения сам; сюда попасть не должен. Если попалёт —
            // кнопка не должна остаться мёртвой «Скачивание…».
            StatusText.Text = $"{name}: ОШИБКА — {ex.Message}";
        }
        finally
        {
            // Панель пересобирается с нуля: кнопка/статус из этой строки больше не нужны.
            SetBusy(false);
            BuildToolsPanel();
            RefreshStatus();
        }
    }

    private async Task CheckToolUpdateAsync(string name, ToolConfig tool, Button btn)
    {
        const string idle = "Проверить обновления";
        btn.IsEnabled = false;
        btn.Content = "Проверка…";
        SetBusy(true);
        StatusText.Text = $"Проверка обновлений {name}…";

        try
        {
            // Настоящая проверка: digest локальной сборки (сайдкар .asset-info) против
            // последнего релиза из GitHub API (ToolManager.CheckUpdateAsync).
            var result = await ToolManager.CheckUpdateAsync(tool, ToolRoot);
            StatusText.Text = $"{name}: {result}";
            LogBox.AppendText($"\n[{DateTime.Now:HH:mm:ss}] {name}: проверка обновлений — {result}");
            LogBox.ScrollToEnd();
            // Обновление найдено (или метаданных нет) — кнопка становится «Скачать»:
            // сообщение проверки обещает её, и она должна быть.
            if (result.Contains("нажмите «Скачать»", StringComparison.Ordinal))
            {
                btn.Tag = true;
                btn.Content = "Скачать";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"{name}: ОШИБКА — {ex.Message}";
        }
        finally
        {
            // Кнопку возвращаем в покой в finally: иначе исключение оставляет её
            // навсегда серой с надписью «Проверка…». Переклечённая в «Скачать»
            // кнопка покой не сбрасывает — это её новое рабочее состояние.
            btn.IsEnabled = true;
            if (btn.Tag is not true)
            {
                btn.Content = idle;
            }
            SetBusy(false);
        }
    }

    // ===== Pigeon =====

    private void LoadPigeonPanel()
    {
        PigeonAutoStartCheck.IsChecked = _config.PigeonAutoStart;
        PigeonAutoStartCheck.Checked += (_, _) =>
        {
            _config.PigeonAutoStart = true;
            _config.Save();
        };
        PigeonAutoStartCheck.Unchecked += (_, _) =>
        {
            _config.PigeonAutoStart = false;
            _config.Save();
        };
        _ = RefreshPigeonStatusAsync();
    }

    private async Task RefreshPigeonStatusAsync()
    {
        var instances = PigeonService.RefreshInstances(ToolRoot);
        if (!PigeonService.IsBuilt(ToolRoot))
        {
            Dispatcher.Invoke(() =>
            {
                PigeonStatusText.Text = "сервер не собран — «Собрать» (источник: tools/pigeon)";
                PigeonStartButton.IsEnabled = false;
                BuildPigeonInstancesPanel(instances);
            });
            return;
        }

        var port = PigeonService.GetPort(ToolRoot);
        var running = await PigeonService.IsRunningAsync(port);
        Dispatcher.Invoke(() =>
        {
            PigeonStatusText.Text = running
                ? $"работает: http://127.0.0.1:{port} (данные: data/pigeon)"
                : $"собран, остановлен (порт {port})";
            PigeonStartButton.Content = running ? "Остановить" : "Запустить";
            PigeonStartButton.IsEnabled = true;
            BuildPigeonInstancesPanel(instances);
        });
    }

    private void BuildPigeonInstancesPanel(IReadOnlyList<PigeonInstance> instances)
    {
        PigeonInstancesPanel.Children.Clear();
        if (instances.Count == 0)
        {
            PigeonInstancesPanel.Children.Add(new TextBlock
            {
                Text = "отслеживаемых процессов нет",
                FontSize = 10,
                Foreground = (Brush)FindResource("DimBrush"),
            });
            return;
        }
        foreach (var instance in instances)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            row.Children.Add(new TextBlock
            {
                Text = $"{instance.WorkspaceRoot} · PID {instance.Pid} · :{instance.Port}",
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 310,
            });
            row.Children.Add(MakePigeonInstanceButton("Остановить", () => PigeonService.Stop(instance.Pid)));
            row.Children.Add(MakePigeonInstanceButton("Лог", () => OpenPigeonFile(Path.Combine(instance.DataDir, "pigeon.log"))));
            row.Children.Add(MakePigeonInstanceButton("UI", () => OpenPigeonUrl($"http://127.0.0.1:{instance.Port}")));
            PigeonInstancesPanel.Children.Add(row);
        }
    }

    private Button MakePigeonInstanceButton(string text, Action action)
    {
        var button = new Button
        {
            Content = text,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(6, 1, 6, 1),
            FontSize = 10,
        };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try
            {
                action();
            }
            finally
            {
                await RefreshPigeonStatusAsync();
            }
        };
        return button;
    }

    private static void OpenPigeonFile(string path)
    {
        if (File.Exists(path))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
    }

    private static void OpenPigeonUrl(string url) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });

    private async void PigeonBuild_Click(object sender, RoutedEventArgs e)
    {
        PigeonBuildButton.IsEnabled = false;
        PigeonBuildButton.Content = "Сборка…";
        SetBusy(true);
        StatusText.Text = "Сборка pigeon-сервера…";
        try
        {
            var (ok, message) = await PigeonService.BuildServerAsync(ToolRoot);
            StatusText.Text = "Pigeon: " + message;
            LogBox.AppendText($"\n[{DateTime.Now:HH:mm:ss}] pigeon build: {message}");
            LogBox.ScrollToEnd();
        }
        finally
        {
            PigeonBuildButton.IsEnabled = true;
            PigeonBuildButton.Content = "Собрать";
            SetBusy(false);
            await RefreshPigeonStatusAsync();
        }
    }

    private async void PigeonStart_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        try
        {
            var port = PigeonService.GetPort(ToolRoot);
            if (await PigeonService.IsRunningAsync(port))
            {
                PigeonService.Stop(ToolRoot);
                StatusText.Text = "Pigeon: сервер остановлен";
            }
            else
            {
                var ok = await PigeonService.StartAsync(ToolRoot);
                StatusText.Text = ok
                    ? $"Pigeon: запущен http://127.0.0.1:{port}"
                    : "Pigeon: запуск не удался (сборка? порт занят?)";
            }
            LogBox.AppendText($"\n[{DateTime.Now:HH:mm:ss}] pigeon: {StatusText.Text}");
            LogBox.ScrollToEnd();
        }
        finally
        {
            SetBusy(false);
            await RefreshPigeonStatusAsync();
        }
    }

    // ===== Окружение =====

    private void BuildEnvPanel()
    {
        EnvPanel.Children.Clear();
        var successBrush = (Brush)FindResource("SuccessBrush");
        var errorBrush = (Brush)FindResource("ErrorBrush");
        var dimBrush = (Brush)FindResource("DimBrush");

        foreach (var check in EnvironmentCheck.CheckAll())
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            row.Children.Add(new TextBlock
            {
                Text = check.Installed ? "●" : "○",
                Foreground = check.Installed ? successBrush : errorBrush,
                Width = 16, FontSize = 12
            });
            row.Children.Add(new TextBlock { Text = check.Name, Width = 80, FontSize = 12 });
            row.Children.Add(new TextBlock
            {
                Text = check.Installed ? (check.Version ?? "") : (check.Hint ?? "не найден"),
                FontSize = 11, Foreground = dimBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            EnvPanel.Children.Add(row);
        }

        CheckLlamaAsync();
    }

    private async void CheckLlamaAsync()
    {
        try
        {
            var llama = await EnvironmentCheck.CheckLlamaServerAsync();
            var successBrush = (Brush)FindResource("SuccessBrush");
            var errorBrush = (Brush)FindResource("ErrorBrush");
            var dimBrush = (Brush)FindResource("DimBrush");

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            row.Children.Add(new TextBlock
            {
                Text = llama.Installed ? "●" : "○",
                Foreground = llama.Installed ? successBrush : errorBrush,
                Width = 16, FontSize = 12
            });
            row.Children.Add(new TextBlock { Text = "llama.cpp", Width = 80, FontSize = 12 });
            row.Children.Add(new TextBlock
            {
                Text = llama.Installed ? (llama.Version ?? "OK") : (llama.Hint ?? "недоступен"),
                FontSize = 11, Foreground = dimBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            EnvPanel.Children.Add(row);
        }
        catch { }
    }

    // ===== Автосинхронизация =====

    private async Task AutoSyncCheckAsync()
    {
        try
        {
            if (!GitService.IsGitRepo(SelfBuildPaths.WorkspaceRoot)) return;
            var hasUpdates = await GitService.HasRemoteUpdatesAsync();
            if (hasUpdates)
            {
                Dispatcher.Invoke(() =>
                {
                    StatusText.Text = "⬇ Есть обновления на GitHub. Нажми «Pull», затем «Пересобрать».";
                    StatusText.Foreground = (Brush)FindResource("AccentBrush");
                });
            }
        }
        catch { }
    }

    // ===== Настройки (вкладка) =====

    private void LoadSettingsTab()
    {
        WorkspaceRootBox.Text = _config.EffectiveWorkspaceRoot;
        AdditionalWorkspacesBox.Text = string.Join(";", _config.AdditionalWorkspaces);
        RepoUrlBox.Text = _config.Repo;
        BranchBox.Text = _config.Branch;
        ToolsConfigText.Text = string.Join("\n",
            _config.Tools.Select(t => $"{t.Key}: {t.Value.BinPath}"));
    }

    private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var ws = WorkspaceRootBox.Text.Trim();
        _config.WorkspaceRoot = Directory.Exists(ws) ? ws : null;
        _config.AdditionalWorkspaces = AdditionalWorkspacesBox.Text
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => Directory.Exists(p))
            .ToList();
        _config.Repo = RepoUrlBox.Text.Trim();
        _config.Branch = BranchBox.Text.Trim();
        _config.Save();
        StatusText.Text = "Настройки сохранены";
    }

    private void ResetSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        _config = LauncherConfig.CreateDefault();
        LoadSettingsTab();
        StatusText.Text = "Настройки сброшены к дефолтным";
    }

    /// <summary>Строка в launcher.log (run/launcher.log) — видно в панели лога.</summary>
    private static Task LogAsync(string message)
    {
        try
        {
            var logPath = Path.Combine(SelfBuildPaths.RunRoot, "launcher.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:O}] [launcher] {message}\n");
        }
        catch
        {
            // лог — best-effort
        }
        return Task.CompletedTask;
    }

    // ===== QwenRig (standalone-сервис) =====

    private void LoadRigPanel()
    {
        RigAutoStartCheck.IsChecked = _config.RigAutoStart;
        RigAutoStartCheck.Checked += (_, _) =>
        {
            _config.RigAutoStart = true;
            _config.Save();
        };
        RigAutoStartCheck.Unchecked += (_, _) =>
        {
            _config.RigAutoStart = false;
            _config.Save();
        };
        _ = RefreshRigStatusAsync();
    }

    private async Task RefreshRigStatusAsync()
    {
        var running = await RigService.IsRunningAsync();
        RigStatusText.Text = (running ? "● " : "○ ") + RigService.StatusText(ToolRoot)
                             + (running ? $" — {RigService.HealthUrl}" : "");
    }

    private async void RigStart_Click(object sender, RoutedEventArgs e)
    {
        RigStartButton.IsEnabled = false;
        try
        {
            var (ok, msg) = await RigService.StartAsync(ToolRoot);
            RigStatusText.Text = (ok ? "● " : "○ ") + msg;
            _ = LogAsync("rig start: " + msg);
        }
        finally
        {
            RigStartButton.IsEnabled = true;
        }
    }

    private async void RigStop_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = RigService.StopAsync();
        RigStatusText.Text = (ok ? "● " : "○ ") + msg;
        _ = LogAsync("rig stop: " + msg);
        await Task.CompletedTask;
    }

    // ===== Кнопки =====

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        try
        {
            if (_config.PigeonAutoStart)
            {
                var ok = await PigeonService.StartAsync(ToolRoot);
                StatusText.Text = ok ? "Pigeon: сервер запущен (автозапуск)" : "Pigeon: автозапуск не удался (собрать сервер?)";
            }

            // Standalone rig уступает место MCP-инстансу харнесса: порт 8199 и
            // sessions/ не могут обслуживать два процесса одновременно.
            if (RigService.IsStandaloneRunning())
            {
                var (_, rigMsg) = RigService.StopAsync();
                _ = LogAsync("app start: " + rigMsg);
            }

            var pid = SwapService.StartCurrent();
            StatusText.Text += $" запущено (pid {pid}).";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            SetBusy(false);
            RefreshStatus();
            _ = RefreshPigeonStatusAsync();
        }
    }

    private async void RebuildButton_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        StatusText.Text = "сборка + тест-гейт, затем перезапуск…";
        try
        {
            var (exitCode, message) = await Task.Run(() =>
                SwapService.RebuildAndStartAsync(CancellationToken.None));
            StatusText.Text = exitCode == 0 ? message : "ОШИБКА\n" + message;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"ошибка: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
            RefreshStatus();
        }
    }

    private async void PullButton_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        StatusText.Text = "git pull…";
        try
        {
            var (exitCode, output) = await GitService.PullAsync();
            StatusText.Text = exitCode == 0
                ? $"pull OK: {output.Split('\n').FirstOrDefault()?.Trim() ?? ""}"
                : $"pull ОШИБКА:\n{output}";
            LogBox.AppendText($"\n[{DateTime.Now:HH:mm:ss}] git pull: {(exitCode == 0 ? "OK" : "FAIL")}");
            LogBox.ScrollToEnd();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"ошибка: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
            RefreshStatus();
        }
    }

    private void SetBusy(bool busy)
    {
        StartButton.IsEnabled = !busy;
        RebuildButton.IsEnabled = !busy;
        PullButton.IsEnabled = !busy;
        SaveSettingsButton.IsEnabled = !busy;
        ResetSettingsButton.IsEnabled = !busy;
    }
}
