# AirLite 升级（管理员）：检查 → 停 AirLiteGuard → 旧程序文件挪进备份 → 放新文件（含槽位 1 视图）→ 策略里的哈希换成新文件的
# → 启动服务并核对 → 通知资源管理器刷新快捷方式图标 → 删备份。任何一步失败：停服务、把旧文件挪回来、再启动服务。
# 用法（管理员 PowerShell）：
#   powershell -NoProfile -ExecutionPolicy Bypass -File <仓库目录>\tools\install\upgrade.ps1 [-PublishDir <发布目录>] [-DryRun]
# 参数：
#   -PublishDir        已发布产物（AirLite.Guard.exe、AirLite.exe、browser\AirLite.Browser.exe）；没给就自己 dotnet publish。
#   -MihomoExe / -CpaExe / -WebView2FixedDir  可选：要一起换的第三方程序。只能换已装的，不能新增（新增角色要改 WFP 规则，走重装）。
#   -Root              安装目录，默认取“应用和功能”卸载项里记的安装位置，没有就是 %ProgramFiles%\AirLite。
#   -DryRun            只检查、列出会换哪些文件，不改任何东西；不需要管理员（规则兼容性那项需要管理员，非管理员时标"没核对"）。
# 保留：Data（数据、日志、保险库）、安装目录标记、开始菜单和桌面快捷方式（它们指向的路径不变）、服务配置。
# 不写：netsh、注册表（含“应用和功能”里的版本号，所以那里显示的仍是旧版本号）、防火墙、DNS、ACL（新文件继承安装目录的权限）。
# WFP 规则不重建：规则按程序路径和端口段写，不含哈希；升级不改路径，所以规则不用动。检查阶段用新版 Guard 按已装策略
#   核对一遍规则（rules 命令，只读）：新版本要的规则和已装的一致才继续；不一致说明新版本改了规则集，本脚本拒绝升级（退出码 2），
#   要走 uninstall.ps1 + install.ps1 重装——升级脚本不碰 WFP，正式版的规则在升级全程都不放松。
# 停服务期间正式版不在看守：工作区都会被关掉（服务停止时 Guard 先锁定全部），持久规则和开机过滤器还在。
# 退出码：0 升级完成且服务在跑 / 1 失败（已回滚，服务在跑旧版）/ 2 前提不满足（没动任何东西）/ 3 失败且回滚没成功（备份目录保留，见输出）。
param(
    [string]$PublishDir,
    [string]$MihomoExe,
    [string]$CpaExe,
    [string]$WebView2FixedDir,
    [string]$Root,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
if (-not $Root)  # 没给就找已装位置：卸载项里的 InstallLocation，没有就用默认目录
{
    $Root = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AirLite' -ErrorAction SilentlyContinue).InstallLocation
    if (-not $Root) { $Root = Join-Path $env:ProgramFiles 'AirLite' }
}
$Utf8 = New-Object Text.UTF8Encoding($false)
[Console]::OutputEncoding = $Utf8
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path  # 仓库根目录
$ServiceName = 'AirLiteGuard'  # 服务名
$MarkerName = '.airlite-install'  # 安装目录标记
$Backup = Join-Path $Root '.upgrade-backup'  # 旧文件备份（和安装目录同一个盘，挪动是改名，不复制）
$PolicyPath = Join-Path $Root 'app\guard-policy.json'  # 已装策略
$DefaultPublish = Join-Path $env:TEMP 'airlite-upgrade\publish'  # 没给 -PublishDir 时的发布目录
$Dotnet = if ($env:AIRLITE_DOTNET) { $env:AIRLITE_DOTNET } else { (Get-Command dotnet -ErrorAction SilentlyContinue).Source }  # .NET SDK：环境变量 AIRLITE_DOTNET 优先，其次 PATH 里的 dotnet
$StartMenuLnk = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'AirLite\AirLite.lnk'  # 开始菜单快捷方式
$DesktopLnk = Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'AirLite.lnk'  # 公共桌面快捷方式

function Test-Admin
{
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# 运行原生命令，返回退出码和输出，不因 stderr 中断。
function Invoke-Tool([string]$Exe, [string[]]$Arguments)
{
    $old = $ErrorActionPreference
    $oldEncoding = [Console]::OutputEncoding
    $ErrorActionPreference = 'Continue'
    try
    {
        [Console]::OutputEncoding = if ((Split-Path $Exe -Leaf) -like 'AirLite*') { $Utf8 } else
            { [Text.Encoding]::GetEncoding([Globalization.CultureInfo]::CurrentCulture.TextInfo.OEMCodePage) }
        $out = & $Exe @Arguments 2>&1 | ForEach-Object { "$_" }
        return [pscustomobject]@{ Exit = $LASTEXITCODE; Output = ($out -join "`n") }
    }
    finally
    {
        [Console]::OutputEncoding = $oldEncoding
        $ErrorActionPreference = $old
    }
}

# 文件或目录的内容指纹：目录按"相对路径 + 哈希"逐个算，用来判断换没换、换上的是不是发布的那份。
function Get-Fingerprint([string]$Path)
{
    if (-not (Test-Path $Path)) { return '(不存在)' }
    if (Test-Path $Path -PathType Leaf) { return (Get-FileHash $Path -Algorithm SHA256).Hash }
    $full = (Resolve-Path $Path).Path
    $lines = Get-ChildItem $full -Recurse -File | Sort-Object FullName |
        ForEach-Object { $_.FullName.Substring($full.Length) + '=' + (Get-FileHash $_.FullName -Algorithm SHA256).Hash }
    $sha = [Security.Cryptography.SHA256]::Create()
    return [BitConverter]::ToString($sha.ComputeHash($Utf8.GetBytes(($lines -join "`n")))).Replace('-', '')
}

# <app-files>
# app\ 里要放的程序文件（install.ps1、upgrade.ps1 里逐字相同；tests\stage1\admin-script-check.ps1 核对，并按这份清单拷出来实际启动一次界面）。
# AirLite.exe 是 WPF 单文件：WPF 的原生库（*_cor3.dll）不打进 exe，发布在 exe 旁边。以前只拷 exe，
# 装好的界面一启动就崩（DllNotFoundException），所以发布目录根下的 dll 全部跟着进 app\。
# 不用 IncludeNativeLibrariesForSelfExtract：那会把 dll 解压到用户可写的 %TEMP%，同用户程序能换掉它们；app\ 普通用户只能读。
function Get-AppFiles([string]$PublishDir)
{
    $names = @('AirLite.Guard.exe', 'AirLite.exe') + @(Get-ChildItem $PublishDir -Filter *.dll -File | Sort-Object Name | ForEach-Object Name)
    foreach ($name in $names) { [pscustomobject]@{ Rel = "app\$name"; Source = (Join-Path $PublishDir $name) } }
    [pscustomobject]@{ Rel = 'app\browser'; Source = (Join-Path $PublishDir 'browser') }
}
# </app-files>

# 安装目录里还在跑的进程（服务本身除外）。读不到路径的进程跳过。
function Get-RootProcesses([switch]$IncludeGuard)
{
    $prefix = $Root.TrimEnd('\') + '\'
    Get-Process -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -and $_.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -and
            ($IncludeGuard -or $_.Name -ne 'AirLite.Guard') }
}

# 等服务到某个状态。
function Wait-Service([string]$Status, [int]$Seconds)
{
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline)
    {
        if ((Get-Service $ServiceName).Status -eq $Status) { return $true }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

# 停服务，并等安装目录里的进程全部退出（Guard 停止时会关掉它拉起的浏览器和 Mihomo）。
function Stop-Guard
{
    if ((Get-Service $ServiceName).Status -ne 'Stopped')
    {
        Stop-Service $ServiceName -ErrorAction SilentlyContinue
        if (-not (Wait-Service 'Stopped' 60)) { throw '服务 60 秒内没停下来' }
    }
    $deadline = (Get-Date).AddSeconds(30)
    while (@(Get-RootProcesses -IncludeGuard).Count -gt 0)
    {
        if ((Get-Date) -gt $deadline)
        {
            throw "服务停了，但安装目录里还有进程：$((Get-RootProcesses -IncludeGuard | ForEach-Object { "$($_.Id) $($_.Path)" }) -join '；')"
        }
        Start-Sleep -Milliseconds 500
    }
}

# 启动服务，等 5 秒再看一次（排除启动即崩），再用已装 Guard 核对规则完整。
function Start-Guard
{
    Start-Service $ServiceName
    if (-not (Wait-Service 'Running' 30)) { throw '服务 30 秒内没起来' }
    Start-Sleep -Seconds 5
    $status = (Get-Service $ServiceName).Status
    if ($status -ne 'Running') { throw "服务启动后又停了：$status" }
    $r = Invoke-Tool (Join-Path $Root 'app\AirLite.Guard.exe') @('rules')
    if ($r.Exit -ne 0) { throw "规则核对不完整（rules 退出码 $($r.Exit)）：$($r.Output)" }
    Write-Host "  服务运行中；规则核对：$(($r.Output -split "`n" | Select-Object -First 1))"
}

. (Join-Path $PSScriptRoot 'views.ps1')

# ---- 1. 检查。任何一项不满足都退出码 2，不动任何东西。 ----
$isAdmin = Test-Admin  # 是否管理员
if (-not $isAdmin -and -not $DryRun)
{
    Write-Host '错误：需要管理员 PowerShell（只想看会换什么可以加 -DryRun）。没有做任何改动。'
    exit 2
}
$problems = New-Object System.Collections.Generic.List[string]  # 不满足的前提
if (-not (Test-Path (Join-Path $Root $MarkerName))) { $problems.Add("不是 AirLite 安装目录（没有标记文件）：$Root") }
if (-not (Get-Service $ServiceName -ErrorAction SilentlyContinue)) { $problems.Add("没有服务 $ServiceName（没装过就用 install.ps1）") }
if (-not (Test-Path $PolicyPath)) { $problems.Add("找不到已装策略：$PolicyPath") }
if (Test-Path $Backup) { $problems.Add("上次升级的备份还在（可能回滚没完成，先人工确认）：$Backup") }
$viewEntries = @(Get-ChildItem -LiteralPath (Join-Path $Root 'views') -Force -ErrorAction SilentlyContinue)
if (@($viewEntries | Where-Object { -not $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) }).Count)
{ $problems.Add('槽位目录里有其他文件或目录链接，请先人工检查。') }
$views = @($viewEntries | ForEach-Object Name)
if ($views.Count -notin 1, $ViewCount -or @(1..$views.Count | Where-Object { "$_" -notin $views }).Count -gt 0)
{ $problems.Add("无法识别现有槽位：$($views -join ', ')") }
$expandViews = $views.Count -eq 1
foreach ($pair in @(@($MihomoExe, 'bin\mihomo\mihomo.exe'), @($CpaExe, 'bin\cpa\cli-proxy-api.exe')))
{
    if (-not $pair[0]) { continue }
    if (-not (Test-Path $pair[0] -PathType Leaf)) { $problems.Add("找不到：$($pair[0])") }
    if (-not (Test-Path (Join-Path $Root $pair[1]))) { $problems.Add("已装版本里没有 $($pair[1])：升级只换不增，新增程序要重装") }
}
if ($WebView2FixedDir -and -not (Test-Path (Join-Path $WebView2FixedDir 'msedgewebview2.exe'))) { $problems.Add("WebView2 固定版目录里没有 msedgewebview2.exe：$WebView2FixedDir") }
$needPublish = -not $PublishDir  # 是否要自己发布
if ($needPublish)
{
    $PublishDir = $DefaultPublish
    if (-not $Dotnet) { $problems.Add("要自己发布，但找不到 .NET 10 SDK（设环境变量 AIRLITE_DOTNET 指向 dotnet.exe，或把 dotnet 放进 PATH）") }
}
$running = @(Get-RootProcesses)  # 安装目录里在跑的程序（控制台、浏览器、Mihomo）
if ($running.Count -gt 0)
{
    $problems.Add("安装目录里还有程序在跑，请先在托盘里退出 AirLite：$(($running | ForEach-Object { "$($_.Id) $($_.Name)" }) -join '、')")
}
if ($problems.Count -eq 0 -and $needPublish)
{
    Write-Host "[升级] 发布到 $PublishDir"
    foreach ($p in 'src\Airlite.Guard\Airlite.Guard.csproj', 'src\Airlite.Console\Airlite.Console.csproj')
    {
        & $Dotnet publish (Join-Path $RepoRoot $p) -c Release -r win-x64 --self-contained `
            -p:PublishSingleFile=true -p:NuGetAudit=false -o $PublishDir -nologo -v q | Out-Host
        if ($LASTEXITCODE -ne 0) { $problems.Add("发布失败：$p") }
    }
    & $Dotnet publish (Join-Path $RepoRoot 'src\Airlite.Browser\Airlite.Browser.csproj') -c Release `
        -r win-x64 -p:SelfContained=true -p:NuGetAudit=false -o (Join-Path $PublishDir 'browser') -nologo -v q | Out-Host
    if ($LASTEXITCODE -ne 0) { $problems.Add('发布失败：Airlite.Browser') }
}
foreach ($f in 'AirLite.Guard.exe', 'AirLite.exe', 'PresentationNative_cor3.dll', 'browser\AirLite.Browser.exe')
{
    if (-not (Test-Path (Join-Path $PublishDir $f))) { $problems.Add("发布目录缺 ${f}：$PublishDir") }
}

# 要换的东西：安装目录里的相对路径 → 新来源。Data、标记文件、快捷方式不在里面。
$items = New-Object System.Collections.Generic.List[object]
if (Test-Path $PublishDir) { foreach ($f in Get-AppFiles $PublishDir) { $items.Add($f) } }  # 发布目录不在时上面已记了问题
$items.Add([pscustomobject]@{ Rel = 'uninstall.ps1'; Source = (Join-Path $PSScriptRoot 'uninstall.ps1') })
if ($MihomoExe) { $items.Add([pscustomobject]@{ Rel = 'bin\mihomo\mihomo.exe'; Source = $MihomoExe }) }
if ($CpaExe) { $items.Add([pscustomobject]@{ Rel = 'bin\cpa\cli-proxy-api.exe'; Source = $CpaExe }) }
if ($WebView2FixedDir) { $items.Add([pscustomobject]@{ Rel = 'runtime\webview2'; Source = $WebView2FixedDir }) }
$rebuildViews = [bool]($expandViews -or $MihomoExe -or $WebView2FixedDir)  # 视图是硬链接，换了 Mihomo 或运行时就要重建

if ($problems.Count -eq 0)
{
    Write-Host "[升级] 计划（安装目录 $Root）："
    foreach ($item in $items)
    {
        $item | Add-Member NewPrint (Get-Fingerprint $item.Source)
        $old = Get-Fingerprint (Join-Path $Root $item.Rel)
        Write-Host ("  {0,-28} {1}" -f $item.Rel, $(if ($old -eq '(不存在)') { '新增（旧版没有）' } elseif ($old -eq $item.NewPrint) { '内容相同（照样换）' } else { "会变：$($old.Substring(0, [Math]::Min(12, $old.Length))) → $($item.NewPrint.Substring(0, 12))" }))
    }
    Write-Host "  app\guard-policy.json        重写受管程序的 sha256（其余字段原样保留）"
    Write-Host "  views                          $(if ($rebuildViews) { '按新文件重建硬链接' } else { '不动' })"

    # 规则兼容性：用新版 Guard 按已装策略核对已装规则（只读）。不一致 = 新版本改了规则集，要重装。
    $compat = Invoke-Tool (Join-Path $PublishDir 'AirLite.Guard.exe') @('rules', '--policy', $PolicyPath)
    if ($compat.Exit -eq 0) { Write-Host '  WFP 规则：新版本要的规则和已装的一致，不用重建' }
    elseif (-not $isAdmin) { Write-Host "  WFP 规则：没核对（读 WFP 需要管理员；正式升级时会核对）" }
    else { $problems.Add("新版本的 WFP 规则集和已装的不一致（rules 退出码 $($compat.Exit)），要走 uninstall.ps1 + install.ps1 重装：$($compat.Output)") }
}
if ($problems.Count -gt 0)
{
    Write-Host '错误：前提不满足，没有做任何改动：'
    $problems | ForEach-Object { Write-Host "  - $_" }
    exit 2
}
if ($DryRun)
{
    Write-Host '演练结束（-DryRun）：没有做任何改动。'
    exit 0
}

# ---- 2–6. 停服务 → 换文件 → 改策略哈希 → 启动并核对。失败就回滚。 ----
$moved = New-Object System.Collections.Generic.List[string]  # 已挪进备份的相对路径（回滚按倒序挪回）
$added = New-Object System.Collections.Generic.List[string]  # 旧版没有、这次新放的相对路径（回滚时删掉）
$rulesExpanded = $false
$touched = $false  # 是否已经停了服务（决定要不要回滚）
$code = 1
try
{
    Write-Host '[升级] 停服务'
    $touched = $true
    Stop-Guard

    Write-Host "[升级] 旧文件挪到 $Backup，放新文件"
    New-Item -ItemType Directory -Force -Path $Backup | Out-Null
    $replace = @($items | ForEach-Object Rel) + 'app\guard-policy.json' + $(if ($rebuildViews) { 'views' } else { @() })
    foreach ($rel in $replace)
    {
        # 旧版没有的（比如这次补的 *_cor3.dll）不挪，记下来，回滚时删掉。先记再放，放到一半失败也删得到。
        if (-not (Test-Path -LiteralPath (Join-Path $Root $rel))) { $added.Add($rel); continue }
        $target = Join-Path $Backup $rel
        New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
        Move-Item (Join-Path $Root $rel) $target
        $moved.Add($rel)
    }
    Copy-Item (Join-Path $Backup 'app\guard-policy.json') $PolicyPath  # 先放回旧策略，下面只改哈希
    foreach ($item in $items) { Copy-Item $item.Source (Join-Path $Root $item.Rel) -Recurse -Force }
    if ($rebuildViews) { Build-Views $Root }
    # 新放的运行时和视图只继承安装目录的权限；补上 AppContainer 读权限（原因见 install.ps1 第 5 步）。
    foreach ($d in 'runtime', 'views')
    {
        $acl = Invoke-Tool 'icacls.exe' @((Join-Path $Root $d), '/grant', '*S-1-15-2-1:(OI)(CI)RX', '*S-1-15-2-2:(OI)(CI)RX')
        if ($acl.Exit -ne 0) { throw "icacls $d 失败：$($acl.Output)" }
    }
    foreach ($item in $items)
    {
        $now = Get-Fingerprint (Join-Path $Root $item.Rel)
        if ($now -ne $item.NewPrint) { throw "换上的 $($item.Rel) 和来源不一致" }
    }

    Write-Host '[升级] 策略：受管程序换成新哈希'
    $policy = Get-Content $PolicyPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($program in $policy.programs)
    {
        if (-not $program.path.StartsWith($Root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "策略里有安装目录之外的程序：$($program.path)" }
        $program.sha256 = (Get-FileHash $program.path -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    if ($expandViews) { $policy.programs = @(Expand-ViewPrograms $Root $policy.programs) }
    [IO.File]::WriteAllText($PolicyPath, ($policy | ConvertTo-Json -Depth 10), $Utf8)

    if ($expandViews)
    {
        # 只增补新槽位的规则；安装失败或后续启动失败时按旧策略精确回退增量。
        $rulesExpanded = $true
        $r = Invoke-Tool (Join-Path $Root 'app\AirLite.Guard.exe') @('install-rules')
        if ($r.Exit -ne 0) { throw "新增槽位规则失败：$($r.Output)" }
    }
    Write-Host '[升级] 启动服务并核对'
    Start-Guard

    # 快捷方式本身不动（路径没变）；通知资源管理器这几个文件变了、并刷新图标缓存（SHChangeNotify，只发通知，不写任何设置）。
    Write-Host '[升级] 刷新快捷方式图标'
    Add-Type -Namespace AirLiteUpgrade -Name Shell -MemberDefinition @'
[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
public static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);
'@
    foreach ($path in (Join-Path $Root 'app\AirLite.exe'), $StartMenuLnk, $DesktopLnk)
    {
        if (Test-Path $path) { [AirLiteUpgrade.Shell]::SHChangeNotify(0x2000, 0x0005, $path, [IntPtr]::Zero) }  # SHCNE_UPDATEITEM, SHCNF_PATHW
    }
    [AirLiteUpgrade.Shell]::SHChangeNotify(0x08000000, 0, $null, [IntPtr]::Zero)  # SHCNE_ASSOCCHANGED：让资源管理器丢掉图标缓存

    Remove-Item $Backup -Recurse -Force
    $ver = (Get-Item (Join-Path $Root 'app\AirLite.exe')).VersionInfo.ProductVersion
    Write-Host "升级完成：$Root（AirLite.exe $ver）；服务 $ServiceName 运行中；Data 和快捷方式没动。"
    $code = 0
}
catch
{
    Write-Host "升级失败：$($_.Exception.Message)"
    $code = 1
    if ($touched)
    {
        Write-Host '[回滚] 停服务，旧文件挪回来，再启动'
        try
        {
            if ($moved.Count + $added.Count -gt 0)
            {
                Stop-Guard
                if ($rulesExpanded)
                {
                    $r = Invoke-Tool (Join-Path $Root 'app\AirLite.Guard.exe') @('rollback-views', '--previous', (Join-Path $Backup 'app\guard-policy.json'))
                    if ($r.Exit -ne 0) { throw "回退槽位规则失败，保持服务停止：$($r.Output)" }
                }
                for ($i = $moved.Count - 1; $i -ge 0; $i--)
                {
                    $rel = $moved[$i]
                    $path = Join-Path $Root $rel
                    if (Test-Path $path) { Remove-Item $path -Recurse -Force }
                    Move-Item (Join-Path $Backup $rel) $path
                }
                foreach ($rel in $added)
                {
                    $path = Join-Path $Root $rel
                    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
                }
            }
            if (Test-Path $Backup) { Remove-Item $Backup -Recurse -Force }
            if ((Get-Service $ServiceName).Status -eq 'Running')
            {
                # 一个文件都没换（比如停服务就失败了）：服务还在跑旧版，只核对规则。
                $r = Invoke-Tool (Join-Path $Root 'app\AirLite.Guard.exe') @('rules')
                if ($r.Exit -ne 0) { throw "规则核对不完整（rules 退出码 $($r.Exit)）" }
            }
            else { Start-Guard }
            Write-Host '已回滚到旧版本，服务运行中。'
        }
        catch
        {
            Write-Host "回滚没成功：$($_.Exception.Message)"
            Write-Host "旧文件在 $Backup（目录结构和安装目录一样），服务状态：$((Get-Service $ServiceName).Status)"
            $code = 3
        }
    }
}
exit $code
