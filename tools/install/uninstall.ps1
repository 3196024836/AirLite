# AirLite 正式卸载（管理员）：停服务 → uninstall-rules → 查 WFP 残留 → 删服务 → 删快捷方式和卸载项 → 删安装目录。
# 只动 AirLite 自己的东西：服务 AirLiteGuard、AirLite 名下的 WFP 对象、开始菜单 AirLite 文件夹、公共桌面 AirLite.lnk（目标须在安装目录里）、HKLM 卸载项 AirLite、安装目录（必须带标记文件）。
# 退出码：0 干净 / 2 不是管理员（没动任何东西）/ 3 有残留（逐条写在输出里）。
# 用法（管理员 PowerShell）：
#   powershell -NoProfile -ExecutionPolicy Bypass -File <仓库目录>\tools\install\uninstall.ps1 [-KeepData]
# -KeepData：保留 Data 目录（其余全删，标记文件也保留，目录还在不算残留）。
# -FallbackGuard：安装目录里的 Guard 不在时，用这份 Guard 按固定 GUID 清扫 WFP（安装回滚用）。
param(
    [string]$Root,
    [switch]$KeepData,
    [string]$FallbackGuard,
    [switch]$Relaunched  # 内部用：已从临时副本重启
)
$ErrorActionPreference = 'Stop'
if (-not $Root)  # 没给就找已装位置：卸载项里的 InstallLocation，没有就用默认目录
{
    $Root = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AirLite' -ErrorAction SilentlyContinue).InstallLocation
    if (-not $Root) { $Root = Join-Path $env:ProgramFiles 'AirLite' }
}
# 输出统一用 UTF-8：被 run-v2-admin.ps1 之类用管道接走时两边按同一编码读写，中文不乱码。
$Utf8 = New-Object Text.UTF8Encoding($false)
[Console]::OutputEncoding = $Utf8
$ServiceName = 'AirLiteGuard'  # 服务名
$Markers = '.airlite-install', '.airlite-stage1-test'  # 安装目录标记（后一个是旧测试安装）
$UninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AirLite'  # “应用和功能”卸载项
$StartMenuDir = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'AirLite'  # 公共开始菜单里的 AirLite 文件夹
$DesktopLnk = Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'AirLite.lnk'  # 公共桌面上的快捷方式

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

if (-not (Test-Admin))
{
    Write-Host '错误：需要管理员 PowerShell。没有做任何改动。'
    exit 2
}

# 卸载脚本通常放在安装目录里，会被自己删掉：先换成临时副本再跑。
$self = $MyInvocation.MyCommand.Path
if (-not $Relaunched -and $self -and $self.StartsWith($Root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase))
{
    $copy = Join-Path $env:TEMP "airlite-uninstall-$PID.ps1"
    Copy-Item $self $copy -Force
    $relArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $copy, '-Root', $Root, '-Relaunched')
    if ($FallbackGuard) { $relArgs += @('-FallbackGuard', $FallbackGuard) }
    if ($KeepData) { $relArgs += '-KeepData' }
    & powershell.exe @relArgs
    $rc = $LASTEXITCODE
    Remove-Item $copy -Force -ErrorAction SilentlyContinue
    exit $rc
}
Set-Location $env:TEMP  # 不让当前目录卡住安装目录

$residue = New-Object System.Collections.Generic.List[string]  # 残留清单
function Step([string]$Name, [scriptblock]$Body)
{
    Write-Host "[卸载] $Name"
    try { & $Body }
    catch
    {
        Write-Host "  失败：$($_.Exception.Message)"
        $residue.Add("步骤失败：${Name}：$($_.Exception.Message)")
    }
}

# 1. 停服务并等它退出。
Step '停服务' {
    if (Get-Service $ServiceName -ErrorAction SilentlyContinue)
    {
        Invoke-Tool 'sc.exe' @('stop', $ServiceName) | Out-Null
        $deadline = (Get-Date).AddSeconds(30)
        while ((Get-Service $ServiceName).Status -ne 'Stopped' -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }
        if ((Get-Service $ServiceName).Status -ne 'Stopped') { throw "服务 30 秒内没停下来：$((Get-Service $ServiceName).Status)" }
    }
    Get-Process 'AirLite.Guard' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}

# 2. 删 WFP 规则：优先用安装目录里的 Guard；它不在了就用兜底 Guard，且不读任何策略，只按固定 GUID 清扫。
Step 'uninstall-rules（删 WFP 规则）' {
    $guard = Join-Path $Root 'app\AirLite.Guard.exe'
    $guardArgs = @('uninstall-rules')
    if (-not (Test-Path $guard))
    {
        $guard = $FallbackGuard
        $guardArgs += @('--policy', (Join-Path $env:TEMP 'airlite-no-policy.json'))
    }
    if ($guard -and (Test-Path $guard))
    {
        $u = Invoke-Tool $guard $guardArgs
        Write-Host "  $($u.Output)"
        if ($u.Exit -ne 0) { $residue.Add("uninstall-rules 退出码 $($u.Exit)：$($u.Output)") }
    }
    else
    {
        $residue.Add('找不到 AirLite.Guard.exe（安装目录和兜底路径都没有），WFP 规则未按键删除，只能靠下面的 netsh 核对')
    }
}

# 3. 导出 WFP 过滤器和开机过滤器，查 AirLite 残留。
Step '查 WFP 残留（netsh wfp show filters，含开机过滤器）' {
    $wfp = Get-WfpAirLiteCount
    if ($null -eq $wfp) { $residue.Add('无法导出 WFP 过滤器（netsh 失败），残留未核对') }
    elseif ($wfp.Total -ne 0) { $residue.Add("WFP 里还有 $($wfp.Total) 条 AirLite 过滤器（其中开机 $($wfp.Boot) 条）") }
}

# 4. 删服务，确认查询返回 1060（不存在）。
Step '删服务' {
    if (Get-Service $ServiceName -ErrorAction SilentlyContinue) { Invoke-Tool 'sc.exe' @('delete', $ServiceName) | Out-Null }
    $q = Invoke-Tool 'sc.exe' @('query', $ServiceName)
    if ($q.Exit -ne 1060) { $residue.Add("服务 $ServiceName 还在（sc query 退出码 $($q.Exit)；若显示已标记为删除，重启后消失）") }
}

# 5. 删开始菜单和桌面快捷方式、“应用和功能”卸载项。
Step '删桌面快捷方式' {
    if (Test-Path $DesktopLnk)
    {
        # 只删指向本安装目录的（不碰别人恰好同名的快捷方式）
        $target = (New-Object -ComObject WScript.Shell).CreateShortcut($DesktopLnk).TargetPath  # 快捷方式目标
        $mine = $target.StartsWith((Join-Path $Root '\'), [StringComparison]::OrdinalIgnoreCase)  # 是不是本安装建的
        if ($mine) { Remove-Item $DesktopLnk -Force }
        if (Test-Path $DesktopLnk)
        {
            $why = if ($mine) { '删除失败' } else { "目标不在安装目录（$target），没删" }  # 原因
            $residue.Add("桌面快捷方式还在：$DesktopLnk（$why）")
        }
    }
}
Step '删开始菜单快捷方式' {
    if (Test-Path $StartMenuDir)
    {
        Remove-Item (Join-Path $StartMenuDir 'AirLite.lnk') -Force -ErrorAction SilentlyContinue
        if (@(Get-ChildItem $StartMenuDir -Force).Count -eq 0) { Remove-Item $StartMenuDir -Force }
        if (Test-Path $StartMenuDir) { $residue.Add("开始菜单文件夹里还有别的文件，没删：$StartMenuDir") }
    }
}
Step '删卸载项' {
    if (Test-Path $UninstallKey) { Remove-Item $UninstallKey -Recurse -Force }
    if (Test-Path $UninstallKey) { $residue.Add("卸载项还在：$UninstallKey") }
}

# 6. 删安装目录：只删带标记文件的；-KeepData 时保留 Data 和标记。
Step '删安装目录' {
    if (Test-Path $Root)
    {
        $marked = $false
        foreach ($m in $Markers) { if (Test-Path (Join-Path $Root $m)) { $marked = $true } }
        if (-not $marked)
        {
            $residue.Add("目录没有 AirLite 标记文件，未删除：$Root")
        }
        else
        {
            # 要删的顶层项：-KeepData 时跳过 Data 和标记文件，否则是整个目录。
            $targets = if ($KeepData) { @(Get-ChildItem $Root -Force | Where-Object { $_.Name -ne 'Data' -and $Markers -notcontains $_.Name } |
                    ForEach-Object { $_.FullName }) } else { @($Root) }
            # Guard 的私有目录（Data\relay、Data\vault 等）ACL 只给 SYSTEM，管理员直接删会被拒：先把所有权收归 Administrators 再授完全控制。
            foreach ($t in $targets)
            {
                Invoke-Tool 'takeown.exe' @('/F', $t, '/R', '/A', '/D', 'Y') | Out-Null
                Invoke-Tool 'icacls.exe' @($t, '/grant', '*S-1-5-32-544:(OI)(CI)F', '/T', '/C', '/Q') | Out-Null
            }
            $left = @()
            for ($try = 0; $try -lt 2; $try++)
            {
                if ($try -gt 0) { Start-Sleep -Seconds 2 }
                foreach ($t in $targets) { Remove-Item -LiteralPath $t -Recurse -Force -ErrorAction SilentlyContinue }
                $left = @($targets | Where-Object { Test-Path -LiteralPath $_ })
                if ($left.Count -eq 0) { break }
            }
            if ($left.Count -ne 0)
            {
                # 列出前几个删不掉的文件，便于查是被占用还是权限。
                $stuck = @($left | ForEach-Object { if (Test-Path -LiteralPath $_ -PathType Container) { Get-ChildItem -LiteralPath $_ -Recurse -Force -File -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName } } else { $_ } } |
                        Select-Object -First 5)
                $residue.Add("安装目录没删干净：$Root；剩下的例如：$($stuck -join '；')")
            }
        }
    }
}

if ($residue.Count -eq 0)
{
    Write-Host $(if ($KeepData) { "卸载干净（已保留 $Root\Data）。" } else { '卸载干净。' })
    exit 0
}
Write-Host "有残留（$($residue.Count) 项）："
$residue | ForEach-Object { Write-Host "  - $_" }
exit 3
