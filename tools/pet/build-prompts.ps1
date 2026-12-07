# 由 docs/16-pet-video-prompts.md 生成 docs/pet-prompts-all.txt
# 用途：把 A + B + C + D 拼成可直接整段复制的提示词，避免在豆包里手工拼四段。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$docPath = Join-Path $root 'docs\16-pet-video-prompts.md'
$outPath = Join-Path $root 'docs\pet-prompts-all.txt'

# docs/ 已收敛到 01–06，提示词源文档不再随仓库发布。缺源文件时给出可读的失败，
# 而不是让 Get-Content 抛一串路径错误。
if (-not (Test-Path -LiteralPath $docPath)) {
    Write-Host ("PROMPTS_SOURCE_MISSING " + $docPath)
    Write-Host "把桌宠提示词源文档放回 docs\16-pet-video-prompts.md 后重试；或直接从 docs/04 §11.4 的素材说明里取用。"
    exit 2
}

$lines = Get-Content -LiteralPath $docPath -Encoding UTF8

# 取指定标题后的第一个代码块
function Get-Fence([string]$afterPattern) {
    $hit = $false
    $buf = New-Object System.Collections.Generic.List[string]
    $inFence = $false
    foreach ($l in $lines) {
        if (-not $hit) { if ($l -match $afterPattern) { $hit = $true }; continue }
        if ($l -match '^```') {
            if (-not $inFence) { $inFence = $true; continue }
            else { break }
        }
        if ($inFence) { $buf.Add($l) }
    }
    return ($buf -join "`n")
}

$A = Get-Fence '^### 3\.1'
$D = Get-Fence '^### 3\.3'
if (-not $A) { throw 'A 段未取到' }
if (-not $D) { throw 'D 段未取到' }

$C1 = '结尾 0.3 秒保持当前姿态稳定，不做回正动作。'
$C2 = '首尾姿态一致，可无缝循环，节奏均匀，没有起势和收势。'
$C3 = '结尾停在与目标姿态一致的位置，并保持 0.3 秒不动。'

$entries = New-Object System.Collections.Generic.List[object]
$cur = $null
$inBody = $false
$body = New-Object System.Collections.Generic.List[string]
foreach ($l in $lines) {
    if ($l -match '^\*\*((S|C|W|B|M|L|F|P)[0-9]+[^*]*)\*\*(.*)$') {
        if ($cur -and $body.Count -gt 0) { $cur.Body = ($body -join "`n"); $entries.Add($cur) }
        $title = $matches[1].Trim()
        $rest = $matches[3]
        $cur = [pscustomobject]@{
            Title = $title
            Loop  = $rest -match '循环'
            Trans = $rest -match '过渡'
            Ten   = $rest -match '10s'
            Star  = $rest -match '★'
            Body  = ''
        }
        $body = New-Object System.Collections.Generic.List[string]
        $inBody = $false
        continue
    }
    if ($cur) {
        if ($l -match '^```') { $inBody = -not $inBody; continue }
        if ($inBody) { $body.Add($l) }
    }
}
if ($cur -and $body.Count -gt 0) { $cur.Body = ($body -join "`n"); $entries.Add($cur) }

if ($entries.Count -ne 107) { throw "条目数不是 107，实际 $($entries.Count)" }

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('桌宠豆包提示词（自动生成，勿手改）')
[void]$sb.AppendLine('源文件：docs/16-pet-video-prompts.md')
[void]$sb.AppendLine('用法：找到动作名，把标题下面那一整段（主体锁 + 动作 + 收尾 + 负向）复制到豆包；参数按 16 §2 设。')
[void]$sb.AppendLine(('=' * 60))
foreach ($e in $entries) {
    $c = if ($e.Loop) { $C2 } elseif ($e.Trans) { $C3 } else { $C1 }
    $tags = @()
    if ($e.Star) { $tags += '首批' }
    if ($e.Ten) { $tags += '10s' }
    if ($e.Loop) { $tags += '循环' }
    $tagText = if ($tags.Count) { '（' + ($tags -join ' / ') + '）' } else { '' }
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('■ ' + $e.Title + $tagText)
    [void]$sb.AppendLine('')
    $bodyA = $A
    if ($e.Title -match '跃动|庆祝|抓碎|重力') {
        $bodyA = $A.Replace('双爪落点固定，全程不左右移动、不前后走动、不缩放','起跳与落点都在同一位置，全程不左右移动、不前后走动、不缩放')
    } elseif ($e.Title -match '拖拽|秋千') {
        $bodyA = $A.Replace('双爪落点固定，全程不左右移动、不前后走动、不缩放','悬空位置固定、不上下漂，全程不左右移动、不前后走动、不缩放')
    }
    [void]$sb.AppendLine($bodyA)
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine($e.Body.Trim())
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine($c)
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('负向：' + $D)
    [void]$sb.AppendLine(('-' * 60))
}
[System.IO.File]::WriteAllText($outPath, $sb.ToString(), (New-Object System.Text.UTF8Encoding($false)))
"entries: $($entries.Count)"
"out: $outPath"
"size: $((Get-Item -LiteralPath $outPath).Length) bytes"