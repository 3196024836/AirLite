# AirLite 正式安装（管理员）：检查 → 布置目录和槽位 1 视图 → 策略（钉路径和哈希）→ ACL → install-rules → 服务 → 开始菜单和桌面快捷方式 → 卸载项 → 启动服务。
# 用法（管理员 PowerShell）：
#   powershell -NoProfile -ExecutionPolicy Bypass -File <仓库目录>\tools\install\install.ps1 `
#     -WebView2FixedDir '<固定版运行时目录，含 msedgewebview2.exe>' [-MihomoExe <路径>] [-CpaExe <路径>]
# 参数：
#   -WebView2FixedDir  必填。不能用系统常青版（R1 按路径拦，会拦到别的程序）。
#   -MihomoExe         可选。没给就不装 Mihomo（也没有槽位 1 的 Mihomo 视图）。
#   -CpaExe            可选。没给就不装反代（策略里没有 Cpa 角色）。
#   -PublishDir        可选。已发布产物（AirLite.Guard.exe、AirLite.exe、browser\AirLite.Browser.exe）；没给就自己 dotnet publish。
#   -Root              安装目录，默认 %ProgramFiles%\AirLite。
#   -TestPolicy        验收用：JSON 片段文件，顶层字段合并进策略（如 testMode、exitEndpoints、fullCheckIntervalMs）。正式安装不要给。
# 假设：数据目录的写权限给“运行本脚本的这个账户”（管理员 PowerShell 通常就是你自己）。
# 开始菜单快捷方式：放在公共开始菜单（所有用户）C:\ProgramData\Microsoft\Windows\Start Menu\Programs\AirLite\；
#   选公共而不选当前用户，是因为安装在管理员权限下进行，当前用户的开始菜单位置可能不是实际使用者的。
# 桌面快捷方式同理放公共桌面（C:\Users\Public\Desktop\AirLite.lnk）；已存在就当残留（退出码 2），失败回滚和卸载都会删。
# 退出码：0 装好且服务在跑 / 1 失败（已回滚）/ 2 前提不满足或已有残留（没动任何东西）/ 3 失败且回滚后仍有残留。
param(
    [string]$WebView2FixedDir,
    [string]$MihomoExe,
    [string]$CpaExe,
    [string]$PublishDir,
    [string]$Root = (Join-Path $env:ProgramFiles 'AirLite'),
    [string]$TestPolicy
)
$ErrorActionPreference = 'Stop'
# 输出统一用 UTF-8：被 run-v2-admin.ps1 之类用管道接走时两边按同一编码读写，中文不乱码。
$Utf8 = New-Object Text.UTF8Encoding($false)
[Console]::OutputEncoding = $Utf8
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path  # 仓库根目录
$ServiceName = 'AirLiteGuard'  # 服务名
$MarkerName = '.airlite-install'  # 安装目录标记
$UninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AirLite'  # “应用和功能”卸载项
$StartMenuDir = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'AirLite'  # 公共开始菜单里的 AirLite 文件夹
$DesktopLnk = Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'AirLite.lnk'  # 公共桌面上的快捷方式
$UninstallScript = Join-Path $PSScriptRoot 'uninstall.ps1'  # 仓库里的卸载脚本（回滚用，也是复制进安装目录的源）
$DefaultPublish = Join-Path $env:TEMP 'airlite-install\publish'  # 没给 -PublishDir 时的发布目录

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
        # AirLite 程序输出 UTF-8；sc.exe、netsh 等系统工具输出 OEM 代码页（中文系统是 936）。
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

# <wfp-count> 和 tools\install\install.ps1、uninstall.ps1 里的同名段逐字相同（tests\stage1\admin-script-check.ps1 核对）。
# 数 netsh wfp show filters 导出里属于 AirLite 的过滤器：名字以 AirLite 开头，或挂在 AirLite 提供者/子层下
# （键和 WfpRules.KeyOf 同一算法：SHA256("airlite-guard/1/<名>") 前 16 字节）。Boot 是其中带开机标志的。
function Measure-WfpAirLite([string]$XmlPath)
{
    $keys = foreach ($name in 'provider', 'sublayer')
    {
        $hash = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes("airlite-guard/1/$name"))
        '{' + (New-Object Guid (, [byte[]]$hash[0..15])).ToString() + '}'
    }  # 提供者键、子层键
    $xml = New-Object Xml.XmlDocument
    $xml.Load($XmlPath)
    $mine = @($xml.SelectNodes('/wfpdiag/filters/item') | Where-Object {
            $_.SelectSingleNode('displayData/name').InnerText -like 'AirLite*' -or
            $keys -contains $_.SelectSingleNode('providerKey').InnerText -or
            $keys -contains $_.SelectSingleNode('subLayerKey').InnerText })  # 属于 AirLite 的
    $boot = @($mine | Where-Object { $_.SelectSingleNode("flags/item[. = 'FWPM_FILTER_FLAG_BOOTTIME']") })  # 其中的开机过滤器
    return [pscustomobject]@{ Total = $mine.Count; Boot = $boot.Count }
}
# </wfp-count>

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

# 导出 netsh wfp show filters 并数 AirLite 的过滤器（含开机过滤器）；netsh 失败返回 $null。
# 不用 show boottimepolicy：BFE 起来后它永远是空的，查了等于没查。
function Get-WfpAirLiteCount
{
    $tmp = Join-Path $env:TEMP "airlite-wfp-$PID.xml"
    try
    {
        $r = Invoke-Tool 'netsh.exe' @('wfp', 'show', 'filters', "file=$tmp")
        if ($r.Exit -ne 0 -or -not (Test-Path $tmp)) { return $null }
        return Measure-WfpAirLite $tmp
    }
    finally { Remove-Item $tmp -Force -ErrorAction SilentlyContinue }
}

# ---- 1. 检查：管理员、前提、已有残留。任何一项不满足都退出码 2，不动任何东西。 ----
if (-not (Test-Admin))
{
    Write-Host '错误：需要管理员 PowerShell。没有做任何改动。'
    exit 2
}
$problems = New-Object System.Collections.Generic.List[string]  # 不满足的前提
if (-not $WebView2FixedDir) { $problems.Add('缺 -WebView2FixedDir') }
elseif (-not (Test-Path (Join-Path $WebView2FixedDir 'msedgewebview2.exe'))) { $problems.Add("WebView2 固定版目录里没有 msedgewebview2.exe：$WebView2FixedDir") }
if ($MihomoExe -and -not (Test-Path $MihomoExe -PathType Leaf)) { $problems.Add("找不到 Mihomo：$MihomoExe") }
if ($CpaExe -and -not (Test-Path $CpaExe -PathType Leaf)) { $problems.Add("找不到 CPA：$CpaExe") }
if ($TestPolicy -and -not (Test-Path $TestPolicy -PathType Leaf)) { $problems.Add("找不到 -TestPolicy 文件：$TestPolicy") }
if (-not (Test-Path $UninstallScript)) { $problems.Add("找不到卸载脚本：$UninstallScript") }
if (-not [IO.Path]::IsPathRooted($Root) -or $Root.TrimEnd('\').Length -le 3) { $problems.Add("安装目录必须是绝对路径且不能是盘根：$Root") }
$needPublish = -not $PublishDir  # 是否要自己发布
if ($needPublish) { $PublishDir = $DefaultPublish }
else
{
    foreach ($f in 'AirLite.Guard.exe', 'AirLite.exe', 'PresentationNative_cor3.dll', 'browser\AirLite.Browser.exe')
    {
        if (-not (Test-Path (Join-Path $PublishDir $f))) { $problems.Add("发布目录缺 ${f}：$PublishDir") }
    }
}
$Dotnet = if ($env:AIRLITE_DOTNET) { $env:AIRLITE_DOTNET } else { (Get-Command dotnet -ErrorAction SilentlyContinue).Source }  # .NET SDK：环境变量 AIRLITE_DOTNET 优先，其次 PATH 里的 dotnet
if ($needPublish -and -not $Dotnet) { $problems.Add("要自己发布，但找不到 .NET 10 SDK（设环境变量 AIRLITE_DOTNET 指向 dotnet.exe，或把 dotnet 放进 PATH）") }

# 已有残留：服务、WFP、目录、快捷方式、卸载项。
if (Get-Service $ServiceName -ErrorAction SilentlyContinue) { $problems.Add("已有服务 $ServiceName") }
if (Test-Path $Root) { $problems.Add("安装目录已存在：$Root") }
if (Test-Path $StartMenuDir) { $problems.Add("开始菜单文件夹已存在：$StartMenuDir") }
if (Test-Path $DesktopLnk) { $problems.Add("桌面快捷方式已存在：$DesktopLnk") }
if (Test-Path $UninstallKey) { $problems.Add("卸载项已存在：$UninstallKey") }
$wfp = Get-WfpAirLiteCount  # WFP 里已有的 AirLite 过滤器
if ($null -eq $wfp) { $problems.Add('无法导出 WFP 过滤器，不能确认没有残留') }
elseif ($wfp.Total -ne 0) { $problems.Add("WFP 里已有 $($wfp.Total) 条 AirLite 过滤器（其中开机 $($wfp.Boot) 条）") }
if ($problems.Count -gt 0)
{
    Write-Host '错误：前提不满足或已有残留，没有做任何改动：'
    $problems | ForEach-Object { Write-Host "  - $_" }
    Write-Host "已有残留请先运行：$UninstallScript"
    exit 2
}

$touched = $false  # 是否已开始改系统（决定要不要回滚）
$code = 1
$userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value  # 数据目录的写权限给这个账户
try
{
    # ---- 2. 发布（没给 -PublishDir）。输出在安装目录之外，失败不用回滚。 ----
    if ($needPublish)
    {
        Write-Host "[安装] 发布到 $PublishDir"
        foreach ($p in 'src\Airlite.Guard\Airlite.Guard.csproj', 'src\Airlite.Console\Airlite.Console.csproj')
        {
            & $Dotnet publish (Join-Path $RepoRoot $p) -c Release -r win-x64 --self-contained `
                -p:PublishSingleFile=true -p:NuGetAudit=false -o $PublishDir -nologo -v q | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "发布失败：$p" }
        }
        & $Dotnet publish (Join-Path $RepoRoot 'src\Airlite.Browser\Airlite.Browser.csproj') -c Release `
            -r win-x64 -p:SelfContained=true -p:NuGetAudit=false -o (Join-Path $PublishDir 'browser') -nologo -v q | Out-Host
        if ($LASTEXITCODE -ne 0) { throw '发布失败：Airlite.Browser' }
    }

    # ---- 3. 布置目录（03 §4）：标记文件最先写，回滚和卸载只认带标记的目录。 ----
    Write-Host "[安装] 布置目录 $Root"
    $touched = $true
    New-Item -ItemType Directory -Force -Path $Root | Out-Null
    Set-Content (Join-Path $Root $MarkerName) 'AirLite 安装目录标记：卸载脚本只删带这个文件的目录。' -Encoding UTF8
    foreach ($d in 'app', 'runtime', 'Data', 'bin', 'views\1') { New-Item -ItemType Directory -Force -Path (Join-Path $Root $d) | Out-Null }
    foreach ($f in Get-AppFiles $PublishDir) { Copy-Item $f.Source (Join-Path $Root $f.Rel) -Recurse -Force }
    Copy-Item $WebView2FixedDir (Join-Path $Root 'runtime\webview2') -Recurse -Force
    Copy-Item $UninstallScript (Join-Path $Root 'uninstall.ps1') -Force
    if ($MihomoExe)
    {
        New-Item -ItemType Directory -Force -Path (Join-Path $Root 'bin\mihomo') | Out-Null
        Copy-Item $MihomoExe (Join-Path $Root 'bin\mihomo\mihomo.exe') -Force
    }
    if ($CpaExe)
    {
        New-Item -ItemType Directory -Force -Path (Join-Path $Root 'bin\cpa') | Out-Null
        Copy-Item $CpaExe (Join-Path $Root 'bin\cpa\cli-proxy-api.exe') -Force
    }

    # 槽位 1 路径视图：硬链接副本（同一文件、不同路径 → WFP App ID 不同），由安装器预先做好，Guard 不生成。
    if ($MihomoExe)
    {
        New-Item -ItemType HardLink -Path (Join-Path $Root 'views\1\mihomo.exe') -Target (Join-Path $Root 'bin\mihomo\mihomo.exe') | Out-Null
    }
    $rtSrc = Join-Path $Root 'runtime\webview2'
    $rtView = Join-Path $Root 'views\1\webview2'
    New-Item -ItemType Directory -Force -Path $rtView | Out-Null
    Get-ChildItem $rtSrc -Recurse -Directory | ForEach-Object {
        New-Item -ItemType Directory -Force -Path (Join-Path $rtView $_.FullName.Substring($rtSrc.Length)) | Out-Null }
    Get-ChildItem $rtSrc -Recurse -File | ForEach-Object {
        New-Item -ItemType HardLink -Path (Join-Path $rtView $_.FullName.Substring($rtSrc.Length)) -Target $_.FullName | Out-Null }

    # ---- 4. 策略：受管程序钉路径和哈希（槽位 0 公共路径 + 槽位 1 视图）。正式策略不带 testMode，出口端点用 Guard 默认值。 ----
    Write-Host '[安装] 生成策略'
    function Program-Entry([string]$Role, [string]$Rel, [int]$Slot = 0)
    {
        $path = Join-Path $Root $Rel
        $entry = [ordered]@{ role = $Role; path = $path; sha256 = (Get-FileHash $path -Algorithm SHA256).Hash.ToLowerInvariant() }
        if ($Slot -gt 0) { $entry.slot = $Slot }
        $entry
    }
    $programs = @(
        (Program-Entry 'Browser' 'runtime\webview2\msedgewebview2.exe'),
        (Program-Entry 'Browser' 'views\1\webview2\msedgewebview2.exe' 1),
        (Program-Entry 'BrowserHost' 'app\browser\AirLite.Browser.exe'),
        (Program-Entry 'Console' 'app\AirLite.exe')
    )
    if ($MihomoExe)
    {
        $programs += (Program-Entry 'Mihomo' 'bin\mihomo\mihomo.exe')
        $programs += (Program-Entry 'Mihomo' 'views\1\mihomo.exe' 1)
    }
    if ($CpaExe) { $programs += (Program-Entry 'Cpa' 'bin\cpa\cli-proxy-api.exe') }
    $policy = [ordered]@{
        version           = 'airlite-safety/1'
        programs          = $programs
        reservations      = @(@{ role = 'Mihomo'; low = 7900; high = 7999 })
        userSid           = $userSid
        dataDir           = (Join-Path $Root 'Data')
        browserRuntimeDir = (Join-Path $Root 'runtime\webview2')
    }
    if ($TestPolicy)
    {
        # 验收用：片段的顶层字段覆盖/追加到策略。
        $frag = Get-Content $TestPolicy -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($prop in $frag.PSObject.Properties) { $policy[$prop.Name] = $prop.Value }
        Write-Host "  已合并测试策略：$TestPolicy（字段：$(($frag.PSObject.Properties.Name) -join '、')）"
    }
    [IO.File]::WriteAllText((Join-Path $Root 'app\guard-policy.json'), ($policy | ConvertTo-Json -Depth 6),
        (New-Object Text.UTF8Encoding($false)))

    # ---- 5. 权限：程序目录只有 SYSTEM/管理员可写；Data 给当前用户修改权限。 ----
    Write-Host '[安装] 设置权限'
    $acl = Invoke-Tool 'icacls.exe' @($Root, '/inheritance:r', '/grant:r', '*S-1-5-18:(OI)(CI)F',
        '*S-1-5-32-544:(OI)(CI)F', '*S-1-5-32-545:(OI)(CI)RX')
    if ($acl.Exit -ne 0) { throw "icacls 失败：$($acl.Output)" }
    $acl = Invoke-Tool 'icacls.exe' @((Join-Path $Root 'Data'), '/grant', "*$($userSid):(OI)(CI)M")
    if ($acl.Exit -ne 0) { throw "icacls Data 失败：$($acl.Output)" }
    # WebView2 固定版 120 起，Windows 10 上渲染进程跑在 AppContainer 里，要给"所有应用程序包"读权限，否则页面白屏崩溃
    # （微软分发文档"Fixed Version"一节）。只给运行时和视图目录，不给 Data。Windows 11 上多给也无害。
    foreach ($d in 'runtime', 'views')
    {
        $acl = Invoke-Tool 'icacls.exe' @((Join-Path $Root $d), '/grant', '*S-1-15-2-1:(OI)(CI)RX', '*S-1-15-2-2:(OI)(CI)RX')
        if ($acl.Exit -ne 0) { throw "icacls $d 失败：$($acl.Output)" }
    }

    # ---- 6. 持久规则 + 服务（LocalSystem、依赖 BFE、崩溃重启）。 ----
    Write-Host '[安装] install-rules 和服务'
    $guard = Join-Path $Root 'app\AirLite.Guard.exe'
    $ir = Invoke-Tool $guard @('install-rules')
    Write-Host "  install-rules：$($ir.Output)"
    if ($ir.Exit -ne 0) { throw "install-rules 退出码 $($ir.Exit)" }
    New-Service -Name $ServiceName -BinaryPathName "`"$guard`" service" -StartupType Automatic `
        -DependsOn 'BFE' -DisplayName 'AirLite Guard' | Out-Null
    $fail = Invoke-Tool 'sc.exe' @('failure', $ServiceName, 'reset=', '86400', 'actions=', 'restart/0/restart/0/restart/0')
    if ($fail.Exit -ne 0) { throw "sc failure 失败：$($fail.Output)" }

    # ---- 7. 开始菜单和桌面快捷方式（都在公共位置）+ 卸载项（HKLM，只写 AirLite 自己的键）。 ----
    Write-Host '[安装] 快捷方式和卸载项'
    New-Item -ItemType Directory -Force -Path $StartMenuDir | Out-Null
    $shell = New-Object -ComObject WScript.Shell
    foreach ($path in (Join-Path $StartMenuDir 'AirLite.lnk'), $DesktopLnk)
    {
        $lnk = $shell.CreateShortcut($path)
        $lnk.TargetPath = Join-Path $Root 'app\AirLite.exe'
        $lnk.WorkingDirectory = Join-Path $Root 'app'
        $lnk.IconLocation = (Join-Path $Root 'app\AirLite.exe') + ',0'
        $lnk.Description = 'AirLite'
        $lnk.Save()
    }
    if (-not (Test-Path $DesktopLnk)) { throw "桌面快捷方式没建出来：$DesktopLnk" }
    New-Item -Path $UninstallKey -Force | Out-Null
    $uninstallCmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $Root 'uninstall.ps1')`" -Root `"$Root`""
    $ver = (Get-Item (Join-Path $Root 'app\AirLite.exe')).VersionInfo.ProductVersion
    $values = [ordered]@{
        DisplayName = 'AirLite'; DisplayVersion = "$ver"; Publisher = 'AirLite'; InstallLocation = $Root
        DisplayIcon = (Join-Path $Root 'app\AirLite.exe'); UninstallString = $uninstallCmd
    }
    foreach ($k in $values.Keys) { New-ItemProperty -Path $UninstallKey -Name $k -Value $values[$k] -PropertyType String -Force | Out-Null }
    New-ItemProperty -Path $UninstallKey -Name 'NoModify' -Value 1 -PropertyType DWord -Force | Out-Null
    New-ItemProperty -Path $UninstallKey -Name 'NoRepair' -Value 1 -PropertyType DWord -Force | Out-Null

    # ---- 8. 启动服务并核对在跑（等几秒再看一次，排除启动即崩）。 ----
    Write-Host '[安装] 启动服务'
    Start-Service $ServiceName
    Start-Sleep -Seconds 3
    $status = (Get-Service $ServiceName).Status
    if ($status -ne 'Running') { throw "服务没在运行：$status" }

    Write-Host "安装完成：$Root；服务 $ServiceName 运行中。卸载：$(Join-Path $Root 'uninstall.ps1')（或“应用和功能”）。"
    $code = 0
}
catch
{
    Write-Host "安装失败：$($_.Exception.Message)"
    $code = 1
    if ($touched)
    {
        Write-Host '[回滚] 调用 uninstall.ps1'
        $fallback = Join-Path $PublishDir 'AirLite.Guard.exe'
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $UninstallScript -Root $Root -FallbackGuard $fallback | Out-Host
        if ($LASTEXITCODE -ne 0)
        {
            Write-Host "回滚后仍有残留（卸载脚本退出码 $LASTEXITCODE），见上面清单。"
            $code = 3
        }
        else { Write-Host '已回滚，系统已恢复。' }
    }
}
exit $code
