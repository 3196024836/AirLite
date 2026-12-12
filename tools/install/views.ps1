# 新装和升级共用：预建路径，不预启动进程。所有槽位使用相同的签名文件。
$ViewCount = 8

function Build-Views([string]$Root)
{
    $rtSrc = Join-Path $Root 'runtime\webview2'
    $mihomo = Join-Path $Root 'bin\mihomo\mihomo.exe'
    $entries = @(Get-ChildItem -LiteralPath $rtSrc -Recurse -Force -ErrorAction Stop)
    if (@($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count)
    { throw 'WebView2 运行时含有目录链接，无法安全创建隔离视图。' }
    foreach ($slot in 1..$ViewCount)
    {
        $view = Join-Path $Root "views\$slot"
        $rtView = Join-Path $view 'webview2'
        New-Item -ItemType Directory -Force -Path $rtView | Out-Null
        if (Test-Path -LiteralPath $mihomo) { New-Item -ItemType HardLink -Path (Join-Path $view 'mihomo.exe') -Target $mihomo | Out-Null }
        foreach ($entry in $entries)
        {
            $target = Join-Path $rtView $entry.FullName.Substring($rtSrc.Length)
            if ($entry.PSIsContainer) { New-Item -ItemType Directory -Force -Path $target | Out-Null }
            else { New-Item -ItemType HardLink -Path $target -Target $entry.FullName | Out-Null }
        }
    }
}

function Expand-ViewPrograms([string]$Root, [object[]]$Programs)
{
    foreach ($program in $Programs)
    {
        if ($program.PSObject.Properties['slot'] -and $program.slot -gt 0) { continue }
        $program
        if ($program.role -notin 'Browser', 'Mihomo') { continue }
        $file = if ($program.role -eq 'Browser') { 'webview2\msedgewebview2.exe' } else { 'mihomo.exe' }
        foreach ($slot in 1..$ViewCount)
        {
            $path = Join-Path $Root "views\$slot\$file"
            if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "槽位文件不存在：$path" }
            [pscustomobject]@{ role = $program.role; path = $path; sha256 = $program.sha256; slot = $slot }
        }
    }
}
