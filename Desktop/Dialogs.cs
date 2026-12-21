using Invoices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace InvoiceRenamer;

public sealed partial class MainWindow
{
    ContentDialog Dialog(string title, StackPanel content) => new()
    {
        XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = title,
        Content = new ScrollViewer { Content = content, MaxHeight = Math.Max(180, Root.ActualHeight - 220) },
        PrimaryButtonText = "保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
    };

    async void EditRow(Entry row)
    {
        var panel = new StackPanel { Spacing = 8 };
        var inputs = Invoice.Labels.ToDictionary(k => k.Key, k => new TextBox { Header = k.Value, Text = row.Fields[k.Key] });
        foreach (var input in inputs.Values) panel.Children.Add(input);
        if (await Dialog("核对识别字段", panel).ShowAsync() != ContentDialogResult.Primary) return;
        var fields = inputs.ToDictionary(k => k.Key, k => k.Value.Text.Trim());
        var suggested = config.Naming.Render(fields);
        rows[rows.IndexOf(row)] = Decorate(row with { Fields = fields, Suggested = suggested, Notice = "手动编辑", Name = row.Name == row.Suggested ? suggested : row.Name });
        Refresh();
    }

    void SetTheme(string theme) => Root.RequestedTheme = theme switch
    {
        "dark" => ElementTheme.Dark, "light" => ElementTheme.Light, _ => ElementTheme.Default
    };

    async void OpenSettings(object sender, RoutedEventArgs e)
    {
        string[] providers = ["deepseek", "opencode", "custom"], themes = ["system", "light", "dark"];
        var options = config.Llm with { Keys = new(config.Llm.Keys) };
        var panel = new StackPanel { Spacing = 10 };
        var service = new ComboBox { Header = "提供商", ItemsSource = new[] { "DeepSeek", "OpenCode Go", "自定义" }, SelectedIndex = Math.Max(0, Array.IndexOf(providers, options.Provider)) };
        var url = new TextBox { Header = "Base URL" };
        var model = new ComboBox { Header = "模型", IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        var password = new PasswordBox { Header = "API Key", PasswordRevealMode = PasswordRevealMode.Hidden };
        var clear = new Button { Content = "清除 Key" };
        var refresh = new Button { Content = "刷新模型" };
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var theme = new ComboBox { Header = "主题", ItemsSource = new[] { "跟随系统", "亮色", "暗色" }, SelectedIndex = Math.Max(0, Array.IndexOf(themes, config.Ui.Theme)) };
        var conflict = new ComboBox { Header = "名称冲突", ItemsSource = new[] { "添加 _1、_2 后缀", "跳过并提示" }, SelectedIndex = config.Naming.Conflict == "skip" ? 1 : 0 };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { refresh, clear } };
        var appearance = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { theme, conflict } };
        foreach (var element in new FrameworkElement[] { appearance, service, url, password, model, actions, hint }) panel.Children.Add(element);
        var dialog = Dialog("设置", panel);
        theme.SelectionChanged += (_, _) => { SetTheme(themes[theme.SelectedIndex]); dialog.RequestedTheme = Root.RequestedTheme; };
        var drafts = new Dictionary<string, (string Url, string Model, string Password)>();
        void LoadProvider()
        {
            var p = options.Provider;
            var defaults = p == config.Llm.Provider ? config.Llm : LlmOptions.Defaults(p);
            var draft = drafts.GetValueOrDefault(p, (defaults.BaseUrl, defaults.Model, ""));
            url.Text = draft.Item1;
            model.ItemsSource = null;
            model.Text = draft.Item2;
            password.Password = draft.Item3;
            hint.Text = "";
            try { password.PlaceholderText = options.GetKey() == "" ? "未设置" : "•••••• 已保存，留空保留"; }
            catch (InvalidDataException ex) { hint.Text = ex.Message; password.PlaceholderText = "需重新输入"; }
        }
        LoadProvider();
        service.SelectionChanged += (_, _) =>
        {
            drafts[options.Provider] = (url.Text, model.Text, password.Password);
            options.Provider = providers[service.SelectedIndex];
            LoadProvider();
        };
        clear.Click += (_, _) =>
        {
            options.ChangeKey(options.Provider, "");
            password.Password = "";
            password.PlaceholderText = "保存后清除";
            hint.Text = "";
        };
        LlmOptions Collect()
        {
            var value = options with { BaseUrl = url.Text.Trim().TrimEnd('/'), Model = model.Text.Trim(), Keys = new(options.Keys) };
            if (value.BaseUrl != "") Llm.Endpoint(value.BaseUrl);
            var original = options.Provider == config.Llm.Provider ? config.Llm : LlmOptions.Defaults(options.Provider);
            if (password.Password.Trim() != "") value.ChangeKey(value.Provider, password.Password.Trim());
            else if (value.Keys.ContainsKey(value.Provider) && value.BaseUrl != original.BaseUrl.TrimEnd('/'))
                throw new InvalidDataException("服务地址已改变，请重新输入或清除此提供商的 Key。");
            return value;
        }
        async Task Fetch()
        {
            try
            {
                refresh.IsEnabled = false;
                var value = Collect();
                hint.Text = "正在加载模型…";
                var models = await Llm.Default.Models(value);
                if (options.Provider != value.Provider || url.Text.TrimEnd('/') != value.BaseUrl) return;
                var current = model.Text;
                model.ItemsSource = models;
                model.Text = current;
                hint.Text = $"已获取 {models.Length} 个模型，也可手动输入。";
            }
            catch (Exception ex) { hint.Text = "模型加载失败，可手动输入。" + ex.Message; }
            finally { refresh.IsEnabled = true; }
        }
        refresh.Click += async (_, _) => await Fetch();
        dialog.Opened += async (_, _) => { if (config.Extraction.Mode != "regex" && options.Keys.ContainsKey(options.Provider)) await Fetch(); };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try { options = Collect(); }
            catch (Exception ex) { hint.Text = ex.Message; args.Cancel = true; }
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            config.Ui = new(themes[theme.SelectedIndex]);
            config.Naming.Conflict = conflict.SelectedIndex == 1 ? "skip" : "suffix";
            config.Llm = options;
            ModeHint();
            Save();
        }
        SetTheme(config.Ui.Theme);
    }
}
