# 生成 AirLite 安装包 AirLite-Setup-<版本>.exe 和对应的 .sha256（本地和 GitHub Actions 共用，不需要管理员）。
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File tools\setup\build-setup.ps1 -Version 0.3.0 [-Out <目录>] [-Dotnet <dotnet.exe>]
# 做的事：
#   1. 按 install.ps1 同样的参数发布 Guard、界面、浏览器（版本号用 -Version）。
#   2. 按 tools\setup\deps.json 下载 Mihomo、CLIProxyAPI（固定版本，核对 SHA-256）；WebView2 运行时太大，不打进包，安装时再下载并核对。
#   3. 连同 tools\install 的脚本、LICENSE、第三方说明打成 payload.zip，追加到安装器外壳末尾：
#      [外壳 exe][payload.zip][SHA-256 32 字节][长度 8 字节小端][魔数 AIRLSET1]
#   4. 用生成的安装包跑一次 --verify 自检（无界面，设 __COMPAT_LAYER=RunAsInvoker 免 UAC）。
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Out,
    [string]$Dotnet,
    [string]$DepsCache = (Join-Path $env:TEMP 'airlite-setup-deps')
)
$ErrorActionPreference = 'Stop'
$Utf8 = New-Object Text.UTF8Encoding($false)
[Console]::OutputEncoding = $Utf8
Add-Type -AssemblyName System.IO.Compression.FileSystem
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path  # 仓库根目录
if (-not $Out) { $Out = Join-Path $RepoRoot 'artifacts' }
if (-not $Dotnet) { $Dotnet = if ($env:AIRLITE_DOTNET) { $env:AIRLITE_DOTNET } else { (Get-Command dotnet -ErrorAction Stop).Source } }
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "版本号要写成 主.次.修订，例如 0.3.0：$Version" }
$Deps = Get-Content (Join-Path $PSScriptRoot 'deps.json') -Raw -Encoding UTF8 | ConvertFrom-Json  # 第三方清单
$Stage = Join-Path $Out 'payload'  # 内容包暂存目录
$Name = "AirLite-Setup-$Version.exe"  # 安装包文件名

# 运行 dotnet，失败就停。
function Invoke-Dotnet([string[]]$Arguments)
{
    & $Dotnet @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) 失败：$($Arguments -join ' ')" }
}

# 文件的 SHA-256（小写）。
function Get-Sha256([string]$Path) { return (Get-FileHash $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

# 下载一个第三方 zip 到缓存（已有且哈希对就不重下），核对后取出指定文件。
function Get-DepZip($Dep, [string]$Entry, [string]$Target)
{
    New-Item -ItemType Directory -Force -Path $DepsCache | Out-Null
    $zip = Join-Path $DepsCache (Split-Path $Dep.url -Leaf)
    if (-not (Test-Path $zip) -or (Get-Sha256 $zip) -ne $Dep.sha256)
    {
        Write-Host "[打包] 下载 $($Dep.url)"
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        (New-Object Net.WebClient).DownloadFile($Dep.url, $zip)
    }
    $actual = Get-Sha256 $zip
    if ($actual -ne $Dep.sha256) { throw "SHA-256 不一致：$zip 实际 $actual，清单 $($Dep.sha256)" }
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try
    {
        $item = $archive.Entries | Where-Object { $_.FullName -eq $Entry } | Select-Object -First 1
        if (-not $item) { throw "$zip 里没有 $Entry" }
        New-Item -ItemType Directory -Force -Path (Split-Path $Target) | Out-Null
        [IO.Compression.ZipFileExtensions]::ExtractToFile($item, $Target, $true)
    }
    finally { $archive.Dispose() }
}

# 公开仓库里 LICENSE 等在根目录；私有工作区里在 tools\public-template。
function Find-RepoDoc([string]$Name)
{
    foreach ($p in (Join-Path $RepoRoot $Name), (Join-Path $RepoRoot "tools\public-template\$Name"))
    {
        if (Test-Path $p) { return $p }
    }
    throw "找不到 $Name"
}

# ---- 1. 清空暂存，发布三个程序 ----
if (Test-Path $Stage) { Remove-Item $Stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Stage | Out-Null
$publish = Join-Path $Stage 'publish'
$common = @('-c', 'Release', '-r', 'win-x64', "-p:Version=$Version", '-p:NuGetAudit=false', '-nologo', '-v', 'q')
foreach ($p in 'src\Airlite.Guard\Airlite.Guard.csproj', 'src\Airlite.Console\Airlite.Console.csproj')
{
    Write-Host "[打包] 发布 $p"
    Invoke-Dotnet (@('publish', (Join-Path $RepoRoot $p), '--self-contained', '-p:PublishSingleFile=true', '-o', $publish) + $common)
}
Write-Host '[打包] 发布 src\Airlite.Browser'
Invoke-Dotnet (@('publish', (Join-Path $RepoRoot 'src\Airlite.Browser\Airlite.Browser.csproj'), '-p:SelfContained=true',
    '-o', (Join-Path $publish 'browser')) + $common)
foreach ($f in 'AirLite.Guard.exe', 'AirLite.exe', 'PresentationNative_cor3.dll', 'browser\AirLite.Browser.exe')
{
    if (-not (Test-Path (Join-Path $publish $f))) { throw "发布结果里缺 $f" }
}
Get-ChildItem $publish -Recurse -Filter *.pdb | Remove-Item -Force

# ---- 2. 第三方程序、安装脚本、许可证 ----
Get-DepZip $Deps.mihomo $Deps.mihomo.entry (Join-Path $Stage 'bin\mihomo.exe')
Get-DepZip $Deps.cpa $Deps.cpa.entry (Join-Path $Stage 'bin\cli-proxy-api.exe')
Get-DepZip $Deps.cpa 'LICENSE' (Join-Path $Stage 'licenses\CLIProxyAPI-LICENSE.txt')
New-Item -ItemType Directory -Force -Path (Join-Path $Stage 'tools\install') | Out-Null
foreach ($s in 'install.ps1', 'upgrade.ps1', 'uninstall.ps1', 'views.ps1')
{
    Copy-Item (Join-Path $RepoRoot "tools\install\$s") (Join-Path $Stage "tools\install\$s")
}
Copy-Item (Find-RepoDoc 'LICENSE') (Join-Path $Stage 'LICENSE')
Copy-Item (Find-RepoDoc 'THIRD-PARTY-NOTICES.md') (Join-Path $Stage 'THIRD-PARTY-NOTICES.md')
$setupJson = [ordered]@{ version = $Version; deps = $Deps }
[IO.File]::WriteAllText((Join-Path $Stage 'setup.json'), ($setupJson | ConvertTo-Json -Depth 5), $Utf8)

# ---- 3. 打 zip，发布外壳，拼成安装包 ----
$zip = Join-Path $Out 'payload.zip'
if (Test-Path $zip) { Remove-Item $zip -Force }
Write-Host '[打包] 压缩内容包'
[IO.Compression.ZipFile]::CreateFromDirectory($Stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
$stub = Join-Path $Out 'stub'
Write-Host '[打包] 发布安装器外壳'
Invoke-Dotnet (@('publish', (Join-Path $PSScriptRoot 'AirLite.Setup.csproj'), '-o', $stub) + $common)

$setup = Join-Path $Out $Name
$payloadHash = [Security.Cryptography.SHA256]::Create().ComputeHash([IO.File]::ReadAllBytes($zip))
$output = [IO.File]::Create($setup)
try
{
    foreach ($part in (Join-Path $stub 'AirLite.Setup.exe'), $zip)
    {
        $src = [IO.File]::OpenRead($part)
        try { $src.CopyTo($output) } finally { $src.Dispose() }
    }
    $output.Write($payloadHash, 0, 32)
    $output.Write([BitConverter]::GetBytes([long](Get-Item $zip).Length), 0, 8)
    $magic = [Text.Encoding]::ASCII.GetBytes('AIRLSET1')
    $output.Write($magic, 0, 8)
}
finally { $output.Dispose() }
$hash = Get-Sha256 $setup
[IO.File]::WriteAllText("$setup.sha256", "$hash  $Name`n", $Utf8)

# ---- 4. 自检 ----
# 安装包 manifest 要求管理员；自检只读文件，用 RunAsInvoker 让它在当前身份下直接跑，不弹 UAC。
$env:__COMPAT_LAYER = 'RunAsInvoker'
try { & $setup --verify --quiet | Out-Host } finally { Remove-Item Env:\__COMPAT_LAYER -ErrorAction SilentlyContinue }
if ($LASTEXITCODE -ne 0) { throw "安装包自检失败（--verify 退出码 $LASTEXITCODE）" }
Write-Host ("[打包] 完成：{0}（{1:N1} MB）SHA-256 {2}" -f $setup, ((Get-Item $setup).Length / 1MB), $hash)
