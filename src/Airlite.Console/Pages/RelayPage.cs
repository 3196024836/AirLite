using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AirLite.Gui.Pages;

/// <summary>
/// 反代页：只放反代自己的事。状态与地址（总开关在首页，这里只看状态）、访问 key（多把、各有统计和详情）、
/// 额度限制与定时刷新、外网访问（本机 / Tailscale / 自有域名或公网 IP / Cloudflare 隧道）。
/// key 明文只在生成那一刻显示一次，之后都是打码；任何外网方式都必须带 key。
/// </summary>
internal sealed class RelayPage : UserControl, IPage
{
    /// <summary>访问方式：(取值, 显示名)。</summary>
    private static readonly (string Mode, string Title)[] Modes =
    [
        ("local", "只许本机（默认）"), ("tailscale", "Tailscale 内网"), ("domain", "自有域名或公网 IP"), ("cloudflare", "Cloudflare 隧道"),
    ];

    private readonly StackPanel page = new(); // 页面
    private readonly StackPanel statusBody = new(); // 状态卡内容
    private readonly StackPanel keysBody = new(); // key 卡内容
    private readonly StackPanel quotaBody = new(); // 额度与定时卡内容
    private readonly StackPanel accessBody = new(); // 外网访问卡内容
    private readonly TextBox txtKeyName = new(); // 新 key 的名字
    private readonly TextBox txtStop5h = new(); // 5 小时停用线
    private readonly TextBox txtStop7d = new(); // 7 天停用线
    private readonly CheckBox chkSchedule = new() { Content = "定时刷新额度" }; // 定时刷新开关
    private readonly TextBox txtAnchor = new(); // 起点时刻
    private readonly TextBox txtHours = new(); // 间隔小时
    private readonly TextBlock scheduleState = Ui.Text("", 12, Tone.Muted); // 定时状态
    private readonly ComboBox cmbAccess = new(); // 访问方式
    private readonly TextBox txtDomain = new(); // 域名或公网 IP
    private readonly TextBox txtBaseUrl = new(); // 自定义地址
    private readonly TextBlock guide = Ui.Text("", 13, Tone.Muted); // 方式指引
    private readonly CloudflaredPanel cloudflared = new(); // Cloudflare 隧道一键面板
    private readonly TextBlock checkResult = Ui.Text("", 13, Tone.Muted); // 检测结果
    private readonly TwiceGate deleteGate; // 删除确认
    private Button? deleteButton; // 当前详情页里的删除按钮
    private JsonObject keyData = []; // 最近一次 relay.keys 的结果
    private string? detailId; // 正在看详情的 key 编号；null = 看列表
    private (string Name, string Plain)? fresh; // 刚生成的 key 明文（只在内存，只显示这一次）
    private bool loading; // 正在载入（避免快照刷新打断输入）

    /// <summary>建页面。</summary>
    public RelayPage()
    {
        deleteGate = new TwiceGate(text => { if (deleteButton is not null) { deleteButton.Content = text ?? "删除这把 key"; } });

        page.Children.Add(Blocks.Card(statusBody, "cardRelayStatus", "反代状态"));
        page.Children.Add(Blocks.Card(authorization, "cardAuthorization", "账号授权"));
        StackPanel advanced = new();
        advanced.Children.Add(Blocks.Card(keysBody, "cardRelayKeys", "访问 key"));
        advanced.Children.Add(Blocks.Card(quotaBody, "cardRelayQuota", "额度与定时刷新"));
        advanced.Children.Add(Blocks.Card(accessBody, "cardRelayAccess", "外网访问"));
        page.Children.Add(new Expander { Header = "高级设置 · 访问密钥、额度与外网访问", Content = advanced }
            .Paint(Control.ForegroundProperty, "InkBrush"));
        Content = Blocks.Page(page);
        Ui.Ids(txtKeyName, "txtKeyName", "新 key 的名字");
        Field.SetHint(txtKeyName, "给这把 key 起个名字，如：笔记本 Claude Code");
        Ui.Ids(txtStop5h, "txtDefaultStop5h", "默认5小时阈值");
        Ui.Ids(txtStop7d, "txtDefaultStop7d", "默认7天阈值");
        Ui.Ids(chkSchedule, "chkScheduleEnabled", "定时刷新额度");
        Ui.Ids(txtAnchor, "txtScheduleAnchor", "起点时刻");
        Ui.Ids(txtHours, "txtScheduleHours", "间隔小时");
        Ui.Ids(cmbAccess, "cmbRelayAccess", "外网访问方式");
        Ui.Ids(txtDomain, "txtRelayDomain", "域名或公网 IP");
        Ui.Ids(txtBaseUrl, "txtRelayBaseUrl", "自定义地址");
        Field.SetHint(txtDomain, "域名或公网 IP，如 relay.example.com");
        Field.SetHint(txtBaseUrl, "自定义地址（可空），如 https://relay.example.com");
        foreach ((string _, string title) in Modes)
        {
            cmbAccess.Items.Add(title);
        }

        cmbAccess.SelectionChanged += (_, _) =>
        {
            if (!loading)
            {
                ShowGuide(Modes[Math.Max(0, cmbAccess.SelectedIndex)].Mode);
            }
        };
        RenderQuota();
        RenderAccess();
    }

    /// <summary>切到本页：回到列表、清掉明文，重新读。</summary>
    public async void OnShown()
    {
        fresh = null;
        detailId = null;
        await LoadAsync();
        Blocks.Stagger(page, 1);
    }

    /// <summary>快照变了：只刷新状态卡（不动正在输入的表单）。</summary>
    /// <param name="snapshot">最新快照。</param>
    public void OnSnapshot(Snapshot snapshot)
    {
        RenderStatus(snapshot.Relay);
        authorization.Children.Clear();
        authorization.Children.Add(Blocks.Head("账号授权", $"已授权 {snapshot.AuthorizedCount} 个 · 暂停的账号不参与转发"));
        foreach (JsonObject config in snapshot.Configs.Where(a => !Snapshot.IsDiscarded(a)))
        {
            string id = config.S("id");
            JsonObject? verdict = snapshot.Relay.O("ready").Arr("accounts").FirstOrDefault(a => a.S("id") == id);
            string auth = Snapshot.Authorization(verdict);
            bool usable = auth == "已授权" && snapshot.Relay.B("enabled") && snapshot.Relay.B("running")
                && verdict.B("enabled") && ReadyLogic.LightOf(verdict) == ReadyLogic.Green;
            string state = !snapshot.Relay.B("enabled") ? "反代已关闭" : usable ? "可用" : auth != "已授权" ? "待授权" : !verdict.B("enabled") ? "已暂停" : "等待线路";
            DockPanel row = new() { MinHeight = 58 };
            Button manage = Ui.Button(auth == "已授权" ? "查看详情" : auth == "未登录" ? "前往登录" : "前往授权",
                "manageRelay_" + id, (_, _) => MainWindow.Current.OpenAccount(id), "GhostButton");
            DockPanel.SetDock(manage, Dock.Right);
            row.Children.Add(manage);
            foreach (string label in new[] { state, auth })
            {
                TextBlock value = Ui.Text(label, 13, label == "可用" || label == "已授权" ? Tone.Ok : Tone.Muted);
                value.Width = 145;
                value.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(value, Dock.Right);
                row.Children.Add(value);
            }
            row.Children.Add(Kit.Avatar(config.S("name"), config.S("color"), 32));
            TextBlock name = Ui.Text(config.S("name"), 14, null, true);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.ToolTip = name.Text;
            name.VerticalAlignment = VerticalAlignment.Center;
            name.Margin = new Thickness(12, 0, 8, 0);
            row.Children.Add(name);
            authorization.Children.Add(row);
        }
    }

    private readonly StackPanel authorization = new();

    /// <summary>读 key 列表、设置、定时状态并重画。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadAsync()
    {
        loading = true;
        JsonNode? keys = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.keys" }); // key 列表
        JsonNode? settings = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "settings.get" }); // 设置
        JsonNode? relay = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.status" }); // 状态
        if (keys is JsonObject keyObject)
        {
            keyData = keyObject;
        }

        if (settings is not null)
        {
            txtStop5h.Text = settings.S("defaultStop5h");
            txtStop7d.Text = settings.S("defaultStop7d");
            chkSchedule.IsChecked = settings.B("scheduleEnabled");
            txtAnchor.Text = settings.S("scheduleAnchor");
            txtHours.Text = settings.S("scheduleHours");
        }

        JsonObject? options = keyData.O("options"); // 外网选项
        cmbAccess.SelectedIndex = Math.Max(0, Array.FindIndex(Modes, m => m.Mode == options.S("access")));
        txtDomain.Text = options.S("domain");
        txtBaseUrl.Text = options.S("baseUrl");
        loading = false;
        ShowGuide(Modes[cmbAccess.SelectedIndex].Mode);
        RenderStatus(MainWindow.Current.Latest?.Relay);
        RenderKeys();
        RenderSchedule(relay.O("schedule"));
    }

    /// <summary>画状态卡：运行状态、地址、访问方式、被拒请求数。</summary>
    /// <param name="relay">relay.status；可空。</param>
    private void RenderStatus(JsonObject? relay)
    {
        statusBody.Children.Clear();
        bool running = relay.B("running"); // 在跑
        bool enabled = relay.B("enabled"); // 总开关
        (string text, Tone tone) = !relay.B("configured") ? ("未就绪", Tone.Warn) : running ? ("运行中", Tone.Ok) : enabled ? (MainWindow.Current.Latest?.AuthorizedCount == 0 ? "待授权 · 未监听" : "等待账号线路", Tone.Warn) : ("已关", Tone.Idle); // 状态
        string address = relay.S("address").Length > 0 ? relay.S("address") : keyData.S("address");
        Button copy = Kit.Button("", "复制地址", "btnCopyAddress", async (_, _) =>
        {
            if (await SecretClipboard.CopyAsync(address))
            {
                MainWindow.Current.Info("地址已复制。");
            }
        }); // 复制地址
        statusBody.Children.Add(Blocks.Head("本机反代", "", Ui.Button("前往首页管理开关 →", "relayHome", (_, _) => MainWindow.Current.Navigate("env"), "GhostButton")));
        DockPanel addressRow = new(); // 地址行
        copy.IsEnabled = address.Length > 0;
        DockPanel.SetDock(copy, Dock.Right);
        addressRow.Children.Add(copy);
        FrameworkElement addressText = Blocks.Mono(address.Length > 0 ? address : "尚未获取地址"); // 地址字（和按钮垂直居中）
        addressText.VerticalAlignment = VerticalAlignment.Center;
        addressRow.Children.Add(addressText);
        statusBody.Children.Add(Blocks.Field("地址", addressRow));
        string accessTitle = Modes.FirstOrDefault(m => m.Mode == relay.S("access")).Title ?? Modes[0].Title; // 访问方式
        statusBody.Children.Add(Blocks.Field("访问方式", Ui.Text(accessTitle, 13)));
        statusBody.Children.Add(Blocks.Field("服务状态", Kit.Pill(text, tone)));
        if (relay.S("error").Length > 0)
        {
            statusBody.Children.Add(Blocks.Field("最近错误", Ui.Text(relay.S("error"), 13, Tone.Bad)));
        }
    }

    /// <summary>画 key 卡：列表或某一把的详情。</summary>
    private void RenderKeys()
    {
        keysBody.Children.Clear();
        List<JsonObject> keys = keyData.Arr("keys"); // key 列表
        JsonObject? detail = detailId is null ? null : keys.FirstOrDefault(k => k.S("id") == detailId); // 详情
        if (detail is not null)
        {
            RenderDetail(detail);
            return;
        }

        detailId = null;
        Button create = Kit.Button("", "生成 key", "btnKeyCreate", async (_, _) => await CreateKeyAsync(), "PrimaryButton"); // 生成
        keysBody.Children.Add(Blocks.Head("访问 key", "客户端用它连反代。可以建好几把，每把单独统计、单独停用。", create));
        keysBody.Children.Add(txtKeyName);
        txtKeyName.Margin = new Thickness(0, 0, 0, 16);
        if (fresh is { } shown)
        {
            keysBody.Children.Add(FreshPanel(shown.Name, shown.Plain));
        }

        if (keys.Count == 0)
        {
            keysBody.Children.Add(Ui.Text("还没有 key。生成一把，客户端才连得上（本机也要带 key）。", 13, Tone.Muted));
            return;
        }

        foreach (JsonObject key in keys)
        {
            keysBody.Children.Add(KeyRow(key));
        }
    }

    /// <summary>刚生成的 key：明文只显示这一次，带复制按钮。</summary>
    /// <param name="name">名字。</param>
    /// <param name="plain">明文。</param>
    /// <returns>面板。</returns>
    private UIElement FreshPanel(string name, string plain)
    {
        StackPanel panel = new() { Margin = new Thickness(0, 0, 0, 16) }; // 面板
        panel.Children.Add(Ui.Text($"“{name}”已生成。这是唯一一次能看到完整 key，请现在复制保存；关掉后只能看到打码。", 13, Tone.Warn));
        TextBox box = new() { Text = plain, IsReadOnly = true, Margin = new Thickness(0, 8, 0, 8) }; // 明文框
        Ui.Ids(box, "txtFreshKey", "新生成的 key");
        panel.Children.Add(box);
        StackPanel buttons = new() { Orientation = Orientation.Horizontal }; // 按钮行
        Button copy = Kit.Button("", "复制", "btnCopyFreshKey", async (_, _) =>
        {
            if (await SecretClipboard.CopyAsync(plain))
            {
                MainWindow.Current.Info("key 已复制（约 30 秒后自动清掉剪贴板）。");
            }
        }); // 复制
        copy.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(copy);
        buttons.Children.Add(Ui.Button("我已保存，隐藏", "btnHideFreshKey", (_, _) =>
        {
            fresh = null;
            RenderKeys();
        }));
        panel.Children.Add(buttons);
        return panel;
    }

    /// <summary>列表里的一行 key。</summary>
    /// <param name="key">key 记录。</param>
    /// <returns>一行。</returns>
    private UIElement KeyRow(JsonObject key)
    {
        string id = key.S("id"); // 编号
        bool disabled = key.B("disabled"); // 是否停用
        DockPanel row = new(); // 一行
        Button open = Ui.Button("详情", "btnKeyDetail_" + id, (_, _) =>
        {
            detailId = id;
            RenderKeys();
        });
        DockPanel.SetDock(open, Dock.Right);
        row.Children.Add(open);
        Border pill = Kit.Pill(disabled ? "已停用" : "可用", disabled ? Tone.Idle : Tone.Ok); // 状态
        pill.Margin = new Thickness(0, 0, 16, 0);
        DockPanel.SetDock(pill, Dock.Right);
        row.Children.Add(pill);
        StackPanel words = new(); // 文字
        words.Children.Add(Ui.Text(key.S("name"), 14, null, true));
        words.Children.Add(Blocks.Mono($"{key.S("masked")}  ·  {key["requests"]?.GetValue<long>() ?? 0} 次请求  ·  最近 {LastUsed(key)}"));
        row.Children.Add(words);
        Border line = new() { Child = row, Padding = new Thickness(0, 12, 0, 12), BorderThickness = new Thickness(0, 0, 0, 1) }; // 带分隔线的行
        line.Paint(Border.BorderBrushProperty, "LineBrush");
        Ui.Ids(line, "key_" + id, key.S("name"));
        return line;
    }

    /// <summary>画一把 key 的详情：统计、改名、停用/启用、删除。</summary>
    /// <param name="key">key 记录。</param>
    private void RenderDetail(JsonObject key)
    {
        string id = key.S("id"); // 编号
        bool disabled = key.B("disabled"); // 是否停用
        Button back = Kit.Button("", "返回", "btnKeyBack", (_, _) =>
        {
            detailId = null;
            RenderKeys();
        }); // 返回
        keysBody.Children.Add(Blocks.Head(key.S("name"), "这把 key 的详情。明文已不可见，丢了只能删掉重建。", back));
        keysBody.Children.Add(Blocks.Field("key", Blocks.Mono(key.S("masked"))));
        keysBody.Children.Add(Blocks.Field("状态", Ui.Text(disabled ? "已停用：带它的请求会被拒绝" : "可用", 13, disabled ? Tone.Muted : Tone.Ok)));
        keysBody.Children.Add(Blocks.Field("创建", Ui.Text(Ui.ShortTime(key.S("createdAt")), 13)));
        keysBody.Children.Add(Blocks.Field("请求总数", Ui.Text((key["requests"]?.GetValue<long>() ?? 0).ToString(CultureInfo.InvariantCulture), 13)));
        keysBody.Children.Add(Blocks.Field("其中外网", Ui.Text((key["externalRequests"]?.GetValue<long>() ?? 0).ToString(CultureInfo.InvariantCulture), 13)));
        keysBody.Children.Add(Blocks.Field("最近使用", Ui.Text(LastUsed(key) + (key.B("lastExternal") ? "（外网）" : ""), 13)));
        TextBox rename = new() { Text = key.S("name"), Margin = new Thickness(0, 8, 0, 16) }; // 改名框
        Ui.Ids(rename, "txtKeyRename", "key 名字");
        keysBody.Children.Add(rename);
        StackPanel buttons = new() { Orientation = Orientation.Horizontal }; // 按钮行
        Button save = Ui.Button("保存名字", "btnKeyRename", async (_, _) =>
        {
            if (await CallKeysAsync(new JsonObject { ["cmd"] = "relay.keyRename", ["id"] = id, ["name"] = rename.Text }))
            {
                MainWindow.Current.Info("名字已保存。");
            }
        }); // 改名
        Button toggle = Ui.Button(disabled ? "启用" : "停用", "btnKeyToggle", async (_, _) =>
            await CallKeysAsync(new JsonObject { ["cmd"] = "relay.keySetDisabled", ["id"] = id, ["disabled"] = !disabled })); // 停用/启用
        deleteButton = Ui.Button("删除这把 key", "btnKeyDelete", async (_, _) =>
        {
            if (deleteGate.Confirm(id, "再点一次删除（5 秒内）") && await CallKeysAsync(new JsonObject { ["cmd"] = "relay.keyDelete", ["id"] = id }))
            {
                detailId = null;
                RenderKeys();
                MainWindow.Current.Info("key 已删除。");
            }
        }, "DangerButton"); // 删除
        foreach (Button button in new[] { save, toggle, deleteButton })
        {
            button.Margin = new Thickness(0, 0, 8, 0);
            buttons.Children.Add(button);
        }

        keysBody.Children.Add(buttons);
    }

    /// <summary>调一个会返回新 key 列表的命令，成功就刷新列表。</summary>
    /// <param name="request">请求。</param>
    /// <returns>成功返回 true。</returns>
    private async Task<bool> CallKeysAsync(JsonObject request)
    {
        if (await MainWindow.Current.CallAsync(request) is not JsonObject data)
        {
            return false;
        }

        keyData = data;
        RenderKeys();
        return true;
    }

    /// <summary>生成一把 key：明文进内存、只显示这一次。</summary>
    /// <returns>异步任务。</returns>
    private async Task CreateKeyAsync()
    {
        string name = txtKeyName.Text.Trim(); // 名字
        if (name.Length == 0)
        {
            MainWindow.Current.ReportError("先给这把 key 起个名字。");
            return;
        }

        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.keyCreate", ["name"] = name }); // 响应
        if (data is null)
        {
            return;
        }

        fresh = (data.O("key").S("name"), data.S("plain"));
        txtKeyName.Clear();
        keyData = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.keys" }) as JsonObject ?? keyData;
        RenderKeys();
    }

    /// <summary>最近使用的显示文字。</summary>
    /// <param name="key">key 记录。</param>
    /// <returns>文字。</returns>
    private static string LastUsed(JsonObject key) => key.S("lastUsedAt").Length == 0 ? "没用过" : Ui.ShortTime(key.S("lastUsedAt"));

    /// <summary>画额度限制与定时刷新（控件只建一次，载入时填值）。</summary>
    private void RenderQuota()
    {
        quotaBody.Children.Add(Blocks.Head("额度限制与定时刷新", "新账号默认的停用线，和定时刷新额度的节奏。"));
        quotaBody.Children.Add(Blocks.Field("5 小时用到（%）", txtStop5h));
        quotaBody.Children.Add(Blocks.Field("7 天用到（%）", txtStop7d));
        quotaBody.Children.Add(Ui.Button("保存停用线", "btnSaveQuota", async (_, _) => await SaveQuotaAsync()));
        Border divider = new() { Height = 1, Margin = new Thickness(0, 16, 0, 16) }; // 分隔线
        divider.Paint(Border.BackgroundProperty, "LineBrush");
        quotaBody.Children.Add(divider);
        chkSchedule.Margin = new Thickness(0, 0, 0, 12);
        quotaBody.Children.Add(chkSchedule);
        quotaBody.Children.Add(Blocks.Field("起点（HH:mm）", txtAnchor));
        quotaBody.Children.Add(Blocks.Field("间隔（小时）", txtHours));
        scheduleState.Margin = new Thickness(0, 0, 0, 12);
        quotaBody.Children.Add(scheduleState);
        quotaBody.Children.Add(Ui.Button("保存定时刷新", "btnSaveSchedule", async (_, _) => await SaveScheduleAsync()));
    }

    /// <summary>画定时状态文字。</summary>
    /// <param name="schedule">relay.status 的 schedule。</param>
    private void RenderSchedule(JsonObject? schedule)
    {
        if (schedule is null)
        {
            return;
        }

        string next = schedule.S("nextAt").Length > 0 ? "下次 " + Ui.ShortTime(schedule.S("nextAt")) : "未开启"; // 下次
        string last = schedule.S("lastAt").Length == 0
            ? "还没跑过"
            : $"上次 {Ui.ShortTime(schedule.S("lastAt"))}，{(schedule.B("skipped") ? "已跳过" : schedule.B("ok") ? "成功" : "失败")}"
                + (schedule.S("detail").Length > 0 ? "：" + schedule.S("detail") : ""); // 最近一次
        scheduleState.Text = $"{next}；{last}";
    }

    /// <summary>保存停用线。</summary>
    /// <returns>异步任务。</returns>
    private async Task SaveQuotaAsync()
    {
        if (!int.TryParse(txtStop5h.Text.Trim(), CultureInfo.InvariantCulture, out int stop5h) || !int.TryParse(txtStop7d.Text.Trim(), CultureInfo.InvariantCulture, out int stop7d)
            || stop5h is < 1 or > 100 || stop7d is < 1 or > 100)
        {
            MainWindow.Current.ReportError("停用线要填 1 到 100 的整数。");
            return;
        }

        await SetAsync(new JsonObject { ["defaultStop5h"] = stop5h, ["defaultStop7d"] = stop7d }, "默认停用线已保存。");
    }

    /// <summary>保存定时刷新。</summary>
    /// <returns>异步任务。</returns>
    private async Task SaveScheduleAsync()
    {
        string anchor = txtAnchor.Text.Trim(); // 起点
        if (!TimeSpan.TryParseExact(anchor, @"hh\:mm", CultureInfo.InvariantCulture, out _)
            || !int.TryParse(txtHours.Text.Trim(), CultureInfo.InvariantCulture, out int hours) || hours is < 1 or > 24)
        {
            MainWindow.Current.ReportError("起点要写成 HH:mm（如 08:00），间隔要填 1 到 24 的整数。");
            return;
        }

        if (await SetAsync(new JsonObject { ["scheduleEnabled"] = chkSchedule.IsChecked == true, ["scheduleAnchor"] = anchor, ["scheduleHours"] = hours }, "定时刷新设置已保存。"))
        {
            RenderSchedule((await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.status" })).O("schedule"));
        }
    }

    /// <summary>提交一组设置。</summary>
    /// <param name="changes">要改的字段。</param>
    /// <param name="done">成功提示。</param>
    /// <returns>成功返回 true。</returns>
    private static async Task<bool> SetAsync(JsonObject changes, string done)
    {
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "settings.set", ["changes"] = changes }) is null)
        {
            return false;
        }

        MainWindow.Current.Info(done);
        return true;
    }

    /// <summary>画外网访问卡（控件只建一次）。</summary>
    private void RenderAccess()
    {
        accessBody.Children.Add(Blocks.Head("外网访问", "默认只许本机。开了外网方式后，所有请求（包括本机）都必须带 key。"));
        accessBody.Children.Add(Blocks.Field("方式", cmbAccess));
        accessBody.Children.Add(Blocks.Field("域名或 IP", txtDomain));
        accessBody.Children.Add(Blocks.Field("自定义地址", txtBaseUrl));
        guide.Margin = new Thickness(0, 0, 0, 16);
        accessBody.Children.Add(guide);
        accessBody.Children.Add(cloudflared);
        StackPanel buttons = new() { Orientation = Orientation.Horizontal }; // 按钮行
        Button save = Ui.Button("保存", "btnSaveAccess", async (_, _) => await SaveAccessAsync()); // 保存
        Button detect = Ui.Button("检测", "btnDetectAccess", async (_, _) => await DetectAsync()); // 检测
        save.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(save);
        buttons.Children.Add(detect);
        accessBody.Children.Add(buttons);
        checkResult.Margin = new Thickness(0, 16, 0, 0);
        accessBody.Children.Add(checkResult);
    }

    /// <summary>显示某种方式的指引（来自 Guard）。</summary>
    /// <param name="mode">方式。</param>
    private void ShowGuide(string mode)
    {
        guide.Text = mode == keyData.O("options").S("access") && keyData.S("guide").Length > 0 ? keyData.S("guide") : mode switch
        {
            "tailscale" => "两台设备都装 Tailscale 并登录同一个账号，别的设备用 Tailscale 地址连。AirLite 不替你安装，只检测。",
            "domain" => "把域名解析到本机、路由器转发反代端口，Windows 防火墙放行该端口。保存后点「检测」测连通。",
            "cloudflare" => "先保存并确认外网访问，再点「启动隧道」。AirLite 会下载 cloudflared（校验 SHA-256）并启动；地址每次启动都会变，复制后填进「自定义地址」。",
            _ => "只有这台电脑上的程序能用。要给别的设备用，选一种外网方式；任何外网方式都必须带 key。",
        };
        txtDomain.IsEnabled = mode == "domain";
        txtBaseUrl.IsEnabled = mode != "local";
        cloudflared.Show(mode == "cloudflare");
    }

    /// <summary>保存外网访问选项。</summary>
    /// <returns>异步任务。</returns>
    private async Task SaveAccessAsync()
    {
        string mode = Modes[Math.Max(0, cmbAccess.SelectedIndex)].Mode; // 方式
        if (mode != "local" && MessageBox.Show("允许其他设备访问本机反代？请只在可信网络中使用。停止防护或反代时会自动恢复为仅本机。", "确认外网访问",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
        {
            return;
        }

        if (await CallKeysAsync(new JsonObject
        {
            ["cmd"] = "relay.optionsSet", ["access"] = mode,
            ["baseUrl"] = mode == "local" ? "" : txtBaseUrl.Text.Trim(), ["domain"] = mode == "domain" ? txtDomain.Text.Trim() : "",
        }))
        {
            ShowGuide(mode);
            RenderStatus(await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.status" }) as JsonObject);
            MainWindow.Current.Info("外网访问方式已保存。");
        }
    }

    /// <summary>按当前方式检测：Tailscale 看是否装了和在线；其余测地址能不能连到反代。</summary>
    /// <returns>异步任务。</returns>
    private async Task DetectAsync()
    {
        string mode = Modes[Math.Max(0, cmbAccess.SelectedIndex)].Mode; // 方式
        if (mode == "local")
        {
            checkResult.Text = "只许本机：不需要检测。";
            return;
        }

        if (mode == "tailscale")
        {
            JsonNode? ts = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.detectTailscale" }); // 检测结果
            checkResult.Text = ts is null ? "" : !ts.B("installed") ? "没检测到 Tailscale。请先自己安装并登录。"
                : ts.B("online") ? $"Tailscale 在线，本机地址 {ts.S("address")}。" : "装了 Tailscale，但没有连上（没登录或没开）。";
            return;
        }

        string url = keyData.S("address"); // 要测的地址
        if (mode == "domain" && txtBaseUrl.Text.Trim().Length == 0 && txtDomain.Text.Trim().Length == 0)
        {
            checkResult.Text = "先填域名或 IP，保存后再检测。";
            return;
        }

        if (url.Length == 0 || url.Contains("127.0.0.1"))
        {
            checkResult.Text = "先保存外网访问方式和地址，再检测。";
            return;
        }

        checkResult.Text = "检测中…";
        JsonNode? result = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.checkReachable", ["url"] = url }); // 连通结果
        checkResult.Text = result is null ? "" : result.S("message");
    }
}
