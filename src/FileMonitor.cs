using System.Collections.Concurrent;
using System.ComponentModel;

internal record FileView(int Id, string Path, FileSnapshot? Snapshot, string Status);
internal record LogEntry(DateTime Time, string Path, string Type, string Details);
internal record Update(FileView? File = null, LogEntry? Log = null);

internal sealed class FileMonitor
{
    private sealed class Item(int id, string path)
    {
        public int Id = id;
        public string Path = path;
        public FileSnapshot? Snapshot;
        public string Status = "Ожидание";
    }

    private readonly ConcurrentQueue<Notice> notices = new();
    public ConcurrentQueue<Update> Updates { get; } = new();
    private readonly StringComparer comparer = StringComparer.OrdinalIgnoreCase;

    private void Log(string path, string type, string details) => Updates.Enqueue(new(Log: new(DateTime.Now, path, type, details)));
    private void Show(Item item) => Updates.Enqueue(new(File: new(item.Id, item.Path, item.Snapshot, item.Status)));

    public async Task RunAsync(IReadOnlyList<FileView> files, CancellationToken token)
    {
        var items = files.Select(f => new Item(f.Id, f.Path)).ToList();
        using var watchersStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var watchers = items.Select(i => Path.GetDirectoryName(i.Path)!).Distinct(comparer)
            .Select(d => Task.Factory.StartNew(() => DirectoryWatcher.Run(d, notices.Enqueue, watchersStop.Token),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        try
        {
            Log("", "Система", "Мониторинг запущен");
            foreach (var item in items) { if (token.IsCancellationRequested) break; Check(item); }
            var nextFull = DateTime.UtcNow.AddSeconds(30);
            while (!token.IsCancellationRequested)
            {
                var dirty = new HashSet<Item>();
                bool full = DateTime.UtcNow >= nextFull;
                while (notices.TryDequeue(out var notice))
                {
                    if (notice.Error != null) { Log("", "Предупреждение", notice.Error); full = true; continue; }
                    foreach (var item in items.Where(i => comparer.Equals(i.Path, notice.Path)))
                    {
                        if (notice.NewPath != null)
                        {
                            var previous = item.Path;
                            item.Path = notice.NewPath;
                            Log(item.Path, "Переименование", $"{previous} → {item.Path}");
                            Show(item);
                        }
                        dirty.Add(item);
                    }
                }
                if (full) { dirty.UnionWith(items); nextFull = DateTime.UtcNow.AddSeconds(30); }
                dirty.UnionWith(items.Where(i => i.Status == "Недоступен"));
                foreach (var item in dirty) { if (token.IsCancellationRequested) break; Check(item); }
                await Task.Delay(500, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            watchersStop.Cancel();
            await Task.WhenAll(watchers).ConfigureAwait(false);
            Log("", "Система", "Мониторинг остановлен");
        }
    }

    private void Check(Item item)
    {
        try
        {
            var current = FileSnapshot.Read(item.Path);
            var previous = item.Snapshot;
            if (item.Status == "Отсутствует") Log(item.Path, "Создание", "Файл снова доступен по отслеживаемому пути");
            else if (item.Status == "Недоступен") Log(item.Path, "Доступ", "Доступ восстановлен");
            if (previous == null) Log(item.Path, "Состояние", $"{current.Size} Б; {current.LastWriteUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss}; SHA-256 {current.Hash}");
            else
            {
                if (previous.Size != current.Size) Log(item.Path, "Размер", $"{previous.Size} → {current.Size} Б");
                if (previous.LastWriteUtc != current.LastWriteUtc) Log(item.Path, "Время", $"{previous.LastWriteUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss.fff} → {current.LastWriteUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss.fff}");
                if (previous.Hash != current.Hash) Log(item.Path, "SHA-256", $"{previous.Hash} → {current.Hash}");
            }
            item.Snapshot = current;
            item.Status = "Доступен";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            if (item.Status != "Отсутствует") Log(item.Path, "Удаление / отсутствие", "Файл не найден");
            item.Status = "Отсутствует";
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        {
            if (item.Status != "Недоступен") Log(item.Path, "Ошибка доступа", ex.Message);
            item.Status = "Недоступен";
        }
        Show(item);
    }
}
