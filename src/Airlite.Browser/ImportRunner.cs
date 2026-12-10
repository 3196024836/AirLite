// ImportRunner.cs — 导入模式（05 §6.3）：离线打开工作区资料，写入 Cookie、读回 Cookie 和各站点存储摘要，交给 Guard 核对。
// 不联网：所有请求都在这里拦下；探测页 /__airlite_probe__ 由本进程直接返回空白页。

using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Airlite.Browser;

/// <summary>导入模式窗口（屏幕外、不进任务栏）。</summary>
internal sealed class ImportRunner : Form
{
    public const string ProbePath = "/__airlite_probe__"; // 探测页路径（和导出脚本一致）

    /// <summary>存储摘要脚本：本地存储按键排序，IndexedDB 按库名、表名排序，逐条 [键, 值]。必须和导出脚本里的一字不差。</summary>
    public const string ProbeScript = "(async()=>{const ls=[];for(let i=0;i<localStorage.length;i++){const k=localStorage.key(i);ls.push([k,localStorage.getItem(k)]);}"
        + "ls.sort((a,b)=>a[0]<b[0]?-1:a[0]>b[0]?1:0);const out=[];const names=(await indexedDB.databases()).map(d=>d.name).sort();"
        + "for(const name of names){const db=await new Promise((res,rej)=>{const r=indexedDB.open(name);r.onsuccess=()=>res(r.result);r.onerror=()=>rej(r.error);});"
        + "const stores=[...db.objectStoreNames].sort();const sv=[];for(const s of stores){const rows=await new Promise((res,rej)=>{"
        + "const c=db.transaction(s,'readonly').objectStore(s).openCursor();const acc=[];c.onsuccess=()=>{const cur=c.result;"
        + "if(cur){acc.push([cur.key,cur.value]);cur.continue();}else{res(acc);}};c.onerror=()=>rej(c.error);});sv.push([s,rows]);}"
        + "db.close();out.push([name,sv]);}return JSON.stringify({ls:ls,idb:out});})()";

    private readonly GuardClient guard; // Guard 客户端
    private readonly WebView2 view = new() { Dock = DockStyle.Fill }; // 浏览器控件

    /// <summary>创建。</summary>
    /// <param name="guard">Guard 客户端。</param>
    public ImportRunner(GuardClient guard)
    {
        this.guard = guard;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        Size = new Size(800, 600);
        Opacity = 0;
        Text = "AirLite 导入";
        Controls.Add(view);
        Shown += async (_, _) => await RunAsync();
    }

    /// <summary>退出码：0 已交结果；1 出错。</summary>
    public int ExitCode { get; private set; } = 1;

    /// <summary>取参数 → 写 Cookie → 读回 → 探测各站点 → 交结果 → 等内核退出。</summary>
    private async Task RunAsync()
    {
        JsonObject result = new() { ["cookies"] = new JsonArray(), ["setFailed"] = 0, ["probes"] = new JsonArray() }; // 结果
        CoreWebView2Environment? environment = null; // 运行环境
        try
        {
            JsonObject response = guard.Call(new JsonObject { ["cmd"] = "browser.importSession" }); // 参数
            if (response["ok"]?.GetValue<bool>() != true)
            {
                throw new InvalidOperationException(response["error"]?.GetValue<string>() ?? "Guard 拒绝了导入请求");
            }

            JsonObject session = response["data"]!.AsObject(); // 参数
            CoreWebView2EnvironmentOptions options = new()
            {
                AdditionalBrowserArguments = "--proxy-server=http://127.0.0.1:9 --proxy-bypass-list=\"<-loopback>\" "
                    + "--host-resolver-rules=\"MAP * ~NOTFOUND\" --disable-quic --no-first-run --disable-background-networking",
            }; // 不联网
            environment = await CoreWebView2Environment.CreateAsync(session["runtimeDir"]?.GetValue<string>(),
                session["userDataDir"]!.GetValue<string>(), options);
            await view.EnsureCoreWebView2Async(environment);
            CoreWebView2 core = view.CoreWebView2; // 内核
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                bool probe = Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out Uri? uri) && uri.AbsolutePath == ProbePath; // 是探测页
                e.Response = probe
                    ? environment.CreateWebResourceResponse(new MemoryStream("<!doctype html><title>probe</title>"u8.ToArray()), 200, "OK", "Content-Type: text/html; charset=utf-8")
                    : environment.CreateWebResourceResponse(null, 403, "Blocked", "");
            };

            if (session["verifyOnly"]?.GetValue<bool>() != true)
            {
                result["setFailed"] = await SetCookiesAsync(core, session["cookies"]!.AsArray());
            }

            result["cookies"] = await GetCookiesAsync(core);
            JsonArray probes = []; // 各站点摘要
            foreach (JsonNode? origin in session["origins"]!.AsArray())
            {
                string url = origin!.GetValue<string>().TrimEnd('/') + ProbePath; // 探测页
                probes.Add(new JsonObject { ["origin"] = origin.GetValue<string>(), ["dump"] = await ProbeAsync(core, url) });
            }

            result["probes"] = probes;
        }
        catch (Exception error)
        {
            result["error"] = error.Message;
        }

        try
        {
            JsonObject sent = guard.Call(new JsonObject { ["cmd"] = "browser.importResult", ["result"] = result }); // 交结果
            ExitCode = sent["ok"]?.GetValue<bool>() == true && result["error"] is null ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("交结果失败：" + error.Message);
        }

        await ShutdownAsync(environment);
        Close();
    }

    /// <summary>批量写 Cookie；整批失败时逐个写，返回失败个数。</summary>
    private static async Task<int> SetCookiesAsync(CoreWebView2 core, JsonArray cookies)
    {
        List<JsonObject> param = cookies.OfType<JsonObject>().Select(ToParam).ToList(); // CookieParam
        try
        {
            await core.CallDevToolsProtocolMethodAsync("Storage.setCookies",
                new JsonObject { ["cookies"] = new JsonArray(param.Select(p => (JsonNode)p.DeepClone()).ToArray()) }.ToJsonString());
            return 0;
        }
        catch (Exception)
        {
            int failed = 0; // 失败数
            foreach (JsonObject one in param)
            {
                try
                {
                    string reply = await core.CallDevToolsProtocolMethodAsync("Network.setCookie", one.ToJsonString()); // 回复
                    failed += JsonNode.Parse(reply)?["success"]?.GetValue<bool>() == false ? 1 : 0;
                }
                catch (Exception)
                {
                    failed++;
                }
            }

            return failed;
        }
    }

    /// <summary>CDP Cookie → CookieParam：带点的域按域 Cookie 写，不带点的按 URL 写（保持 host-only）。</summary>
    private static JsonObject ToParam(JsonObject c)
    {
        string domain = c["domain"]!.GetValue<string>(); // 域
        bool secure = c["secure"]?.GetValue<bool>() == true; // 仅 HTTPS
        JsonObject p = new()
        {
            ["name"] = c["name"]?.DeepClone(),
            ["value"] = c["value"]?.DeepClone(),
            ["path"] = c["path"]?.DeepClone(),
            ["secure"] = secure,
            ["httpOnly"] = c["httpOnly"]?.DeepClone(),
        }; // 参数
        if (domain.StartsWith('.'))
        {
            p["domain"] = domain;
        }
        else
        {
            string scheme = c["sourceScheme"]?.GetValue<string>() == "NonSecure" && !secure ? "http" : "https"; // 协议
            p["url"] = $"{scheme}://{domain}{c["path"]?.GetValue<string>() ?? "/"}";
        }

        if (c["session"]?.GetValue<bool>() != true && c["expires"] is { } expires)
        {
            p["expires"] = expires.DeepClone();
        }

        foreach (string field in new[] { "sameSite", "priority", "sourceScheme", "sourcePort", "partitionKey" })
        {
            if (c[field] is { } value)
            {
                p[field] = value.DeepClone();
            }
        }

        return p;
    }

    /// <summary>读回全部 Cookie（含分区 Cookie）。</summary>
    private static async Task<JsonArray> GetCookiesAsync(CoreWebView2 core)
    {
        string reply; // 回复
        try
        {
            reply = await core.CallDevToolsProtocolMethodAsync("Storage.getCookies", "{}");
        }
        catch (Exception)
        {
            reply = await core.CallDevToolsProtocolMethodAsync("Network.getAllCookies", "{}");
        }

        return JsonNode.Parse(reply)?["cookies"]?.DeepClone().AsArray() ?? []; // 复制一份：原数组挂在回复上，不能直接挂到结果里
    }

    /// <summary>打开某站点的探测页，跑摘要脚本。</summary>
    private static async Task<string?> ProbeAsync(CoreWebView2 core, string url)
    {
        TaskCompletionSource<bool> loaded = new(); // 导航完成
        void Done(object? sender, CoreWebView2NavigationCompletedEventArgs e) => loaded.TrySetResult(e.IsSuccess);
        core.NavigationCompleted += Done;
        try
        {
            core.Navigate(url);
            if (await Task.WhenAny(loaded.Task, Task.Delay(15000)) != loaded.Task || !loaded.Task.Result)
            {
                return null;
            }
        }
        finally
        {
            core.NavigationCompleted -= Done;
        }

        JsonObject request = new() { ["expression"] = ProbeScript, ["awaitPromise"] = true, ["returnByValue"] = true }; // 求值
        JsonNode? reply = JsonNode.Parse(await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", request.ToJsonString())); // 回复
        return reply?["exceptionDetails"] is null ? reply?["result"]?["value"]?.GetValue<string>() : null;
    }

    /// <summary>关掉控件并等内核进程退出，让 Cookie 等写盘。</summary>
    private async Task ShutdownAsync(CoreWebView2Environment? environment)
    {
        if (environment is null)
        {
            return;
        }

        TaskCompletionSource exited = new(); // 内核退出
        environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
        view.Dispose();
        await Task.WhenAny(exited.Task, Task.Delay(20000));
    }
}
