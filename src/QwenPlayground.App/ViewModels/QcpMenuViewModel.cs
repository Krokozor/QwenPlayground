using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QwenPlayground.Core.Qcp;
using QwenPlayground.Core.Settings;

namespace QwenPlayground.App.ViewModels;

/// <summary>
/// Панель QCP-модулей в тулбаре чата (кнопка 🔌 + Popup): список настроенных модулей,
/// их runtime-статус (подключён/выключен/ошибка), ambient state-строка, тумблеры
/// connect/disconnect и «переподключить всё». В отличие от ShelfMenu (полки — инструменты
/// ДЛЯ агента), здесь — ЖИЗНЕННЫЙ ЦИКЛ ПРОЦЕССОВ (модули — процессный ресурс харнесса).
///
/// Источник истины: AppSettings.QcpModules (конфиг) + QcpService.Instance.Clients
/// (runtime). Refresh() перечитывает оба; вызывается при открытии меню и после действий.
/// QCP глобален (не per-session), поэтому VM не зависит от сессии.
/// </summary>
public sealed partial class QcpMenuViewModel : ObservableObject {

    private readonly ObservableCollection<QcpModuleRow> _modules = new();
    public ObservableCollection<QcpModuleRow> Modules => _modules;

    private int _connectedCount;
    /// <summary>Сколько модулей подключено — счётчик на кнопке «🔌 N».</summary>
    public int ConnectedCount {
        get => _connectedCount;
        private set {
            if (_connectedCount == value) return;
            _connectedCount = value;
            OnPropertyChanged(nameof(ConnectedCount));
            OnPropertyChanged(nameof(HasConnected));
        }
    }
    public bool HasConnected => ConnectedCount > 0;

    /// <summary>Есть ли настроенные модули (для пустого состояния меню).</summary>
    public bool HasModules => _modules.Count > 0;

    private bool _isBusy;
    /// <summary>Идёт connect/disconnect/reload — кнопки «переподключить всё» блокируются.</summary>
    public bool IsBusy {
        get => _isBusy;
        private set {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged(nameof(IsBusy));
        }
    }

    /// <summary>
    /// Перечитать конфиг + runtime и обновить строки. Dispatcher-safe: статусы могут
    /// меняться с фона (crash модуля, авто-рестарт, wake-события).
    /// </summary>
    public void Refresh() {
        void Do() {
            var configs = AppSettings.Get().QcpModules;
            var clients = QcpService.Instance?.Clients
                          ?? (IReadOnlyDictionary<string, QcpClient>)new Dictionary<string, QcpClient>();

            // Строки = конфиг (даже выключенные — видно, что есть). Обновляем на месте,
            // добавляем новые, убираем удалённые из конфига.
            foreach (var cfg in configs) {
                var row = _modules.FirstOrDefault(m => m.Name == cfg.Name);
                if (row is null) {
                    row = new QcpModuleRow(cfg.Name, cfg.Description);
                    _modules.Add(row);
                }
                row.Update(cfg, clients.TryGetValue(cfg.Name, out var client) ? client : null);
            }
            for (int i = _modules.Count - 1; i >= 0; i--)
                if (!configs.Any(c => c.Name == _modules[i].Name))
                    _modules.RemoveAt(i);

            OnPropertyChanged(nameof(HasModules));
            ConnectedCount = clients.Values.Count(c => c.IsUsable);
        }
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(Do);
        else
            Do();
    }

    /// <summary>
    /// Тумблер модуля: подключён → disconnect (подавляет авто-рестарт, как qcp_disconnect);
    /// не подключён → connect по конфигу. После действия — перерегистрация тулов (реестр
    /// должен отражать живой набор модулей) и Refresh.
    /// </summary>
    [RelayCommand]
    private async Task ToggleConnectAsync(QcpModuleRow? row) {
        if (row is null || IsBusy) return;
        var manager = QcpService.Instance;
        if (manager is null) {
            row.SetError("QCP service not initialized");
            return;
        }
        IsBusy = true;
        try {
            if (row.IsConnected) {
                await manager.DisconnectAsync(row.Name);
            } else {
                var cfg = AppSettings.Get().QcpModules
                    .FirstOrDefault(c => c.Name == row.Name);
                if (cfg is null) {
                    row.SetError("модуль нет в настройках");
                    return;
                }
                row.SetBusy(true);
                try {
                    await manager.ConnectAsync(cfg);
                } finally {
                    row.SetBusy(false);
                }
            }
            QcpService.ReRegisterTools?.Invoke();
        } catch (Exception ex) {
            row.SetError(ex.Message);
        } finally {
            IsBusy = false;
            Refresh();
        }
    }

    /// <summary>
    /// «Переподключить всё» — зеркало qcp_reload: disconnect всех → connect всех enabled →
    /// перерегистрация тулов. Нужно после правки конфига/путей или чтобы вернуть модули,
    /// погашенные вручную.
    /// </summary>
    [RelayCommand]
    private async Task ReloadAllAsync() {
        var manager = QcpService.Instance;
        if (manager is null || IsBusy) return;
        IsBusy = true;
        try {
            foreach (var name in manager.Clients.Keys.ToList())
                await manager.DisconnectAsync(name);
            foreach (var cfg in AppSettings.Get().QcpModules.Where(c => c.Enabled)) {
                try {
                    await manager.ConnectAsync(cfg);
                } catch (Exception ex) {
                    // Ошибку покажет строка модуля при Refresh (клиент не появится).
                    System.Diagnostics.Debug.WriteLine($"[QCP UI] reload '{cfg.Name}' failed: {ex.Message}");
                }
            }
            QcpService.ReRegisterTools?.Invoke();
        } finally {
            IsBusy = false;
            Refresh();
        }
    }
}

/// <summary>
/// Строка одного модуля в панели QCP: имя, описание (тултип), runtime-статус,
/// tool count, ambient state-строка, ошибка последней попытки. Чекбокс = «подключён».
/// </summary>
public sealed partial class QcpModuleRow : ObservableObject {
    // Замороженные кисти: статусы обновляются с разных потоков, кисти общие.
    private static readonly Brush ConnectedBrush = Frozen(0x7E, 0xC8, 0x7E);
    private static readonly Brush OffBrush = Frozen(0x77, 0x77, 0x77);
    private static readonly Brush ErrorBrush = Frozen(0xE0, 0x6C, 0x75);
    private static readonly Brush BusyBrush = Frozen(0xD8, 0xB4, 0x5A);

    private static Brush Frozen(byte r, byte g, byte b) {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public QcpModuleRow(string name, string description) {
        Name = name;
        Description = description;
    }

    public string Name { get; }
    public string Description { get; }

    private bool _isEnabled = true;
    /// <summary>Включён ли модуль в настройках (Enabled). Выключенные — серые, не подключаются.</summary>
    public bool IsEnabled {
        get => _isEnabled;
        private set { if (_isEnabled != value) { _isEnabled = value; OnPropertyChanged(); } }
    }

    private bool _isConnected;
    /// <summary>Чекбокс: модуль подключён (живой клиент).</summary>
    public bool IsConnected {
        get => _isConnected;
        private set { if (_isConnected != value) { _isConnected = value; OnPropertyChanged(); } }
    }

    private bool _isBusy;
    public bool IsBusy {
        get => _isBusy;
        private set { if (_isBusy != value) { _isBusy = value; OnPropertyChanged(); } }
    }

    private string _statusText = "—";
    public string StatusText {
        get => _statusText;
        private set { if (_statusText != value) { _statusText = value; OnPropertyChanged(); } }
    }

    private Brush _statusBrush = OffBrush;
    public Brush StatusBrush {
        get => _statusBrush;
        private set { if (!ReferenceEquals(_statusBrush, value)) { _statusBrush = value; OnPropertyChanged(); } }
    }

    private string _toolCountText = "";
    public string ToolCountText {
        get => _toolCountText;
        private set { if (_toolCountText != value) { _toolCountText = value; OnPropertyChanged(); } }
    }

    private string _stateLine = "";
    /// <summary>Ambient state модуля (payload.state строка) — видна без tool call.</summary>
    public string StateLine {
        get => _stateLine;
        private set {
            if (_stateLine != value) {
                _stateLine = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasStateLine));
            }
        }
    }
    public bool HasStateLine => StateLine.Length > 0;

    private string _transport = "";

    private string _error = "";
    public string Error {
        get => _error;
        private set {
            if (_error != value) {
                _error = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasError));
            }
        }
    }
    public bool HasError => Error.Length > 0;

    /// <summary>ТуЛтип строки: описание + транспорт (если tcp) + error (если есть).</summary>
    public string ToolTip {
        get {
            var t = Description;
            if (!string.IsNullOrEmpty(_transport)) t += $"\nтранспорт: {_transport}";
            if (HasError) t += $"\n⚠ {Error}";
            return t;
        }
    }

    internal void SetBusy(bool busy) {
        IsBusy = busy;
        StatusText = busy ? "подключение…" : StatusText;
        StatusBrush = busy ? BusyBrush : StatusBrush;
    }

    internal void SetError(string message) {
        Error = message;
        StatusText = "ошибка";
        StatusBrush = ErrorBrush;
        OnPropertyChanged(nameof(ToolTip));
    }

    /// <summary>Обновить из конфига + runtime-клиента (null — не подключён).</summary>
    internal void Update(QcpServerConfig cfg, QcpClient? client) {
        IsEnabled = cfg.Enabled;
        Error = "";
        _transport = string.IsNullOrEmpty(cfg.Url) ? "stdio" : cfg.Url;
        OnPropertyChanged(nameof(ToolTip));

        var connected = client is { IsUsable: true };
        IsConnected = connected;

        if (!cfg.Enabled) {
            StatusText = "выключен";
            StatusBrush = OffBrush;
            ToolCountText = "";
            StateLine = "";
            return;
        }
        if (connected) {
            var caps = client!.Capabilities;
            var tools = caps?.Tools.Count ?? 0;
            StatusText = "подключён";
            StatusBrush = ConnectedBrush;
            ToolCountText = tools > 0 ? $"{tools} tools" : "";
            StateLine = client.StateLine ?? "";
        } else {
            StatusText = "отключён";
            StatusBrush = HasError ? ErrorBrush : OffBrush;
            ToolCountText = "";
            StateLine = "";
        }
    }
}
