using System.IO;
using QwenPlayground.Core.Sessions;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Settings;

namespace QwenPlayground.Core.Tests;

/// <summary>
/// Жизненный цикл сессий на изолированном каталоге. Настройки (LastSessionId) — глобальный
/// синглтон: тест сохраняет и восстанавливает значение, чтобы не протечь в соседей.
/// [Collection("memory-settings")] — LastSessionId делят с SessionControllerTests и
/// TurnPipelineTests: параллельный запуск этих классов гонится на синглтоне (флейк
/// SaveThenLoad_RoundTrips_MessagesAndCounter: LastOpenedId «перепрыгивает» на чужой id).
/// </summary>
[Collection("memory-settings")]
public sealed class ChatSessionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qpw_sess_" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedLastSessionId;

    public ChatSessionsTests()
    {
        _savedLastSessionId = AppSettings.Get().LastSessionId;
    }

    [Fact]
    public void EnsureMain_EmptyWorkspace_ReturnsNull_AndListShowsMain()
    {
        var sessions = new ChatSessions(_root);

        Assert.Null(sessions.EnsureMain());

        sessions.RefreshList();
        Assert.Contains(sessions.List, s => s.Id == "main");
        Assert.Equal("main", sessions.CurrentId);
    }

    [Fact]
    public void StartNew_SwitchesCurrent_PersistsLastOpened()
    {
        var sessions = new ChatSessions(_root);

        sessions.StartNew();

        Assert.NotEqual("main", sessions.CurrentId);
        Assert.Equal(sessions.CurrentId, sessions.LastOpenedId);
    }

    [Fact]
    public void SaveThenLoad_RoundTrips_MessagesAndCounter()
    {
        var sessions = new ChatSessions(_root);
        sessions.StartNew();
        var log = new ChatLog();
        log.Add(new ChatMessage { Role = ChatRole.User, Content = "вопрос" });
        log.Add(new ChatMessage { Role = ChatRole.Assistant, Content = "ответ" });

        sessions.SaveCurrent(log, log.NextMessageId);

        var fresh = new ChatSessions(_root);
        var data = fresh.Load(sessions.CurrentId);

        Assert.NotNull(data);
        Assert.Equal(2, data!.Messages.Count);
        Assert.Equal("ответ", data.Messages[^1].Content);
        Assert.Equal(log.NextMessageId, data.NextMessageId);

        // Загрузка делает сессию текущей и персистит выбор.
        fresh.Load(data.Id);
        Assert.Equal(data.Id, fresh.CurrentId);
        Assert.Equal(data.Id, fresh.LastOpenedId);
    }

    [Fact]
    public void Load_UnknownId_ReturnsNull_KeepsCurrent()
    {
        var sessions = new ChatSessions(_root);
        sessions.StartNew();
        var before = sessions.CurrentId;

        Assert.Null(sessions.Load("нет-такой"));
        Assert.Equal(before, sessions.CurrentId);
    }

    [Fact]
    public void Delete_CurrentSession_ReturnsTrueAndSwitchesToFresh()
    {
        var sessions = new ChatSessions(_root);
        sessions.StartNew();
        var id = sessions.CurrentId;

        var switched = sessions.Delete(id);

        Assert.True(switched);
        Assert.NotEqual(id, sessions.CurrentId);
        Assert.Null(sessions.Load(id)); // удалена из хранилища
    }

    [Fact]
    public void Delete_OtherSession_ReturnsFalse_CurrentUntouched()
    {
        var sessions = new ChatSessions(_root);
        sessions.StartNew();
        var current = sessions.CurrentId;
        // Обе сессии должны существовать на диске: StartNew только генерирует ID.
        var log = new ChatLog();
        log.Add(new ChatMessage { Role = ChatRole.User, Content = "x" });
        sessions.SaveCurrent(log, log.NextMessageId);

        sessions.StartNew(); // вторая
        var other = sessions.CurrentId;
        sessions.SaveCurrent(log, log.NextMessageId);
        sessions.Load(current); // вернулись на первую

        var switched = sessions.Delete(other);

        Assert.False(switched);
        Assert.Equal(current, sessions.CurrentId);
    }

    [Fact]
    public void RefreshList_GuaranteesMainEntry_EvenIfNeverSaved()
    {
        var sessions = new ChatSessions(_root);
        sessions.RefreshList();

        Assert.Contains(sessions.List, s => s.Id == "main" && s.Title == "★ main-агент");
    }

    [Fact]
    public void Delete_CurrentSession_LeavesNoFolderOnDisk()
    {
        // Репорт: после удаления остаётся пустая папка sessions/<id>/.
        var sessions = new ChatSessions(_root);
        sessions.StartNew();
        var id = sessions.CurrentId;
        sessions.SaveCurrent(new ChatLog(), 0);
        Assert.True(Directory.Exists(Path.Combine(_root, id)));

        sessions.Delete(id);

        Assert.False(Directory.Exists(Path.Combine(_root, id)));
    }

    [Fact]
    public void PruneEmptyFolders_RemovesOrphans_KeepsMainAndCurrent()
    {
        var sessions = new ChatSessions(_root);
        sessions.StartNew();
        var current = sessions.CurrentId;
        // main и текущая сессия — пустые каталоги, которые уборка обязана сохранить.
        Directory.CreateDirectory(Path.Combine(_root, "main"));
        Directory.CreateDirectory(Path.Combine(_root, current));
        // Сироты: папки без данных (удалённая сессия, «новая, но не сохранённая»).
        var orphans = new[] { "aaaaaaaaaaaa1111aaaaaaaaaaaa1111", "bbbbbbbbbbbb2222bbbbbbbbbbbb2222" };
        foreach (var orphan in orphans)
        {
            Directory.CreateDirectory(Path.Combine(_root, orphan));
        }

        var removed = sessions.PruneEmptyFolders();

        Assert.Equal(2, removed.Count);
        foreach (var orphan in orphans)
        {
            Assert.False(Directory.Exists(Path.Combine(_root, orphan)));
        }
        // main пуст законно, каталог текущей сессии — тоже (ещё не сохранялась).
        Assert.True(Directory.Exists(Path.Combine(_root, "main")));
        Assert.True(Directory.Exists(Path.Combine(_root, current)));
        // Несохранённая сессия в список не попадает, но её каталог уборка не тронула.
        sessions.RefreshList();
        Assert.Contains(sessions.List, s => s.Id == "main");
        Assert.DoesNotContain(sessions.List, s => s.Id == current);
    }

    public void Dispose()
    {
        AppSettings.Get().LastSessionId = _savedLastSessionId; // не протекаем в другие тесты
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
