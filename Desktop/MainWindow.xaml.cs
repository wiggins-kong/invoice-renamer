using System.Collections.ObjectModel;
using System.Globalization;
using Invoices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace InvoiceRenamer;

public sealed record Piece(string Text, Brush? Tint);

public sealed record Entry(string Source, Dictionary<string,string> Fields, string Suggested, string Notice = "")
{
    public string Name { get; set; } = Suggested;
    public List<Piece> Pieces { get; set; } = [];
    public Brush? StatusBrush { get; set; }
    public GridLength Side { get; set; } = new(150);
    public string FileName => Path.GetFileName(Source);
    public string Amount => Fields["amount"] is { Length: > 0 } s ? "¥ " + s : "—";
    public string Details => string.Join("  ", new[] { Fields["invoice_no"], Fields["date"], Fields["seller"] }.Where(s => s != ""));    public bool Failed => Invoice.Required.All(k => Fields[k] == "");
    public bool Missing => !Failed && Invoice.Required.Any(k => Fields[k] == "");
    public string Glyph => Failed ? "\uE783" : Missing ? "\uE7BA" : "\uE73E";
    public string Message
    {
        get
        {
            var missing = string.Join("、", Invoice.Required.Where(k => Fields[k] == "").Select(k => Invoice.Labels[k]));
            var state = Failed ? "识别失败，跳过" : missing != "" ? "缺少" + missing : "已识别";
            return Notice == "" ? state : $"{state} · {Notice}";
        }
    }
}

public sealed partial class MainWindow : Window
{
    const double CompactHeight = 580;
    readonly ObservableCollection<Entry> rows = [];
    readonly ObservableCollection<Segment> segments = [];
    readonly MenuFlyout rowMenu = new();
    readonly string[] modes = ["hybrid", "regex", "llm"];
    readonly string[] presets = ["date invoice_no seller amount", "date invoice_no amount", "invoice_no seller amount", "seller date amount", "date type invoice_no amount"];
    readonly string dir = Storage.DirectoryPath;
    readonly CancellationTokenSource closing = new();
    readonly Settings config = new();
    Entry? menuRow;
    bool ready, readOnly, busy;
    int calls;
    Usage usage = new();

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
        if (Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop();
            Root.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        var edit = new MenuFlyoutItem { Text = "查看 / 编辑字段" };
        var reparse = new MenuFlyoutItem { Text = "LLM 重识别" };
        var remove = new MenuFlyoutItem { Text = "移除此行" };
        edit.Click += (_, _) => { if (menuRow is { } row) EditRow(row); };
        reparse.Click += (_, _) => { if (menuRow is { } row) Reparse(row); };
        remove.Click += (_, _) => { if (menuRow is { } row) RemoveRow(row); };
        rowMenu.Items.Add(edit);
        rowMenu.Items.Add(reparse);
        rowMenu.Items.Add(remove);
        Root.SizeChanged += (_, _) => Layout();
        Root.ActualThemeChanged += (_, _) => Restyle();
        Closed += (_, _) => closing.Cancel();
        AppWindow.Closing += (_, e) => { if (writing) e.Cancel = true; };
        try { config = Settings.Load(dir); }
        catch { readOnly = true; Status.Text = "无法读取设置，已暂停写入。请检查数据目录中的配置文件。"; }
        SetTheme(config.Ui.Theme);
        for (var i = 0; i < modes.Length; i++) ModeButton(i).IsChecked = modes[i] == config.Extraction.Mode;
        Fields.ItemsSource = Invoice.Labels.Values.ToArray();
        Fields.SelectedIndex = 0;
        Presets.ItemsSource = presets.Select(s => string.Join("_", Naming.Preset(s).Where(t => t.T == "field"))).ToArray();
        foreach (var item in config.Naming.Template) segments.Add(item);
        Parts.ItemsSource = segments;
        Results.ItemsSource = rows;
        Refresh();
        ready = true;
        if (!readOnly) ModeHint();
    }

    ToggleButton ModeButton(int i) => i switch { 0 => Mode0, 1 => Mode1, _ => Mode2 };

    GridLength SideColumn => new(Root.ActualWidth is > 0 and < 760 ? 104 : 150);

    void Layout()
    {
        var width = Root.ActualWidth;
        var narrow = width is > 0 and < 760;
        RailColumn.Width = new GridLength(narrow ? 224 : width is > 0 and < 900 ? 280 : 300);
        Rail.Padding = new Thickness(narrow ? 10 : 14, 10, narrow ? 8 : 12, 10);
        Pane.Padding = new Thickness(narrow ? 12 : 16, 10, narrow ? 12 : 16, 12);
        var side = SideColumn;
        if (HeadSide.Width != side)
        {
            HeadSide.Width = side;
            Restyle();
        }
        // 窄栏放不下三个并排的主操作，撤销/重命名改上下排。
        FooterSecond.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        FooterRow2.Height = narrow ? GridLength.Auto : new GridLength(0);
        Grid.SetColumn(Undo, 1);
        Grid.SetRow(Undo, 0);
        Grid.SetColumn(Rename, narrow ? 1 : 2);
        Grid.SetRow(Rename, narrow ? 1 : 0);
        // 窄栏且矮窗时模板顺序列表改自身滚动，为完整预览让出高度。
        Parts.MaxHeight = narrow && Root.ActualHeight is > 0 and < 700 ? 130 : 196;
        if (Root.ActualHeight is > 0 and < CompactHeight && rows.Count > 0) Builder.IsExpanded = false;
    }

    void Restyle()
    {
        for (var i = 0; i < rows.Count; i++) rows[i] = Decorate(rows[i]);
    }

    List<Piece> Pieces(Dictionary<string,string> fields)
    {
        var tint = new SolidColorBrush(Root.ActualTheme == ElementTheme.Dark ? Color.FromArgb(0x2E, 0x4C, 0xC2, 0xFF) : Color.FromArgb(0x26, 0x00, 0x67, 0xC0));
        var pieces = new List<Piece>();
        var separator = "";
        foreach (var part in config.Naming.Template)
        {
            if (part.T == "sep") { separator = part.V; continue; }
            if (!fields.TryGetValue(part.V, out var value) || string.IsNullOrWhiteSpace(value)) continue;
            if (pieces.Count > 0) pieces.Add(new(separator, null));
            pieces.Add(new(Renamer.Sanitize(value.Trim()), tint));
            separator = "";
        }
        return pieces;
    }

    Entry Decorate(Entry row)
    {
        var dark = Root.ActualTheme == ElementTheme.Dark;
        var ok = dark ? Color.FromArgb(255, 0x6C, 0xCB, 0x5F) : Color.FromArgb(255, 0x0F, 0x7B, 0x0F);
        var warn = dark ? Color.FromArgb(255, 0xFC, 0xE1, 0x00) : Color.FromArgb(255, 0x9D, 0x5D, 0x00);
        var bad = dark ? Color.FromArgb(255, 0xFF, 0x99, 0xA4) : Color.FromArgb(255, 0xC4, 0x2B, 0x1C);
        return row with { Pieces = Pieces(row.Fields), StatusBrush = new SolidColorBrush(row.Failed ? bad : row.Missing ? warn : ok), Side = SideColumn };
    }

    Entry Make(string source, Dictionary<string,string> fields, string notice = "")
        => Decorate(new Entry(source, fields, config.Naming.Render(fields), notice));

    void ModeHint()
    {
        Status.Text = config.Extraction.Mode switch
        {
            "regex" => "本地识别，不自动调用 LLM。",
            "llm" => "每份发票的文字将发送给所选 LLM 服务。",
            _ => "本地识别优先。缺少关键字段时，将发票文字发送给所选 LLM 服务。"
        };
        if (config.Extraction.Mode != "regex")
        {
            try { if (config.Llm.GetKey() == "") Status.Text += " 尚未配置 API Key。"; }
            catch (InvalidDataException e) { Status.Text += " " + e.Message; }
        }
    }

    void Save()
    {
        if (readOnly) { Status.Text = "原配置读取失败，本次修改仅在当前窗口生效。"; return; }
        try { config.Save(dir); }
        catch (Exception e) { Status.Text = "保存设置失败，修改仅在当前窗口生效。" + e.Message; }
    }

    void ModeClick(object sender, RoutedEventArgs e)
    {
        var index = int.Parse((string)((ToggleButton)sender).Tag);
        for (var i = 0; i < modes.Length; i++) ModeButton(i).IsChecked = i == index;
        if (!ready) return;
        config.Extraction = new(modes[index]);
        ModeHint();
        Save();
    }

    void Refresh()
    {
        var empty = rows.Count == 0;
        Empty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        Head.Visibility = Results.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        Rename.IsEnabled = rows.Any(r => !r.Failed);
        var usageText = calls == 0 ? "未调用 LLM" : $"LLM 请求 {calls} 次 · {usage}";
        Summary.Text = $"识别结果  {rows.Count} 份   ·   {usageText}";
        Total(Total1Label, Total1Value, Total1Count, "amount_excl", "金额小计");
        Total(Total2Label, Total2Value, Total2Count, "tax", "税额小计");
        Total(Total3Label, Total3Value, Total3Count, "amount", "价税合计（部分）");
        var example = rows.FirstOrDefault()?.Fields ?? new() { ["date"] = "2026年08月15日", ["invoice_no"] = "25512345678901234567", ["seller"] = "示例科技有限公司", ["amount"] = "100.00", ["buyer"] = "示例商贸有限公司", ["type"] = "电子普通发票", ["amount_cn"] = "壹佰元整", ["amount_excl"] = "94.34", ["tax"] = "5.66", ["buyer_tax_id"] = "91110108MA01XXXXXX", ["seller_tax_id"] = "91440300MA5XXXXXXX" };
        Preview.Text = config.Naming.Render(example) + ".pdf";
        Layout();
    }

    void Total(TextBlock label, TextBlock value, TextBlock count, string key, string partial)
    {
        var name = Invoice.Labels[key];
        if (rows.Count == 0)
        {
            label.Text = name;
            value.Text = "—";
            count.Text = "";
            return;
        }
        decimal sum = 0;
        int parsed = 0;
        foreach (var row in rows)
        {
            if (!decimal.TryParse(row.Fields[key], NumberStyles.Number, CultureInfo.InvariantCulture, out var number)) continue;
            sum += number;
            parsed++;
        }
        label.Text = parsed == 0 || parsed == rows.Count ? name : partial;
        value.Text = parsed == 0 ? "未统计" : sum.ToString("N2");
        count.Text = $"（{parsed}/{rows.Count} 份）";
    }

    void TemplateChanged()
    {
        config.Naming.Template = [..segments];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var next = config.Naming.Render(row.Fields);
            rows[i] = Decorate(row with { Suggested = next, Name = row.Name == row.Suggested ? next : row.Name });
        }
        Refresh();
        Save();
    }

    void AddField(object sender, RoutedEventArgs e)
    {
        if (Fields.SelectedIndex < 0) return;
        segments.Add(new("field", Invoice.Labels.Keys.ElementAt(Fields.SelectedIndex)));
        TemplateChanged();
    }

    void AddSeparator(object sender, RoutedEventArgs e)
    {
        if (Sep.Text.Length == 0) return;
        segments.Add(new("sep", Sep.Text == "空格" ? " " : Sep.Text));
        TemplateChanged();
    }

    void MovePart(object sender, RoutedEventArgs e)
    {
        int i = Parts.SelectedIndex, delta = int.Parse((string)((Button)sender).Tag);
        if (i < 0 || i + delta < 0 || i + delta >= segments.Count) return;
        if (delta == 0) segments.RemoveAt(i);
        else { segments.Move(i, i + delta); Parts.SelectedIndex = i + delta; }
        TemplateChanged();
    }

    void Reordered(ListViewBase sender, DragItemsCompletedEventArgs e) => TemplateChanged();

    void PresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Presets.SelectedIndex < 0) return;
        segments.Clear();
        foreach (var part in Naming.Preset(presets[Presets.SelectedIndex])) segments.Add(part);
        Presets.SelectedIndex = -1;
        TemplateChanged();
    }

    // 片段层是着色视图，压在始终可编辑的 TextBox 上；编辑时让 TextBox 显形。
    void NameCellChanged(FrameworkElement sender, DataContextChangedEventArgs args) => ShowName((Grid)sender, false);
    void NameGotFocus(object sender, RoutedEventArgs e) => ShowName((Grid)((TextBox)sender).Parent, true);
    void NameLostFocus(object sender, RoutedEventArgs e) => ShowName((Grid)((TextBox)sender).Parent, false);

    void ShowName(Grid cell, bool editing)
    {
        var box = (TextBox)cell.Children[0];
        var parts = (ItemsControl)cell.Children[1];
        var tinted = !editing && cell.DataContext is Entry row && row.Name == row.Suggested && row.Pieces.Count > 0;
        parts.Visibility = tinted ? Visibility.Visible : Visibility.Collapsed;
        box.Opacity = tinted ? 0 : 1;
    }

    void MoreClick(object sender, RoutedEventArgs e)
    {
        menuRow = (Entry)((FrameworkElement)sender).DataContext;
        rowMenu.ShowAt((FrameworkElement)sender);
    }

    void OnDragOver(object sender, DragEventArgs e)
    {
        if (busy || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        DropVeil.Visibility = Visibility.Visible;
    }

    void OnDragLeave(object sender, DragEventArgs e) => DropVeil.Visibility = Visibility.Collapsed;

    async void OnDrop(object sender, DragEventArgs e)
    {
        DropVeil.Visibility = Visibility.Collapsed;
        if (busy || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            var files = await e.DataView.GetStorageItemsAsync();
            await Run(() => AddFiles(files.Select(f => f.Path).ToArray()));
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { deferral.Complete(); }
    }

    async void FileClick(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add(".pdf");
        var files = await picker.PickMultipleFilesAsync();
        if (files.Count > 0) await AddFiles(files.Select(f => f.Path).ToArray());
    });

    async void FolderClick(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var picker = new FolderPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null) await AddFiles([folder.Path]);
    });

    async Task Run(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        DropVeil.Visibility = Visibility.Collapsed;
        Root.IsEnabled = false;
        try { await action(); }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            Bar.Visibility = Visibility.Collapsed;
            Root.IsEnabled = true;
            busy = false;
            Refresh();
        }
    }

    async Task AddFiles(string[] inputs)
    {
        Status.Text = "正在查找 PDF…";
        var existing = rows.Select(r => r.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 12, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var files = await Task.Run(() => inputs.SelectMany(p => Directory.Exists(p) ? Directory.EnumerateFiles(p, "*.pdf", options) : new[] { p })
            .Where(p => p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && existing.Add(p)).ToArray());
        if (files.Length == 0) { Status.Text = "未找到新的 PDF 文件。"; return; }
        var before = calls;
        Bar.Maximum = files.Length;
        Bar.Value = 0;
        Bar.Visibility = Visibility.Visible;
        foreach (var file in files)
        {
            closing.Token.ThrowIfCancellationRequested();
            var progress = $"{Bar.Value + 1} / {files.Length}    {Path.GetFileName(file)}";
            Status.Text = "本地解析    " + progress;
            var fields = Invoice.Empty();
            string notice = "";
            try
            {
                var result = await Task.Run(() => Invoice.Read(file));
                fields = result.Fields;
                if (Llm.Needed(config.Extraction.Mode, fields))
                {
                    Status.Text = "LLM 识别    " + progress;
                    notice = await CallModel(result.Text, fields, config.Extraction.Mode == "llm");
                }
            }
            catch (Exception ex) { notice = ex.Message; }
            rows.Add(Make(file, fields, notice));
            Bar.Value++;
        }
        Status.Text = $"本批处理 {files.Length} 份，LLM 请求 {calls - before} 次。请核对后再重命名。";
    }

    async Task<string> CallModel(string text, Dictionary<string,string> fields, bool replace)
    {
        var used = await Llm.Default.Extract(config.Llm, text, fields, replace, () => calls++, closing.Token);
        usage += used;
        return "LLM · " + used;
    }

    async void Reparse(Entry row) => await Run(async () =>
    {
        Status.Text = "LLM 重识别    " + row.FileName;
        Bar.IsIndeterminate = true;
        Bar.Visibility = Visibility.Visible;
        try
        {
            var result = await Task.Run(() => Invoice.Read(row.Source));
            var fields = new Dictionary<string, string>(row.Fields);
            var notice = await CallModel(result.Text, fields, true);
            rows[rows.IndexOf(row)] = Make(row.Source, fields, notice);
            Status.Text = "已更新    " + row.FileName;
        }
        finally { Bar.IsIndeterminate = false; }
    });

    void RemoveRow(Entry row) { rows.Remove(row); Refresh(); }
    void ClearClick(object sender, RoutedEventArgs e) { rows.Clear(); calls = 0; usage = new(); Refresh(); ModeHint(); }

    bool writing;
    async Task ChangeFiles(bool undo)
    {
        var files = rows.Where(r => !r.Failed).Select(r => (r.Source, r.Name)).ToArray();
        var service = new Renamer(dir);
        writing = true;
        Status.Text = undo ? "正在撤销…" : "正在重命名…";
        try
        {
            var changes = await Task.Run(() => undo ? service.Undo() : service.Apply(files, config.Naming.Conflict == "skip"));
            foreach (var result in changes)
            {
                var row = rows.FirstOrDefault(r => r.Source.Equals(result.Source, StringComparison.OrdinalIgnoreCase));
                if (row != null) rows[rows.IndexOf(row)] = row with { Source = result.Target ?? row.Source, Notice = result.Message };
            }
            var skipped = changes.FirstOrDefault(r => r.Target == null);
            Status.Text = changes.Count == 0 ? "没有可操作的文件" : $"{(undo ? "已撤销" : "已重命名")} {changes.Count(r => r.Target != null)} / {changes.Count} 份" +
                (skipped == null ? "" : $"，{Path.GetFileName(skipped.Source)}  {skipped.Message}");
        }
        finally { writing = false; }
    }
    async void RenameClick(object sender, RoutedEventArgs e) => await Run(() => ChangeFiles(false));
    async void UndoClick(object sender, RoutedEventArgs e) => await Run(() => ChangeFiles(true));
}
