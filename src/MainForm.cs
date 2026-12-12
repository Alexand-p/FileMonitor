using System.Text;

internal sealed class MainForm : Form
{
    private readonly DataGridView files = Grid();
    private readonly DataGridView journal = Grid();
    private readonly Button add = Button("Добавить файлы"), remove = Button("Исключить"), start = Button("Запустить"), stop = Button("Остановить"), export = Button("Экспорт CSV"), clear = Button("Очистить журнал");
    private readonly ToolStripStatusLabel status = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 200 };
    private readonly List<FileView> selected = new();
    private readonly List<LogEntry> logs = new();
    private FileMonitor? monitor;
    private CancellationTokenSource? cancellation;
    private Task? running;
    private int nextId;
    private bool closing;

    public MainForm()
    {
        Text = "FileMonitor — мониторинг изменений файлов";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1200, 760);
        MinimumSize = new Size(850, 540);
        Font = new Font("Segoe UI", 10);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 7 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 48));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 52));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        Controls.Add(layout);
        layout.Controls.Add(Bar(add, remove, start, stop), 0, 0);
        layout.Controls.Add(Heading("Отслеживаемые файлы"), 0, 1);
        layout.Controls.Add(files, 0, 2);
        layout.Controls.Add(Heading("Журнал событий"), 0, 3);
        layout.Controls.Add(Bar(export, clear), 0, 4);
        layout.Controls.Add(journal, 0, 5);
        var strip = new StatusStrip { Dock = DockStyle.Fill, SizingGrip = false };
        strip.Items.Add(status);
        layout.Controls.Add(strip, 0, 6);
        Column(files, "Имя", 145); Column(files, "Полный путь", 230); Column(files, "Размер, Б", 100);
        Column(files, "Изменён (местное время)", 180); Column(files, "SHA-256", 325); Column(files, "Состояние", 120);
        Column(journal, "Время события", 175); Column(journal, "Файл", 260); Column(journal, "Тип", 150); Column(journal, "Описание", 780);
        add.Click += (_, _) => AddFiles();
        remove.Click += (_, _) => RemoveFiles();
        start.Click += (_, _) => StartMonitoring();
        stop.Click += async (_, _) => await StopMonitoring();
        export.Click += (_, _) => Export();
        clear.Click += (_, _) => { logs.Clear(); journal.Rows.Clear(); RefreshControls(); };
        files.SelectionChanged += (_, _) => RefreshControls();
        timer.Tick += (_, _) => { Drain(); if (running?.IsCompleted == true && cancellation?.IsCancellationRequested == false) _ = StopMonitoring(); };
        timer.Start();
        FormClosing += async (_, e) =>
        {
            if (running == null || closing) return;
            e.Cancel = true;
            await StopMonitoring();
            closing = true;
            Close();
        };
        FormClosed += (_, _) => timer.Dispose();
        RefreshControls();
    }

    private static Button Button(string title) => new() { Text = title, AutoSize = true, Height = 34, Padding = new Padding(8, 0, 8, 0), Margin = new Padding(0, 0, 8, 0) };
    private static Label Heading(string text) => new() { Text = text, Dock = DockStyle.Fill, Font = new Font("Segoe UI", 10, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft };
    private static FlowLayoutPanel Bar(params Control[] controls)
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
        bar.Controls.AddRange(controls);
        return bar;
    }
    private static DataGridView Grid() => new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        BackgroundColor = SystemColors.Window, AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None,
        ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithoutHeaderText
    };
    private static void Column(DataGridView grid, string title, int width) => grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = title, Width = width, SortMode = DataGridViewColumnSortMode.NotSortable });

    private void AddFiles()
    {
        using var dialog = new OpenFileDialog { Multiselect = true, Filter = "Все файлы (*.*)|*.*", Title = "Выберите файлы для мониторинга" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        foreach (string path in dialog.FileNames)
        {
            if (selected.Any(f => StringComparer.OrdinalIgnoreCase.Equals(f.Path, path))) continue;
            var item = new FileView(++nextId, path, null, "Ожидание");
            selected.Add(item);
            int index = files.Rows.Add(Path.GetFileName(path), path, "", "", "", item.Status);
            files.Rows[index].Tag = item.Id;
        }
        RefreshControls();
    }
    private void RemoveFiles()
    {
        foreach (DataGridViewRow row in files.SelectedRows.Cast<DataGridViewRow>().ToArray())
        {
            selected.RemoveAll(f => f.Id == (int)row.Tag!);
            files.Rows.Remove(row);
        }
        RefreshControls();
    }
    private void StartMonitoring()
    {
        if (running != null || selected.Count == 0) return;
        monitor = new FileMonitor();
        cancellation = new CancellationTokenSource();
        var engine = monitor;
        var token = cancellation.Token;
        var input = selected.ToArray();
        foreach (DataGridViewRow row in files.Rows) { row.Cells[2].Value = ""; row.Cells[3].Value = ""; row.Cells[4].Value = ""; row.Cells[5].Value = "Проверка"; }
        running = Task.Run(() => engine.RunAsync(input, token));
        RefreshControls();
    }
    private async Task StopMonitoring()
    {
        if (running == null || cancellation == null) return;
        if (cancellation.IsCancellationRequested) { try { await running; } catch { } return; }
        cancellation.Cancel();
        RefreshControls();
        try { await running; }
        catch (Exception ex) { Append(new(DateTime.Now, "", "Ошибка", ex.Message)); }
        while (monitor != null && !monitor.Updates.IsEmpty) Drain();
        cancellation.Dispose();
        cancellation = null;
        running = null;
        monitor = null;
        RefreshControls();
    }
    private void Drain()
    {
        if (monitor == null) return;
        for (int i = 0; i < 500 && monitor.Updates.TryDequeue(out var update); i++)
        {
            if (update.Log != null) Append(update.Log);
            if (update.File is not { } view) continue;
            int index = selected.FindIndex(f => f.Id == view.Id);
            if (index < 0) continue;
            selected[index] = view;
            var row = files.Rows.Cast<DataGridViewRow>().First(r => (int)r.Tag! == view.Id);
            row.Cells[0].Value = Path.GetFileName(view.Path);
            row.Cells[1].Value = view.Path;
            row.Cells[2].Value = view.Status == "Доступен" ? view.Snapshot?.Size.ToString() : "";
            row.Cells[3].Value = view.Status == "Доступен" ? view.Snapshot?.LastWriteUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss.fff") : "";
            row.Cells[4].Value = view.Status == "Доступен" ? view.Snapshot?.Hash : "";
            row.Cells[5].Value = view.Status;
        }
        RefreshControls();
    }
    private void Append(LogEntry entry)
    {
        logs.Add(entry);
        int index = journal.Rows.Add(entry.Time.ToString("dd.MM.yyyy HH:mm:ss.fff"), entry.Path, entry.Type, entry.Details);
        if (index >= 0) journal.FirstDisplayedScrollingRowIndex = index;
    }
    private void RefreshControls()
    {
        bool active = running != null;
        add.Enabled = !active;
        remove.Enabled = !active && files.SelectedRows.Count > 0;
        start.Enabled = !active && selected.Count > 0;
        stop.Enabled = active && cancellation?.IsCancellationRequested == false;
        export.Enabled = logs.Count > 0;
        clear.Enabled = logs.Count > 0;
        status.Text = $"{(active ? cancellation?.IsCancellationRequested == true ? "Остановка…" : "Мониторинг активен" : "Мониторинг остановлен")}   |   Файлов: {selected.Count}   |   Записей: {logs.Count}";
    }
    private static string Csv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
    private void Export()
    {
        using var dialog = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = "FileMonitor_log.csv", DefaultExt = "csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            if (selected.Any(f => StringComparer.OrdinalIgnoreCase.Equals(f.Path, dialog.FileName)))
                throw new IOException("Нельзя записывать журнал в отслеживаемый файл.");
            using var writer = new StreamWriter(dialog.FileName, false, new UTF8Encoding(true));
            writer.WriteLine("Время;Файл;Тип;Описание");
            foreach (var entry in logs) writer.WriteLine(string.Join(";", new[] { entry.Time.ToString("yyyy-MM-dd HH:mm:ss.fff"), entry.Path, entry.Type, entry.Details }.Select(Csv)));
            MessageBox.Show(this, "Журнал сохранён.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
