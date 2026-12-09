using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QwenPlayground.Core.Qcp;
using QwenPlayground.Core.Settings;

namespace QwenPlayground.App.Views;

/// <summary>
/// Панель QCP-модулей в настройках — зеркало McpSettingsView (наш протокол, docs/QCP.md):
/// stdio-only (нет транспорта/URL), плюс chat guid (per-chat привязка, docs/QCP.md §9).
/// </summary>
public partial class QcpSettingsView : UserControl
{
    private readonly ObservableCollection<QcpModuleViewModel> _modules = new();

    public QcpSettingsView()
    {
        InitializeComponent();
        ModuleList.ItemsSource = _modules;
        LoadModules();
    }

    private void LoadModules()
    {
        _modules.Clear();
        var settings = AppSettings.Get();
        foreach (var m in settings.QcpModules)
            _modules.Add(new QcpModuleViewModel(m));
        UpdateEmptyState();
    }

    private void SaveModules()
    {
        var settings = AppSettings.Get();
        settings.QcpModules = _modules.Select(v => v.Config).ToList();
        AppSettings.Save();
    }

    private void UpdateEmptyState()
    {
        EmptyText.Visibility = _modules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddModuleButton_Click(object sender, RoutedEventArgs e)
    {
        var config = new QcpServerConfig
        {
            // QCP запрещает '_' в имени (namespaced-тулы {module}_{tool} парсятся по '_'):
            // `module_N` с подчёркиванием не подключился бы. См. QcpServerManager.
            Name = $"module{_modules.Count + 1}",
            Enabled = true,
            Command = "python",
            Args = new List<string>(),
            Description = ""
        };
        _modules.Add(new QcpModuleViewModel(config));
        SaveModules();
        UpdateEmptyState();
    }

    private async void TestModuleButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not QcpModuleViewModel vm) return;

        btn.IsEnabled = false;
        vm.SetStatus("Подключение...", false);

        try
        {
            var manager = QcpService.Instance;
            if (manager is null)
            {
                vm.SetStatus("QCP-сервис не инициализирован.", true);
                return;
            }

            // Отключаем старый (если есть) и подключаем заново по текущему конфиг.
            await manager.DisconnectAsync(vm.Config.Name);
            var client = await manager.ConnectAsync(vm.Config, CancellationToken.None);
            var caps = client.Capabilities
                ?? throw new InvalidOperationException("Подключение прошло, но capabilities не получены.");
            var tools = string.Join(", ", caps.Tools.Select(t => t.Name));
            var events = string.Join(", ", caps.Events.Select(ev => ev.Name + (ev.Wake ? " (wake)" : "")));
            var stderr = client.StderrLineCount > 0
                ? $" | stderr: {client.StderrLineCount} стр. → {client.StderrLogPath}"
                : "";
            vm.SetStatus(
                $"✓ Подключено. v{caps.Version}, {caps.Tools.Count} тул(ов): {tools}" +
                (caps.Events.Count > 0 ? $" | {caps.Events.Count} event(ов): {events}" : "") + stderr,
                false);
        }
        catch (Exception ex)
        {
            vm.SetStatus($"✕ {ex.Message}", true);
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private void RemoveModuleButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not QcpModuleViewModel vm) return;
        _modules.Remove(vm);
        SaveModules();
        UpdateEmptyState();
    }

    // ── ViewModel ────────────────────────────────────────────────────────────────────

    public class QcpModuleViewModel : INotifyPropertyChanged
    {
        public QcpServerConfig Config { get; }
        public event PropertyChangedEventHandler? PropertyChanged;

        public QcpModuleViewModel(QcpServerConfig config) => Config = config;

        private void Raise([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        // ── Bound properties ──

        public string Name
        {
            get => Config.Name;
            set { Config.Name = value; Save(); Raise(); }
        }

        public bool Enabled
        {
            get => Config.Enabled;
            set { Config.Enabled = value; Save(); Raise(); }
        }

        public bool AutoRestart
        {
            get => Config.AutoRestart;
            set { Config.AutoRestart = value; Save(); Raise(); }
        }

        public string Command
        {
            get => Config.Command;
            set { Config.Command = value; Save(); Raise(); }
        }

        public string ChatGuid
        {
            get => Config.ChatGuid;
            set { Config.ChatGuid = value; Save(); Raise(); }
        }

        public string Description
        {
            get => Config.Description;
            set { Config.Description = value; Save(); Raise(); }
        }

        public string ArgsText
        {
            get => string.Join(' ', Config.Args);
            set
            {
                Config.Args = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
                Save();
                Raise();
            }
        }

        // ── Status ──

        private string _statusText = "";
        private Brush _statusBrush = Brushes.Gray;
        private Visibility _statusVisibility = Visibility.Collapsed;

        public string StatusText => _statusText;
        public Brush StatusBrush => _statusBrush;
        public Visibility StatusVisibility => _statusVisibility;

        public void SetStatus(string text, bool isError)
        {
            _statusText = text;
            _statusBrush = isError
                ? new SolidColorBrush(Color.FromRgb(0xE0, 0x60, 0x60))
                : new SolidColorBrush(Color.FromRgb(0x60, 0xC0, 0x60));
            _statusVisibility = Visibility.Visible;
            Raise(nameof(StatusText));
            Raise(nameof(StatusBrush));
            Raise(nameof(StatusVisibility));
        }

        private void Save()
        {
            var settings = AppSettings.Get();
            var idx = settings.QcpModules.FindIndex(c => ReferenceEquals(c, Config));
            if (idx >= 0)
            {
                settings.QcpModules[idx] = Config;
                AppSettings.Save();
            }
        }
    }
}
