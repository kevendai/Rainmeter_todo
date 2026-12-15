using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rainmeter.Desktop;

public sealed partial class MainWindow
{
    private async Task<JsonDocument> PluginConfigCommandAsync(string action, string id, object? request = null)
    {
        var resultPath = Path.Combine(Path.GetTempPath(), "rw-plugin-config-" +
            Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var start = new ProcessStartInfo(Path.Combine(todoRoot, "TodoHost.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = request is not null,
                ArgumentList = { action, id, request is null ? resultPath : "-" }
            };
            if (request is not null) start.StandardInputEncoding = new UTF8Encoding(false);
            if (request is not null) start.ArgumentList.Add(resultPath);
            using var process = Process.Start(start)
                ?? throw new InvalidOperationException("无法启动插件配置服务。");
            if (request is not null)
            {
                await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request));
                process.StandardInput.Close();
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch
            {
                if (!process.HasExited) process.Kill();
                throw;
            }
            if (!File.Exists(resultPath)) throw new InvalidOperationException("配置服务没有返回结果。");
            var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            if (process.ExitCode != 0 || Value(result.RootElement, "ok") != "True")
            {
                var error = Value(result.RootElement, "error", "插件配置操作失败。");
                result.Dispose();
                throw new InvalidOperationException(error);
            }
            return result;
        }
        finally { if (File.Exists(resultPath)) File.Delete(resultPath); }
    }

    private static string ConfigFieldValue(JsonElement field)
    {
        if (!field.TryGetProperty("value", out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return "";
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" :
            value.ValueKind == JsonValueKind.True ? "True" :
            value.ValueKind == JsonValueKind.False ? "False" : value.GetRawText();
    }

    private async Task ShowPluginConfigAsync(string id)
    {
        JsonDocument model;
        try { model = await PluginConfigCommandAsync("UiPluginConfigModel", id); }
        catch (Exception ex) { ShowMessage("无法读取插件配置：" + ex.Message); return; }
        try
        {
          using (model)
          {
            var name = Value(model.RootElement, "name", "插件");
            const string paperPlugin = "io.github.kevendai.arxiv";
            const string aiPlugin = "io.github.kevendai.ai-deepseek";
            bool translation = id == "io.github.kevendai.translate-tencent";
            if (translation) name = "翻译插件";
            static string TranslationProvider(string key) => key switch
            {
                "secret_id" or "secret_key" or "api_endpoint" or "region" => "tencent",
                "azure_key" or "azure_region" => "azure",
                _ => ""
            };
            ComboBox? translationProvider = null;
            var providerCards = new List<(FrameworkElement Card, string Provider)>();
            static bool IsPaperScoringSetting(string key) => key is "title_prompt" or "abstract_prompt"
                or "categories" or "exclude_categories" or "title_threshold"
                or "title_batch_size" or "abstract_batch_size";
            static bool IsPaperPrompt(string key) => key is "title_prompt" or "abstract_prompt";
            var fieldRows = Items(model.RootElement, "fields")
                .Where(field => id != paperPlugin || !IsPaperScoringSetting(Value(field, "key")))
                .Select(field => field.Clone()).ToList();
            if (id == aiPlugin)
            {
                try
                {
                    using var paperModel = await PluginConfigCommandAsync("UiPluginConfigModel", paperPlugin);
                    fieldRows.AddRange(Items(paperModel.RootElement, "fields")
                        .Where(field => IsPaperScoringSetting(Value(field, "key"))).Select(field => field.Clone()));
                }
                catch { /* The AI provider can also be configured without the paper plugin. */ }
            }
            var edits = new Dictionary<string, Func<object?>>();
            var clearSecrets = new Dictionary<string, CheckBox>();
            Action<string>? refreshAddress = null;
            var sections = new StackPanel { Spacing = 16, HorizontalAlignment = HorizontalAlignment.Stretch };
            sections.Children.Add(Text("调整“" + name + "”的运行设置。敏感项只在保存时提交，留空保持原值。", 13, muted: true));
            if (Value(model.RootElement, "conversion_management") == "True")
                sections.Children.Add(BuildCalendarConversionManager(id, model.RootElement));
            var grouped = fieldRows.GroupBy(field => Value(field, "section"));
            foreach (var group in grouped)
            {
                var section = new StackPanel { Spacing = 13 };
                section.Children.Add(Text(group.Key, 17, true));
                foreach (var field in group)
                {
                    var key = Value(field, "key");
                    if (id == "io.github.kevendai.paper-snapshot-sync" && key == "address_source") continue;
                    var kind = Value(field, "type");
                    var service = Value(field, "service");
                    var enabled = Value(field, "available", "True") != "False";
                    var item = new StackPanel { Spacing = 6 };
                    item.Children.Add(Text(Value(field, "title"), 14, true));
                    var description = Value(field, "description");
                    if (description != "") item.Children.Add(Text(description, 12, muted: true));
                    if (!enabled) item.Children.Add(Text("依赖服务当前不可用：" +
                        Value(field, "reason", "请先启用对应插件。"), 12, muted: true));
                    if (id == "io.github.kevendai.paper-snapshot-sync" && key == "file_url")
                    {
                        var stored = ConfigFieldValue(field);
                        var parsed = Uri.TryCreate(stored, UriKind.Absolute, out var address) &&
                            (address.Scheme == "http" || address.Scheme == "https") ? address : null;
                        var sourceField = fieldRows.FirstOrDefault(row => Value(row, "key") == "address_source");
                        var savedSource = sourceField.ValueKind == JsonValueKind.Undefined ? "" : ConfigFieldValue(sourceField);
                        var ssdpIp = Value(model.RootElement, "address_provider_ip");
                        var mode = EditorControl(new ComboBox { Header = "IP 地址来源", HorizontalAlignment = HorizontalAlignment.Stretch });
                        mode.Items.Add(new ComboBoxItem { Content = "手动填写（HTTP）", Tag = "http" });
                        mode.Items.Add(new ComboBoxItem { Content = "手动填写（HTTPS）", Tag = "https" });
                        mode.Items.Add(new ComboBoxItem { Content = "SSDP 自动发现", Tag = "ssdp" });
                        mode.SelectedIndex = savedSource == "manual" || savedSource == "" && ssdpIp == ""
                            ? parsed?.Scheme == "https" ? 1 : 0 : 2;
                        var host = EditorControl(new TextBox { Header = "IP 地址 / 主机名", Text = parsed?.Host ?? "",
                            MinHeight = 40 });
                        var manualHost = host.Text;
                        host.TextChanged += (_, _) => { if (mode.SelectedIndex != 2) manualHost = host.Text; };
                        var port = EditorControl(new TextBox { Header = "端口", Text = parsed?.Port.ToString() ?? "8900",
                            MinHeight = 40, Width = 130 });
                        var query = parsed?.Query ?? "";
                        var path = EditorControl(new TextBox { Header = "路径（可选）", Text = parsed?.AbsolutePath == "/" ? "" : parsed?.AbsolutePath ?? "",
                            MinHeight = 40 });
                        var addressRow = new Grid { ColumnSpacing = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
                        addressRow.ColumnDefinitions.Add(new ColumnDefinition());
                        addressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
                        addressRow.Children.Add(host);
                        Grid.SetColumn(port, 1);
                        addressRow.Children.Add(port);
                        void UpdateHost()
                        {
                            var automatic = mode.SelectedIndex == 2;
                            host.Text = automatic ? ssdpIp : manualHost;
                            host.IsEnabled = !automatic;
                            port.Visibility = mode.SelectedIndex == 1 ? Visibility.Collapsed : Visibility.Visible;
                            addressRow.ColumnDefinitions[1].Width = new GridLength(mode.SelectedIndex == 1 ? 0 : 130);
                            addressRow.ColumnSpacing = mode.SelectedIndex == 1 ? 0 : 10;
                        }
                        void NormalizeHost()
                        {
                            if (mode.SelectedIndex == 2) return;
                            var raw = host.Text.Trim();
                            if (!(raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))) return;
                            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Host == "")
                                throw new InvalidOperationException("服务器地址无效。");
                            manualHost = uri.Host;
                            mode.SelectedIndex = uri.Scheme == "https" ? 1 : 0;
                            host.Text = manualHost;
                            if (uri.Scheme == "http") port.Text = uri.Port.ToString();
                            if (uri.AbsolutePath != "/") path.Text = uri.AbsolutePath;
                            query = uri.Query;
                        }
                        host.LostFocus += (_, _) =>
                        {
                            try { NormalizeHost(); }
                            catch (Exception ex) { ShowMessage(ex.Message); }
                        };
                        mode.SelectionChanged += (_, _) => UpdateHost();
                        UpdateHost();
                        refreshAddress = value => { ssdpIp = value; if (mode.SelectedIndex == 2) host.Text = ssdpIp; };
                        item.Children.Add(mode); item.Children.Add(addressRow); item.Children.Add(path);
                        edits["address_source"] = () => mode.SelectedIndex == 2 ? "ssdp" : "manual";
                        edits["file_url"] = () =>
                        {
                            NormalizeHost();
                            var selectedHost = mode.SelectedIndex == 2 ? ssdpIp : host.Text.Trim();
                            if (selectedHost == "") throw new InvalidOperationException(mode.SelectedIndex == 2
                                ? "SSDP 尚未提供地址，请先执行 SSDP 插件。" : "请填写服务器 IP 或主机名。");
                            var number = -1;
                            if (mode.SelectedIndex != 1 && (!int.TryParse(port.Text.Trim(), out number) || number is < 1 or > 65535))
                                throw new InvalidOperationException("端口必须是 1–65535。");
                            var builder = parsed is null ? new UriBuilder() : new UriBuilder(parsed);
                            builder.Scheme = mode.SelectedIndex == 1 ? "https" : "http";
                            builder.Host = selectedHost; builder.Port = number; builder.Path = path.Text.Trim();
                            builder.Query = query;
                            return builder.Uri.AbsoluteUri.TrimEnd('/');
                        };
                        section.Children.Add(item);
                        continue;
                    }
                    if (service != "")
                    {
                        var choices = EditorControl(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
                        choices.Items.Add(new ComboBoxItem { Content = "不使用", Tag = "" });
                        foreach (var option in Items(field, "options"))
                        {
                            var optionId = Value(option, "id");
                            var label = Value(option, "name", optionId);
                            if (Value(option, "billing") == "may_charge") label += "（可能收费）";
                            choices.Items.Add(new ComboBoxItem { Content = label, Tag = optionId });
                        }
                        var current = ConfigFieldValue(field);
                        choices.SelectedItem = choices.Items.OfType<ComboBoxItem>()
                            .FirstOrDefault(choice => choice.Tag?.ToString() == current) ?? choices.Items[0];
                        edits[key] = () => (choices.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
                        item.Children.Add(choices);
                    }
                    else if (kind == "boolean")
                    {
                        var toggle = new ToggleSwitch { IsOn = ConfigFieldValue(field) == "True",
                            OnContent = "", OffContent = "", IsEnabled = enabled };
                        edits[key] = () => toggle.IsOn;
                        item.Children.Add(toggle);
                    }
                    else if (translation && key == "azure_region")
                    {
                        var regions = EditorControl(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
                        regions.Items.Add(new ComboBoxItem { Content = "全局（Global）", Tag = "" });
                        var regionNames = new[]
                        {
                            "Australia East", "Brazil South", "Canada Central", "Central India", "Central US",
                            "East Asia", "East US", "East US 2", "France Central", "Japan East", "Japan West",
                            "Korea Central", "North Central US", "North Europe", "South Africa North",
                            "South Central US", "Southeast Asia", "Sweden Central", "UAE North", "UK South",
                            "West Central US", "West Europe", "West US", "West US 2"
                        };
                        var savedRegion = ConfigFieldValue(field).Trim().ToLowerInvariant();
                        if (savedRegion == "global") savedRegion = "";
                        foreach (var region in regionNames)
                            regions.Items.Add(new ComboBoxItem { Content = region, Tag = region.Replace(" ", "").ToLowerInvariant() });
                        if (!regions.Items.OfType<ComboBoxItem>().Any(option => (string)option.Tag == savedRegion))
                            regions.Items.Add(new ComboBoxItem { Content = savedRegion, Tag = savedRegion });
                        regions.SelectedItem = regions.Items.OfType<ComboBoxItem>()
                            .First(option => (string)option.Tag == savedRegion);
                        edits[key] = () => (regions.SelectedItem as ComboBoxItem)?.Tag;
                        item.Children.Add(regions);
                    }
                    else if (field.TryGetProperty("options", out var choicesJson) &&
                        choicesJson.ValueKind == JsonValueKind.Array && choicesJson.GetArrayLength() > 0)
                    {
                        var choices = EditorControl(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch,
                            IsEnabled = enabled });
                        foreach (var option in choicesJson.EnumerateArray())
                        {
                            var label = option.ValueKind == JsonValueKind.String ? option.GetString() ?? "" : option.GetRawText();
                            var display = translation && key == "provider"
                                ? label == "azure" ? "Azure Translator" : "腾讯云" : label;
                            choices.Items.Add(new ComboBoxItem { Content = display, Tag = label });
                        }
                        var current = ConfigFieldValue(field);
                        choices.SelectedItem = choices.Items.OfType<ComboBoxItem>()
                            .FirstOrDefault(choice => choice.Tag?.ToString() == current) ?? choices.Items[0];
                        edits[key] = () => choices.IsEnabled ? (choices.SelectedItem as ComboBoxItem)?.Tag?.ToString() : null;
                        if (translation && key == "provider") translationProvider = choices;
                        item.Children.Add(choices);
                    }
                    else if (Value(field, "secret") == "True")
                    {
                        var box = EditorControl(new PasswordBox {
                            PlaceholderText = Value(field, "has_secret") == "True" ? "已保存，留空保持不变" : "输入密钥",
                            PasswordRevealMode = PasswordRevealMode.Peek, IsEnabled = enabled });
                        edits[key] = () => box.IsEnabled && box.Password != "" ? box.Password : null;
                        item.Children.Add(box);
                        if (Value(field, "has_secret") == "True")
                        {
                            var clear = new CheckBox { Content = "清除此密钥", IsEnabled = enabled };
                            clear.Checked += (_, _) => box.IsEnabled = false;
                            clear.Unchecked += (_, _) => box.IsEnabled = enabled;
                            clearSecrets[key] = clear;
                            item.Children.Add(clear);
                        }
                    }
                    else
                    {
                        var multi = kind == "multiline" || key.Contains("prompt", StringComparison.OrdinalIgnoreCase);
                        var box = EditorControl(new TextBox { Text = ConfigFieldValue(field),
                            IsEnabled = enabled, AcceptsReturn = multi,
                            TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap,
                            MinHeight = id == aiPlugin && IsPaperPrompt(key) ? 240 : multi ? 94 : 40 });
                        edits[key] = () => box.IsEnabled ? box.Text : null;
                        item.Children.Add(box);
                        if (id == aiPlugin && IsPaperPrompt(key))
                        {
                            const string marker = "<INSERT_PAPER_LIST_HERE>";
                            var caret = box.Text.Length;
                            box.SelectionChanged += (_, _) => caret = box.SelectionStart;
                            var label = key == "title_prompt" ? "插入标题论文占位符" : "插入摘要论文占位符";
                            var insert = Action(label, () =>
                            {
                                var beforeCaret = box.Text[..Math.Clamp(caret, 0, box.Text.Length)];
                                var position = beforeCaret.Replace(marker, "", StringComparison.Ordinal).Length;
                                box.Text = box.Text.Replace(marker, "", StringComparison.Ordinal)
                                    .Insert(position, marker);
                                box.SelectionStart = position + marker.Length;
                                box.SelectionLength = 0;
                                box.Focus(FocusState.Programmatic);
                            });
                            insert.IsEnabled = enabled;
                            item.Children.Add(insert);
                        }
                    }
                    section.Children.Add(item);
                    if (translation && TranslationProvider(key) is { Length: > 0 } provider)
                        providerCards.Add((item, provider));
                }
                var card = Card(section, 18);
                sections.Children.Add(card);
                if (translation && group.Key is "腾讯云" or "Azure")
                    providerCards.Add((card, group.Key == "Azure" ? "azure" : "tencent"));
            }
            string SelectedTranslationProvider() => (translationProvider?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "tencent";
            bool IsVisibleSetting(string key) => !translation || TranslationProvider(key) == "" ||
                TranslationProvider(key) == SelectedTranslationProvider();
            if (translationProvider is not null)
            {
                void UpdateProviderVisibility()
                {
                    foreach (var (element, provider) in providerCards)
                        element.Visibility = provider == SelectedTranslationProvider() ? Visibility.Visible : Visibility.Collapsed;
                }
                translationProvider.SelectionChanged += (_, _) => UpdateProviderVisibility();
                UpdateProviderVisibility();
            }
            if (Value(model.RootElement, "scan") == "True")
                sections.Children.Add(BuildSsdpScanner(id, edits));
            var error = Text("", 12, muted: true);
            sections.Children.Add(error);
            var dialog = EditorDialog(name + " · 配置", sections, "保存配置",
                id == aiPlugin ? 600 : 560);
            if (dialog.Content is ScrollViewer scroller) scroller.MaxHeight = 640;
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                try
                {
                    var values = new Dictionary<string, object?>();
                    foreach (var edit in edits)
                    {
                        if (!IsVisibleSetting(edit.Key)) continue;
                        var value = edit.Value();
                        if (value is not null) values[edit.Key] = value;
                    }
                    if (id == aiPlugin)
                    {
                        const string marker = "<INSERT_PAPER_LIST_HERE>";
                        foreach (var (key, label) in new[] { ("title_prompt", "标题"), ("abstract_prompt", "摘要") })
                            if (values.TryGetValue(key, out var prompt) &&
                                (prompt?.ToString()?.Contains(marker, StringComparison.Ordinal) != true))
                                throw new InvalidOperationException(label + "评分提示词缺少论文插入占位符 " + marker + "。请插入后再保存。");
                    }
                    var paperValues = id == aiPlugin
                        ? values.Where(entry => IsPaperScoringSetting(entry.Key))
                            .ToDictionary(entry => entry.Key, entry => entry.Value)
                        : new Dictionary<string, object?>();
                    foreach (var key in paperValues.Keys) values.Remove(key);
                    var clear_secrets = clearSecrets.Where(entry => IsVisibleSetting(entry.Key) && entry.Value.IsChecked == true)
                        .Select(entry => entry.Key).ToArray();
                    using var result = await PluginConfigCommandAsync("UiPluginConfigSave", id,
                        new { values, clear_secrets });
                    if (paperValues.Count > 0)
                        using (var promptsSaved = await PluginConfigCommandAsync("UiPluginConfigSave", paperPlugin,
                            new { values = paperValues, clear_secrets = Array.Empty<string>() })) { }
                    using var saved = await PluginConfigCommandAsync("UiPluginConfigModel", id);
                    foreach (var field in Items(saved.RootElement, "fields"))
                    {
                        var key = Value(field, "key");
                        if (Value(field, "type") != "boolean" ||
                            !values.TryGetValue(key, out var requested) || requested is not bool expected) continue;
                        if ((ConfigFieldValue(field) == "True") != expected)
                            throw new InvalidOperationException("“" + Value(field, "title") + "”未能保存，请重试。");
                    }
                }
                catch (Exception ex) { error.Text = ex.Message; error.StartBringIntoView(); args.Cancel = true; }
                finally { deferral.Complete(); }
            };
            DispatcherTimer? addressTimer = null;
            if (refreshAddress is not null)
            {
                addressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                var polling = false;
                addressTimer.Tick += async (_, _) =>
                {
                    if (polling) return;
                    polling = true;
                    try
                    {
                        using var latest = await PluginConfigCommandAsync("UiPluginConfigModel", id);
                        refreshAddress(Value(latest.RootElement, "address_provider_ip"));
                    }
                    catch { }
                    finally { polling = false; }
                };
                addressTimer.Start();
            }
            try { if (await dialog.ShowAsync() == ContentDialogResult.Primary) Render(); }
            finally { addressTimer?.Stop(); }
          }
        }
        catch (Exception ex) { ShowMessage("插件配置界面未能打开：" + ex.Message); }
    }

    private Border BuildCalendarConversionManager(string pluginId, JsonElement model)
    {
        var content = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        content.Children.Add(Text("已转入待办的日程", 17, true));
        content.Children.Add(Text("历史实例不再逐条显示；周期日程仅显示最近日期。仅取消下次会顺延日期，停止以后会从列表移除；已有待办会保留。", 12, muted: true));
        var rows = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };
        var status = Text("", 12, muted: true);
        content.Children.Add(rows);
        content.Children.Add(status);

        void Populate(JsonElement source)
        {
            rows.Children.Clear();
            var conversions = Items(source, "conversions").ToArray();
            if (conversions.Length == 0)
            {
                rows.Children.Add(Text("目前没有日程转待办记录。", 13, muted: true));
                return;
            }
            foreach (var conversion in conversions)
            {
                var occurrenceKey = Value(conversion, "occurrence_key");
                var details = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
                details.Children.Add(Text(Value(conversion, "title", "未命名日程"), 14, true));
                var date = Value(conversion, "date");
                var isSeries = Value(conversion, "series") == "True";
                var mode = isSeries ? "周期自动转入" : "仅本次";
                var visibility = Value(conversion, "hide_event") == "True" ? "当前已隐藏" : "日程仍显示";
                details.Children.Add(Text(string.Join(" · ", new[] { date, mode, visibility }.Where(x => x != "")), 12, muted: true));
                var cancel = new Button
                {
                    Content = "取消转入",
                    MinWidth = 84,
                    MinHeight = 38,
                    Padding = new Thickness(10, 0, 10, 0),
                    CornerRadius = new CornerRadius(10),
                    Background = EditorField,
                    BorderBrush = EditorStroke,
                    BorderThickness = new Thickness(1),
                    Foreground = Ink,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var row = new Grid { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(details);
                Grid.SetColumn(cancel, 1);
                row.Children.Add(cancel);
                var choices = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Visibility = Visibility.Collapsed
                };
                Button ChoiceButton(string label)
                {
                    return new Button
                    {
                        Content = label, MinHeight = 34, Padding = new Thickness(10, 0, 10, 0),
                        CornerRadius = new CornerRadius(9), Background = EditorField,
                        BorderBrush = EditorStroke, BorderThickness = new Thickness(1), Foreground = Ink
                    };
                }
                var skipNext = ChoiceButton("仅取消下次");
                var stopFuture = ChoiceButton("停止以后自动转入");
                var returnButton = ChoiceButton("返回");
                choices.Children.Add(skipNext);
                choices.Children.Add(stopFuture);
                choices.Children.Add(returnButton);
                void SetChoiceButtonsEnabled(bool enabled)
                {
                    skipNext.IsEnabled = enabled;
                    stopFuture.IsEnabled = enabled;
                    returnButton.IsEnabled = enabled;
                }
                var cardContent = new StackPanel { Spacing = 10 };
                cardContent.Children.Add(row);
                cardContent.Children.Add(choices);
                async Task ExecuteCancelAsync(string cancelMode)
                {
                    SetChoiceButtonsEnabled(false);
                    status.Text = "正在取消…";
                    try
                    {
                        using var result = await PluginConfigCommandAsync("UiPluginConfigCancel", pluginId,
                            new { occurrence_key = occurrenceKey, cancel_mode = cancelMode });
                        using var latest = await PluginConfigCommandAsync("UiPluginConfigModel", pluginId);
                        Populate(latest.RootElement);
                        status.Text = cancelMode == "future" ? "已停止今后的自动转入，已有待办会保留。" : "已取消本次转入，日期已顺延。";
                    }
                    catch (Exception ex)
                    {
                        status.Text = "取消失败：" + ex.Message;
                        cancel.IsEnabled = true;
                        SetChoiceButtonsEnabled(true);
                    }
                }
                skipNext.Click += async (_, _) => await ExecuteCancelAsync("once");
                stopFuture.Click += async (_, _) => await ExecuteCancelAsync("future");
                returnButton.Click += (_, _) =>
                {
                    choices.Visibility = Visibility.Collapsed;
                    cancel.IsEnabled = true;
                    status.Text = "";
                };
                cancel.Click += async (_, _) =>
                {
                    if (isSeries)
                    {
                        choices.Visibility = Visibility.Visible;
                        cancel.IsEnabled = false;
                        status.Text = "选择取消下次转入，或停止今后的自动转入；已有待办会保留。";
                        return;
                    }
                    cancel.IsEnabled = false;
                    await ExecuteCancelAsync("once");
                };
                var surface = new Border
                {
                    Background = EditorField,
                    BorderBrush = EditorStroke,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(14),
                    Padding = new Thickness(12, 10, 12, 10),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Child = cardContent
                };
                rows.Children.Add(surface);
            }
        }

        Populate(model);
        return Card(content, 16);
    }

    private Border BuildSsdpScanner(string id, Dictionary<string, Func<object?>> edits)
    {
        var section = new StackPanel { Spacing = 10 };
        section.Children.Add(Text("发现服务器", 17, true));
        section.Children.Add(Text("先填写扫描 IP 和子网掩码，再搜索并选择设备；只接管主机 IP，不锁定端口和路径。", 12, muted: true));
        var status = Text("尚未扫描。", 12, muted: true);
        var choices = EditorControl(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "选择找到的服务器" });
        choices.IsEnabled = false;
        var systems = EditorControl(new ComboBox { Header = "系统筛选",
            HorizontalAlignment = HorizontalAlignment.Stretch });
        systems.Items.Add("全部系统");
        systems.SelectedIndex = 0;
        systems.IsEnabled = false;
        var devices = new List<JsonElement>();
        void ApplySystemFilter()
        {
            var selected = systems.SelectedItem?.ToString() ?? "全部系统";
            choices.Items.Clear();
            foreach (var device in devices.Where(device => selected == "全部系统" ||
                         SsdpSystemName(Value(device, "server")) == selected))
                choices.Items.Add(new ComboBoxItem { Content = Value(device, "ip") + " · " +
                    SsdpSystemName(Value(device, "server")) + " · " + Value(device, "server"), Tag = device });
            choices.IsEnabled = choices.Items.Count > 0;
            status.Text = devices.Count == 0 ? "未发现设备，请检查扫描范围。" :
                "显示 " + choices.Items.Count + " / " + devices.Count + " 台设备。";
        }
        systems.SelectionChanged += (_, _) => ApplySystemFilter();
        var indicator = new Border
        {
            Width = 56, Height = 6, Background = PrimaryFill,
            CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left
        };
        var progress = new Border
        {
            Height = 6, Background = EditorField, CornerRadius = new CornerRadius(3),
            Child = indicator, Visibility = Visibility.Collapsed
        };
        var offset = new Microsoft.UI.Xaml.Media.TranslateTransform();
        indicator.RenderTransform = offset;
        double position = 0;
        var animation = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        animation.Tick += (_, _) =>
        {
            var travel = Math.Max(0, progress.ActualWidth - indicator.Width);
            position = (position + 0.025) % 2;
            offset.X = travel * (1 - Math.Abs(position - 1));
        };
        progress.Unloaded += (_, _) => animation.Stop();
        var search = new Button { Content = "搜索设备" };
        search.Click += async (_, _) =>
        {
            search.IsEnabled = false;
            systems.IsEnabled = false;
            position = offset.X = 0;
            progress.Visibility = Visibility.Visible;
            animation.Start();
            try { await SearchSsdpDevicesAsync(id, edits, systems, devices, ApplySystemFilter, status); }
            finally
            {
                animation.Stop();
                progress.Visibility = Visibility.Collapsed;
                systems.IsEnabled = devices.Count > 0;
                search.IsEnabled = true;
            }
        };
        section.Children.Add(search);
        section.Children.Add(progress);
        section.Children.Add(systems);
        section.Children.Add(choices);
        section.Children.Add(status);
        edits["selected_usn"] = () => (choices.SelectedItem as ComboBoxItem)?.Tag is JsonElement device
            ? Value(device, "usn") : null;
        edits["selected_server"] = () => (choices.SelectedItem as ComboBoxItem)?.Tag is JsonElement device
            ? Value(device, "server") : null;
        edits["last_ip"] = () => (choices.SelectedItem as ComboBoxItem)?.Tag is JsonElement device
            ? Value(device, "ip") : null;
        return Card(section, 18);
    }

    private static string SsdpSystemName(string server)
    {
        if (server.Contains("istoreos", StringComparison.OrdinalIgnoreCase)) return "iStoreOS";
        if (server.Contains("nanopi-r2s", StringComparison.OrdinalIgnoreCase)) return "NanoPi R2S";
        if (server.StartsWith("microsoft-windows", StringComparison.OrdinalIgnoreCase)) return "Windows UPnP";
        if (server.StartsWith("go upnp", StringComparison.OrdinalIgnoreCase)) return "Go UPnP";
        var system = server.Contains('|') ? server[(server.IndexOf('|') + 1)..].Trim() : server.Trim();
        var slash = system.IndexOf('/');
        return slash > 0 ? system[..slash] : system == "" ? "未知系统" : system;
    }

    private async Task SearchSsdpDevicesAsync(string id, Dictionary<string, Func<object?>> edits,
        ComboBox systems, List<JsonElement> devices, Action applyFilter, TextBlock status)
    {
        try
        {
            var ip = edits.TryGetValue("scan_ip", out var readIp) ? readIp()?.ToString() ?? "" : "";
            var mask = edits.TryGetValue("subnet_mask", out var readMask) ? readMask()?.ToString() ?? "" : "";
            var wait = edits.TryGetValue("scan_wait_ms", out var readWait) ? readWait()?.ToString() ?? "1500" : "1500";
            if (ip == "") throw new ArgumentException("请先填写扫描 IP。");
            var currentPath = Path.Combine(pluginDataRoot, "Plugins", id, "current.json");
            using var current = ReadJson(currentPath) ?? throw new InvalidDataException("插件未安装。");
            var version = Value(current.RootElement, "version");
            var versionRoot = Path.Combine(pluginDataRoot, "Plugins", id, "versions", version);
            using var manifest = ReadJson(Path.Combine(versionRoot, "plugin.json"))
                ?? throw new InvalidDataException("插件清单无效。");
            var entry = Path.GetFullPath(Path.Combine(versionRoot, Value(manifest.RootElement, "entry")));
            if (!entry.StartsWith(Path.GetFullPath(versionRoot) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("插件入口不在安装目录内。");
            status.Text = "正在扫描，请稍候…";
            var start = new ProcessStartInfo(entry)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                ArgumentList = { "--scan-child" }
            };
            using var process = Process.Start(start) ?? throw new IOException("无法启动设备扫描。");
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new {
                scan_ip = ip, subnet_mask = mask, scan_wait_ms = wait }));
            process.StandardInput.Close();
            var found = new List<JsonElement>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            string? line;
            try
            {
                while ((line = await process.StandardOutput.ReadLineAsync(timeout.Token)) is not null)
                {
                    using var message = JsonDocument.Parse(line.TrimStart('\uFEFF'));
                    if (Value(message.RootElement, "type") != "result") continue;
                    if (Value(message.RootElement, "ok") != "True")
                        throw new InvalidOperationException(Value(message.RootElement, "error", "扫描失败。"));
                    found.AddRange(Items(message.RootElement, "devices").Select(value => value.Clone()));
                }
                await process.WaitForExitAsync(timeout.Token);
            }
            finally { if (!process.HasExited) process.Kill(); }
            devices.Clear();
            devices.AddRange(found);
            systems.Items.Clear();
            systems.Items.Add("全部系统");
            foreach (var name in devices.Select(device => SsdpSystemName(Value(device, "server")))
                         .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name))
                systems.Items.Add(name);
            systems.IsEnabled = devices.Count > 0;
            systems.SelectedIndex = 0;
            applyFilter();
        }
        catch (Exception ex) { status.Text = "搜索失败：" + ex.Message; }
    }
}
