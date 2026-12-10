# airlock-restore-auths.ps1 — 解开 AirLite 生成的反代回退包（ALP1），把授权文件放回指定目录（05 §6.4）。PowerShell 5.1 可用。
# 用法：K（base64）从标准输入给：
#   <K> | powershell -NoProfile -ExecutionPolicy Bypass -File airlock-restore-auths.ps1 -Bundle <包> -OutDir <AirLock 的 CPA\auths>
# 先验 tag 再解密；只写 auths/*.json，文件名不许带路径。已有同名文件先改名为 .bak-<时间>。

param(
    [Parameter(Mandatory = $true)][string]$Bundle,   # 回退包
    [Parameter(Mandatory = $true)][string]$OutDir    # 写到哪
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'airlock-export-profile.ps1') -LibraryOnly   # 复用加解密函数

$key = Read-KeyFromStdin   # K
$plain = $null             # zip 明文
try {
    $plain = Unprotect-Bundle ([IO.File]::ReadAllBytes($Bundle)) $key
    $zip = New-Object IO.Compression.ZipArchive((New-Object IO.MemoryStream (, $plain)), [IO.Compression.ZipArchiveMode]::Read)   # zip
    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'   # 备份后缀
    $written = @()   # 写出的文件
    foreach ($entry in $zip.Entries) {
        if ($entry.FullName -notmatch '^auths/([^/\\]+\.json)$') { continue }
        $name = $Matches[1]   # 文件名
        $target = Join-Path $OutDir $name   # 目标
        if (Test-Path $target) { Rename-Item -LiteralPath $target -NewName "$name.bak-$stamp" }
        $stream = $entry.Open()   # 内容
        $buffer = New-Object IO.MemoryStream
        try { $stream.CopyTo($buffer) } finally { $stream.Dispose() }
        [IO.File]::WriteAllBytes($target, $buffer.ToArray())
        $written += $name
    }
    $zip.Dispose()
    Write-Output (ConvertTo-Json @{ ok = $true; files = @($written) } -Compress)
} finally {
    if ($plain) { [Array]::Clear($plain, 0, $plain.Length) }
    [Array]::Clear($key, 0, $key.Length)
}
