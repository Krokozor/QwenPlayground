using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QwenPlayground.Core.Detach;

namespace QwenPlayground.App.ViewModels;

/// <summary>
/// Панель фоновых процессов текущей сессии (detached shell + PTY-консоли).
/// Только «что происходит сейчас»: активные процессы + просмотр вывода + ручной kill.
/// История намеренно не ведётся.
/// </summary>
public partial class ProcessesViewModel : ObservableObject
{
    private readonly Func<string> _sessionDir;

    public ProcessesViewModel(Func<string> sessionDir)
    {
        _sessionDir = sessionDir;
    }

    public ObservableCollection<ProcessRow> Processes { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(CanSendInput))]
    private ProcessRow? _selectedProcess;

    [ObservableProperty]
    private string _selectedOutput = string.Empty;

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private string _status = "Нет данных. Нажми «Обновить».";

    public bool HasSelection => SelectedProcess is not null;
    public bool CanSendInput => SelectedProcess is { IsPty: true, Alive: true };

    partial void OnSelectedProcessChanged(ProcessRow? value)
    {
        RefreshOutput();
    }

    [RelayCommand]
    private void Refresh()
    {
        try
        {
            var dir = _sessionDir();
            if (string.IsNullOrWhiteSpace(dir))
            {
                Status = "Нет активной сессии.";
                return;
            }

            var manager = DetachManager.For(dir);
            var snapshot = manager.Snapshot()
                .Where(p => p.Alive)
                .OrderByDescending(p => p.StartedAt)
                .ToList();

            SyncRows(snapshot);
            if (SelectedProcess is not null)
            {
                SelectedProcess = Processes.FirstOrDefault(p => p.Pid == SelectedProcess.Pid);
            }
            RefreshOutput();
            Status = Processes.Count == 0
                ? "Активных процессов нет."
                : $"Активных процессов: {Processes.Count}. Обновлено {DateTime.Now:HH:mm:ss}.";
        }
        catch (Exception ex)
        {
            Status = $"Ошибка обновления: {ex.Message}";
        }
    }

    [RelayCommand]
    private void RefreshOutput()
    {
        if (SelectedProcess is null)
        {
            SelectedOutput = string.Empty;
            return;
        }
        SelectedOutput = ReadLogTail(SelectedProcess.LogPath, 64 * 1024);
    }

    [RelayCommand]
    private void KillSelected()
    {
        var proc = SelectedProcess;
        if (proc is null)
        {
            return;
        }
        try
        {
            var p = Process.GetProcessById(proc.Pid);
            p.Kill(entireProcessTree: true);
            Status = $"Процесс pid {proc.Pid} остановлен.";
        }
        catch (ArgumentException)
        {
            Status = $"Процесс pid {proc.Pid} уже завершился.";
        }
        catch (Exception ex)
        {
            Status = $"Не удалось остановить pid {proc.Pid}: {ex.Message}";
        }
        Refresh();
    }

    [RelayCommand]
    private void SendInput()
    {
        var proc = SelectedProcess;
        if (proc is null || !proc.IsPty || !proc.Alive)
        {
            return;
        }
        var text = InputText ?? string.Empty;
        if (text.Length == 0)
        {
            return;
        }
        try
        {
            var dir = _sessionDir();
            var manager = DetachManager.For(dir);
            var bytes = Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r"));
            // Добавляем Enter, чтобы это было похоже на обычную строку ввода.
            var payload = bytes.Concat(new byte[] { 0x0D }).ToArray();
            var result = manager.Send(proc.Pid, payload);
            Status = result;
            InputText = string.Empty;
            RefreshOutput();
        }
        catch (Exception ex)
        {
            Status = $"Не удалось отправить ввод: {ex.Message}";
        }
    }

    private void SyncRows(IReadOnlyList<DetachManager.ProcessInfo> snapshot)
    {
        var existing = Processes.ToDictionary(p => p.Pid);
        var keep = new HashSet<int>(snapshot.Select(p => p.Pid));

        for (var i = Processes.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(Processes[i].Pid))
            {
                Processes.RemoveAt(i);
            }
        }

        foreach (var item in snapshot)
        {
            if (existing.TryGetValue(item.Pid, out var row))
            {
                row.Update(item);
            }
            else
            {
                Processes.Add(new ProcessRow(item));
            }
        }

        // Стабильный порядок: новые сверху.
        var ordered = Processes.OrderByDescending(p => p.StartedAt).ToList();
        for (var target = 0; target < ordered.Count; target++)
        {
            var currentIndex = Processes.IndexOf(ordered[target]);
            if (currentIndex != target)
            {
                Processes.Move(currentIndex, target);
            }
        }
    }

    private static string ReadLogTail(string logPath, int maxBytes)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
            {
                return "(лог ещё не создан)";
            }
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0)
            {
                return "(пока нет вывода)";
            }
            var toRead = (int)Math.Min(fs.Length, maxBytes);
            fs.Seek(-toRead, SeekOrigin.End);
            var buffer = new byte[toRead];
            var read = fs.Read(buffer, 0, toRead);
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            if (fs.Length > maxBytes)
            {
                text = "... (показан хвост лога) ...\n" + text;
            }
            return text;
        }
        catch (Exception ex)
        {
            return $"(не удалось прочитать лог: {ex.Message})";
        }
    }
}

public sealed partial class ProcessRow : ObservableObject
{
    public ProcessRow(DetachManager.ProcessInfo info)
    {
        Pid = info.Pid;
        LogPath = info.LogPath;
        IsPty = info.IsPty;
        Update(info);
    }

    public int Pid { get; }
    public string LogPath { get; }
    public bool IsPty { get; }
    public string Kind => IsPty ? "PTY" : "detached";

    [ObservableProperty]
    private string _command = string.Empty;

    [ObservableProperty]
    private DateTime _startedAt;

    [ObservableProperty]
    private bool _alive;

    public string ShortCommand => Command.Length <= 120 ? Command : Command[..120] + "...";
    public string StartedText => StartedAt.ToString("HH:mm:ss");
    public string StatusText => Alive ? "running" : "exited";
    public string Display => $"[{Kind}] pid {Pid}: {ShortCommand}";

    public void Update(DetachManager.ProcessInfo info)
    {
        Command = info.Command ?? string.Empty;
        StartedAt = info.StartedAt;
        Alive = info.Alive;
        OnPropertyChanged(nameof(ShortCommand));
        OnPropertyChanged(nameof(StartedText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Display));
    }
}
