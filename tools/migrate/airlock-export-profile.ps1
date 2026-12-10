# airlock-export-profile.ps1 — 把一个 Edge 资料导出成 ALP1 加密包（05 §6.2）。PowerShell 5.1 可用。
# 用法：K（32 字节 base64）从标准输入给：
#   <K> | powershell -NoProfile -ExecutionPolicy Bypass -File airlock-export-profile.ps1 -UserDataDir <Edge User Data> -Out <包路径> [-Origins https://claude.ai]
# 过程：复制资料（Edge 必须先关）→ 先把要搬的文件读进内存 → 用复制件离线开无头 Edge 取 Cookie、跑站点探测 → 关 Edge、删复制件 → 加密写包。
# 明文只在内存里；复制件放在 -WorkDir 下，结束时删掉。

param(
    [string]$UserDataDir,                  # Edge 的 User Data 目录
    [string]$ProfileName = 'Default',      # 资料名
    [string]$Out,                          # 输出包路径
    [string[]]$Origins = @(),              # 额外要探测的站点（IndexedDB 目录里的站点会自动加上）
    [string]$EdgePath = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", # Edge 程序
    [string]$WorkDir = $env:TEMP,          # 复制件放哪
    [switch]$LibraryOnly                   # 只加载函数（给测试脚本复用）
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.Net.Http

$script:ProbePath = '/__airlite_probe__'   # 探测页路径（和 AirLite.Browser 一致）
# 存储摘要脚本：必须和 src\Airlite.Browser\ImportRunner.cs 里的 ProbeScript 一字不差。
$script:ProbeScript = "(async()=>{const ls=[];for(let i=0;i<localStorage.length;i++){const k=localStorage.key(i);ls.push([k,localStorage.getItem(k)]);}" +
    "ls.sort((a,b)=>a[0]<b[0]?-1:a[0]>b[0]?1:0);const out=[];const names=(await indexedDB.databases()).map(d=>d.name).sort();" +
    "for(const name of names){const db=await new Promise((res,rej)=>{const r=indexedDB.open(name);r.onsuccess=()=>res(r.result);r.onerror=()=>rej(r.error);});" +
    "const stores=[...db.objectStoreNames].sort();const sv=[];for(const s of stores){const rows=await new Promise((res,rej)=>{" +
    "const c=db.transaction(s,'readonly').objectStore(s).openCursor();const acc=[];c.onsuccess=()=>{const cur=c.result;" +
    "if(cur){acc.push([cur.key,cur.value]);cur.continue();}else{res(acc);}};c.onerror=()=>rej(c.error);});sv.push([s,rows]);}" +
    "db.close();out.push([name,sv]);}return JSON.stringify({ls:ls,idb:out});})()"
$script:PackDirs = @('Local Storage', 'IndexedDB', 'WebStorage', 'Service Worker')   # 整个目录搬
$script:PackFiles = @('Bookmarks', 'History')                                         # 单个文件搬
$script:SkipCopy = @('Cache', 'Code Cache', 'GPUCache', 'DawnGraphiteCache', 'DawnWebGPUCache', 'GrShaderCache', 'ShaderCache', 'CacheStorage', 'ScriptCache')  # 复制时跳过的缓存

# ---------- CDP（DevTools 协议）客户端 ----------

# 连到 DevTools WebSocket。
function Connect-Cdp([string]$Url) {
    $ws = New-Object System.Net.WebSockets.ClientWebSocket   # 连接
    $ws.Options.KeepAliveInterval = [TimeSpan]::FromSeconds(30)
    $ws.ConnectAsync([Uri]$Url, [Threading.CancellationToken]::None).Wait()
    return @{ Ws = $ws; Id = 0; Handlers = @{} }
}

# 发一条消息。
function Send-Cdp($Cdp, [hashtable]$Message) {
    $json = ConvertTo-Json $Message -Depth 30 -Compress   # 文本
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)        # 字节
    $Cdp.Ws.SendAsync([ArraySegment[byte]]::new($bytes), [Net.WebSockets.WebSocketMessageType]::Text, $true, [Threading.CancellationToken]::None).Wait()
}

# 收一条完整消息（超时抛错）。
function Receive-Cdp($Cdp, [int]$TimeoutMs = 30000) {
    $buffer = New-Object byte[] 1048576   # 缓冲
    $stream = New-Object IO.MemoryStream  # 拼接
    do {
        $cts = New-Object Threading.CancellationTokenSource $TimeoutMs   # 超时
        $task = $Cdp.Ws.ReceiveAsync([ArraySegment[byte]]::new($buffer), $cts.Token)
        try { $task.Wait() } catch { throw "DevTools 无响应" }
        $stream.Write($buffer, 0, $task.Result.Count)
    } while (-not $task.Result.EndOfMessage)
    $text = [Text.Encoding]::UTF8.GetString($stream.ToArray())   # 文本
    return (ConvertFrom-Json $text)
}

# 处理事件（请求拦截等）。
function Invoke-CdpEvent($Cdp, $Message) {
    if ($Cdp.Handlers.ContainsKey($Message.method)) { & $Cdp.Handlers[$Message.method] $Cdp $Message }
}

# 调一个方法，等它的回复；等待期间照常处理事件。
function Invoke-Cdp($Cdp, [string]$Method, [hashtable]$Params = @{}, [string]$SessionId = $null, [int]$TimeoutMs = 30000) {
    $Cdp.Id++
    $id = $Cdp.Id   # 本次请求号
    $message = @{ id = $id; method = $Method; params = $Params }   # 请求
    if ($SessionId) { $message.sessionId = $SessionId }
    Send-Cdp $Cdp $message
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)   # 截止
    while ([DateTime]::UtcNow -lt $deadline) {
        $reply = Receive-Cdp $Cdp $TimeoutMs   # 消息
        if ($reply.id -eq $id) {
            if ($reply.error) { throw "$Method 失败：$($reply.error.message)" }
            return $reply.result
        }
        if ($reply.method) { Invoke-CdpEvent $Cdp $reply }
    }
    throw "$Method 超时"
}

# 等某个事件。
function Wait-CdpEvent($Cdp, [string]$Method, [string]$SessionId, [int]$TimeoutMs = 20000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)   # 截止
    while ([DateTime]::UtcNow -lt $deadline) {
        $message = Receive-Cdp $Cdp $TimeoutMs   # 消息
        if ($message.method -eq $Method -and (-not $SessionId -or $message.sessionId -eq $SessionId)) { return $message }
        if ($message.method) { Invoke-CdpEvent $Cdp $message }
    }
    throw "等 $Method 超时"
}

# 请求拦截：探测页给空白页，其他一律拒绝（离线）。可用 $script:ExtraPages 给测试页内容。
$script:ExtraPages = @{}
$script:FetchHandler = {
    param($Cdp, $Message)
    $url = [Uri]$Message.params.request.url   # 请求地址
    $html = $null                             # 返回内容
    if ($url.AbsolutePath -eq $script:ProbePath) { $html = '<!doctype html><title>probe</title>' }
    elseif ($script:ExtraPages.ContainsKey($url.AbsoluteUri)) { $html = $script:ExtraPages[$url.AbsoluteUri] }
    if ($null -ne $html) {
        $body = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($html))   # 正文
        Send-Cdp $Cdp @{ id = 900000000 + (++$Cdp.Id); method = 'Fetch.fulfillRequest'; sessionId = $Message.sessionId; params = @{
            requestId = $Message.params.requestId; responseCode = 200; body = $body
            responseHeaders = @(@{ name = 'Content-Type'; value = 'text/html; charset=utf-8' }) } }
    } else {
        Send-Cdp $Cdp @{ id = 900000000 + (++$Cdp.Id); method = 'Fetch.failRequest'; sessionId = $Message.sessionId; params = @{
            requestId = $Message.params.requestId; errorReason = 'BlockedByClient' } }
    }
}

# 离线启动无头 Edge，返回 @{ Process; Cdp }。
function Start-OfflineEdge([string]$EdgeExe, [string]$DataDir, [string]$ProfileDirName = 'Default') {
    $portFile = Join-Path $DataDir 'DevToolsActivePort'   # 端口文件
    Remove-Item $portFile -ErrorAction SilentlyContinue
    $edgeArgs = @('--headless=new', "--user-data-dir=`"$DataDir`"", "--profile-directory=`"$ProfileDirName`"", '--remote-debugging-port=0',
        '--proxy-server=http://127.0.0.1:9', '--proxy-bypass-list=<-loopback>', '--host-resolver-rules="MAP * ~NOTFOUND"',
        '--disable-quic', '--no-first-run', '--no-default-browser-check', '--disable-sync', '--disable-background-networking',
        '--disable-component-update', '--disable-features=msEdgeSync', 'about:blank')   # 参数
    $process = Start-Process -FilePath $EdgeExe -ArgumentList $edgeArgs -PassThru -WindowStyle Hidden   # 进程
    $deadline = [DateTime]::UtcNow.AddSeconds(30)   # 截止
    while (-not (Test-Path $portFile)) {
        if ([DateTime]::UtcNow -gt $deadline) { throw 'Edge 没有在 30 秒内开出调试端口' }
        Start-Sleep -Milliseconds 200
    }
    Start-Sleep -Milliseconds 200
    $lines = Get-Content $portFile   # 端口和路径
    $cdp = Connect-Cdp "ws://127.0.0.1:$($lines[0])$($lines[1])"
    $cdp.Handlers['Fetch.requestPaused'] = $script:FetchHandler
    return @{ Process = $process; Cdp = $cdp }
}

# 关 Edge：先正常关（让它写盘），超时再强制。
function Stop-OfflineEdge($Edge) {
    try { Invoke-Cdp $Edge.Cdp 'Browser.close' @{} -TimeoutMs 5000 | Out-Null } catch { }
    try { $Edge.Cdp.Ws.Dispose() } catch { }
    if (-not $Edge.Process.WaitForExit(20000)) { Stop-Process -Id $Edge.Process.Id -Force -ErrorAction SilentlyContinue }
    # 同一资料目录的子进程也要退干净，否则删不掉复制件。
    Start-Sleep -Milliseconds 500
}

# 开一个拦截请求的新页，返回会话 id。
function New-OfflinePage($Cdp) {
    $target = Invoke-Cdp $Cdp 'Target.createTarget' @{ url = 'about:blank' }   # 新页
    $attach = Invoke-Cdp $Cdp 'Target.attachToTarget' @{ targetId = $target.targetId; flatten = $true }   # 附着
    $session = $attach.sessionId   # 会话
    Invoke-Cdp $Cdp 'Fetch.enable' @{ patterns = @(@{ urlPattern = '*' }) } $session | Out-Null
    Invoke-Cdp $Cdp 'Page.enable' @{} $session | Out-Null
    return $session
}

# 打开某个地址并等加载完。
function Open-OfflineUrl($Cdp, [string]$Session, [string]$Url) {
    Invoke-Cdp $Cdp 'Page.navigate' @{ url = $Url } $Session | Out-Null
    Wait-CdpEvent $Cdp 'Page.loadEventFired' $Session | Out-Null
}

# 在页面里跑脚本（等 Promise），返回值。
function Invoke-PageScript($Cdp, [string]$Session, [string]$Expression) {
    $result = Invoke-Cdp $Cdp 'Runtime.evaluate' @{ expression = $Expression; awaitPromise = $true; returnByValue = $true } $Session   # 结果
    if ($result.exceptionDetails) { throw "页面脚本出错：$($result.exceptionDetails.text) $($result.exceptionDetails.exception.description)" }
    return $result.result.value
}

# ---------- 加密包 ----------

# HMAC-SHA256。
function Get-Hmac([byte[]]$Key, [byte[]]$Data) {
    $h = New-Object Security.Cryptography.HMACSHA256 (, $Key)   # HMAC
    try { return $h.ComputeHash($Data) } finally { $h.Dispose() }
}

# SHA-256（小写十六进制）。
function Get-Sha([byte[]]$Data) {
    $sha = [Security.Cryptography.SHA256]::Create()   # SHA-256
    try { return (($sha.ComputeHash($Data) | ForEach-Object { $_.ToString('x2') }) -join '') } finally { $sha.Dispose() }
}

# ALP1 加密：AES-256-CBC + HMAC-SHA256（覆盖文件头、iv、密文）。
function Protect-Bundle([byte[]]$Plain, [byte[]]$Key) {
    $encKey = Get-Hmac $Key ([Text.Encoding]::ASCII.GetBytes('airlite-profile/enc'))   # 加密密钥
    $macKey = Get-Hmac $Key ([Text.Encoding]::ASCII.GetBytes('airlite-profile/mac'))   # 校验密钥
    $aes = [Security.Cryptography.Aes]::Create()   # AES
    try {
        $aes.Mode = 'CBC'; $aes.Padding = 'PKCS7'; $aes.Key = $encKey; $aes.GenerateIV()
        $enc = $aes.CreateEncryptor()   # 加密器
        $cipher = $enc.TransformFinalBlock($Plain, 0, $Plain.Length)   # 密文
        $head = New-Object IO.MemoryStream   # 文件头 + iv + 密文
        $head.Write([Text.Encoding]::ASCII.GetBytes('ALP1'), 0, 4)
        $head.Write($aes.IV, 0, 16)
        $head.Write($cipher, 0, $cipher.Length)
        $tag = Get-Hmac $macKey $head.ToArray()   # 校验
        $head.Write($tag, 0, 32)
        return $head.ToArray()
    } finally {
        $aes.Dispose(); [Array]::Clear($encKey, 0, 32); [Array]::Clear($macKey, 0, 32)
    }
}

# ALP1 解密：先验 tag 再解密。
function Unprotect-Bundle([byte[]]$Blob, [byte[]]$Key) {
    if ($Blob.Length -lt 68 -or [Text.Encoding]::ASCII.GetString($Blob, 0, 4) -ne 'ALP1') { throw '不是 ALP1 资料包' }
    $encKey = Get-Hmac $Key ([Text.Encoding]::ASCII.GetBytes('airlite-profile/enc'))   # 加密密钥
    $macKey = Get-Hmac $Key ([Text.Encoding]::ASCII.GetBytes('airlite-profile/mac'))   # 校验密钥
    try {
        $headLength = $Blob.Length - 32   # 被 tag 覆盖的长度
        $head = New-Object byte[] $headLength; [Array]::Copy($Blob, 0, $head, 0, $headLength)
        $expected = Get-Hmac $macKey $head   # 应有 tag
        $diff = 0   # 定时比较
        for ($i = 0; $i -lt 32; $i++) { $diff = $diff -bor ($expected[$i] -bxor $Blob[$headLength + $i]) }
        if ($diff -ne 0) { throw '资料包校验失败（密钥不对或文件被改过）' }
        $aes = [Security.Cryptography.Aes]::Create()   # AES
        $aes.Mode = 'CBC'; $aes.Padding = 'PKCS7'; $aes.Key = $encKey
        $iv = New-Object byte[] 16; [Array]::Copy($Blob, 4, $iv, 0, 16); $aes.IV = $iv
        $plain = $aes.CreateDecryptor().TransformFinalBlock($Blob, 20, $headLength - 20)   # 明文
        $aes.Dispose()
        return , $plain
    } finally {
        [Array]::Clear($encKey, 0, 32); [Array]::Clear($macKey, 0, 32)
    }
}

# 从标准输入读 K（base64，32 字节）。
function Read-KeyFromStdin {
    $line = [Console]::In.ReadLine()   # 一行
    if (-not $line) { throw '标准输入没有给 K' }
    $key = [Convert]::FromBase64String($line.Trim())   # 密钥
    if ($key.Length -ne 32) { throw 'K 必须是 32 字节' }
    return , $key
}

# 往 zip 里加一个条目。
function Add-ZipEntry($Zip, [string]$Name, [byte[]]$Bytes) {
    $stream = $Zip.CreateEntry($Name, [IO.Compression.CompressionLevel]::Optimal).Open()   # 条目
    try { $stream.Write($Bytes, 0, $Bytes.Length) } finally { $stream.Dispose() }
}

# 复制资料（跳过缓存）。Edge 开着时 Cookies 等文件是锁着的，复制会失败。
function Copy-Profile([string]$Source, [string]$Target) {
    New-Item -ItemType Directory -Force -Path $Target | Out-Null
    foreach ($item in Get-ChildItem -LiteralPath $Source -Force) {
        if ($script:SkipCopy -contains $item.Name) { continue }
        Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $Target $item.Name) -Recurse -Force
    }
}

# IndexedDB 目录名里的站点（如 https_claude.ai_0.indexeddb.leveldb → https://claude.ai）。
function Get-IndexedDbOrigins([string]$ProfileDir) {
    $dir = Join-Path $ProfileDir 'IndexedDB'   # IndexedDB 目录
    if (-not (Test-Path $dir)) { return @() }
    return @(Get-ChildItem -LiteralPath $dir -Directory | ForEach-Object {
        if ($_.Name -match '^(https?)_(.+)_(\d+)\.indexeddb\.leveldb$') {
            $port = [int]$Matches[3]   # 端口
            if ($port -eq 0) { "$($Matches[1])://$($Matches[2])" } else { "$($Matches[1])://$($Matches[2]):$port" }
        }
    })
}

# 删目录（重试，Edge 子进程可能还没完全退出）。
function Remove-Tree([string]$Path) {
    for ($i = 0; $i -lt 20 -and (Test-Path $Path); $i++) {
        try { Remove-Item -LiteralPath $Path -Recurse -Force } catch { Start-Sleep -Milliseconds 500 }
    }
    if (Test-Path $Path) { throw "删不掉临时目录 $Path" }
}

if ($LibraryOnly) { return }

# ---------- 导出 ----------

if (-not $UserDataDir -or -not $Out) { throw '需要 -UserDataDir 和 -Out' }
if (-not (Test-Path $EdgePath)) { throw "找不到 Edge：$EdgePath" }
$key = Read-KeyFromStdin   # K
$edgeVersion = (Get-Item $EdgePath).VersionInfo.ProductVersion   # Edge 版本
$sourceProfile = Join-Path $UserDataDir $ProfileName   # 源资料
if (-not (Test-Path (Join-Path $sourceProfile 'Preferences'))) { throw "不像 Edge 资料目录：$sourceProfile" }
$copy = Join-Path $WorkDir ('airlite-export-' + [Guid]::NewGuid().ToString('N'))   # 复制件
$zipBuffer = New-Object IO.MemoryStream   # zip 明文
$plain = $null   # zip 字节
try {
    try {
        Copy-Profile $sourceProfile (Join-Path $copy $ProfileName)
        if (Test-Path (Join-Path $UserDataDir 'Local State')) { Copy-Item -LiteralPath (Join-Path $UserDataDir 'Local State') -Destination $copy }
    } catch { throw "复制资料失败（Edge 是否还开着？）：$($_.Exception.Message)" }

    $copyProfile = Join-Path $copy $ProfileName   # 复制件里的资料
    $zip = New-Object IO.Compression.ZipArchive($zipBuffer, [IO.Compression.ZipArchiveMode]::Create, $true)   # zip
    $files = New-Object System.Collections.ArrayList   # 清单里的文件
    $packItems = @()   # 要搬的文件
    foreach ($dir in $script:PackDirs) {
        $full = Join-Path $copyProfile $dir
        if (Test-Path $full) { $packItems += Get-ChildItem -LiteralPath $full -Recurse -File -Force }
    }
    foreach ($name in $script:PackFiles) {
        $full = Join-Path $copyProfile $name
        if (Test-Path $full) { $packItems += Get-Item -LiteralPath $full -Force }
    }
    foreach ($item in $packItems) {
        if ($item.Name -eq 'LOCK') { continue }
        $relative = $item.FullName.Substring($copyProfile.Length + 1).Replace('\', '/')   # 相对路径
        $bytes = [IO.File]::ReadAllBytes($item.FullName)   # 内容（先于启动 Edge 读出）
        Add-ZipEntry $zip ('files/' + $relative) $bytes
        [void]$files.Add(@{ path = $relative; sha256 = (Get-Sha $bytes); size = $bytes.Length })
    }

    $listed = @($Origins | ForEach-Object { $_ -split '[,\s]+' })   # -File 方式传不了数组：逗号或空格分隔的一串也认
    $allOrigins = @($listed + (Get-IndexedDbOrigins $copyProfile) | Where-Object { $_ } | ForEach-Object { $_.TrimEnd('/') } | Sort-Object -Unique)   # 要探测的站点
    $edge = Start-OfflineEdge $EdgePath $copy $ProfileName   # 离线 Edge
    try {
        $cookies = @((Invoke-Cdp $edge.Cdp 'Storage.getCookies' @{}).cookies)   # 全部 Cookie
        $probes = New-Object System.Collections.ArrayList   # 站点摘要哈希
        $session = New-OfflinePage $edge.Cdp
        foreach ($origin in $allOrigins) {
            Open-OfflineUrl $edge.Cdp $session ($origin + $script:ProbePath)
            $dump = Invoke-PageScript $edge.Cdp $session $script:ProbeScript   # 摘要
            [void]$probes.Add(@{ origin = $origin; sha256 = (Get-Sha ([Text.Encoding]::UTF8.GetBytes($dump))) })
        }
    } finally {
        Stop-OfflineEdge $edge
    }

    $cookieJson = if ($cookies.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject @($cookies) -Depth 10 -Compress }   # Cookie 明文
    Add-ZipEntry $zip 'cookies.json' ([Text.Encoding]::UTF8.GetBytes($cookieJson))
    $manifest = @{ format = 1; edgeVersion = $edgeVersion; createdAt = (Get-Date).ToString('o'); profile = $ProfileName
        files = @($files); cookies = $cookies.Count; probes = @($probes) }   # 清单
    Add-ZipEntry $zip 'manifest.json' ([Text.Encoding]::UTF8.GetBytes((ConvertTo-Json $manifest -Depth 10 -Compress)))
    $zip.Dispose()
    $plain = $zipBuffer.ToArray()
    $bundle = Protect-Bundle $plain $key   # 密文
    [IO.File]::WriteAllBytes($Out, $bundle)
    Write-Output (ConvertTo-Json @{ ok = $true; out = $Out; edgeVersion = $edgeVersion; files = $files.Count; cookies = $cookies.Count; origins = $allOrigins.Count } -Compress)
} finally {
    if ($plain) { [Array]::Clear($plain, 0, $plain.Length) }
    [Array]::Clear($zipBuffer.GetBuffer(), 0, [int]$zipBuffer.Length)
    [Array]::Clear($key, 0, $key.Length)
    if (Test-Path $copy) { Remove-Tree $copy }
}
