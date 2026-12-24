#Requires -Version 5.1

$ErrorActionPreference = 'Stop'
$docs = Join-Path $PSScriptRoot 'docs'
$output = Join-Path $PSScriptRoot '.handbuch-vorschau'

function Read-Fields([string]$text) {
    $fields = @{}
    foreach ($line in $text -split '\r?\n') {
        if ($line -match '^(\w+):\s*(.+)$') {
            $fields[$Matches[1]] = $Matches[2].Trim('"')
        }
    }
    return $fields
}

function Convert-HandbookMarkdown([string]$text) {
    if (Get-Command ConvertFrom-Markdown -ErrorAction SilentlyContinue) {
        return (ConvertFrom-Markdown -InputObject $text).Html
    }

    # Windows PowerShell 5.1: Markdown elements used in docs.
    $text = [Net.WebUtility]::HtmlEncode($text)
    $text = $text.Replace('&lt;br&gt;', '<br>')
    $text = $text -replace '\*\*(.+?)\*\*', '<strong>$1</strong>'
    $text = $text -replace '!\[([^\]]*)\]\(([^)]+)\)', '<img src="$2" alt="$1">'
    $text = $text -replace '\x60([^\x60]+)\x60', '<code>$1</code>'
    $text = $text -replace '\[([^\]]+)\]\(([^)]+)\)', '<a href="$2">$1</a>'
    $blocks = foreach ($block in $text.Trim() -split '(?:\r?\n\s*){2,}') {
        if ($block -match '^## (.+)$') {
            "<h2>$($Matches[1])</h2>"
        } elseif ($block -match '^(-|\d+\.) ') {
            $tag = if ($block.StartsWith('-')) { 'ul' } else { 'ol' }
            $items = $block -replace '(?m)^(?:-|\d+\.) (.+)$', '<li>$1</li>'
            "<$tag>$items</$tag>"
        } else {
            "<p>$block</p>"
        }
    }
    return $blocks -join "`n"
}

$site = Read-Fields (Get-Content "$docs/_config.yml" -Raw -Encoding UTF8)
$layout = Get-Content "$docs/_layouts/handbuch.html" -Raw -Encoding UTF8
$layout = $layout.Replace("{{ site.lang | default: 'de' | escape }}", $site.lang)
$layout = $layout.Replace('{{ site.title | escape }}', [Net.WebUtility]::HtmlEncode($site.title))
$layout = $layout.Replace('{{ site.version | escape }}', [Net.WebUtility]::HtmlEncode($site.version))

$pages = @{}
foreach ($file in Get-ChildItem $docs -Filter '*.md' -File) {
    $parts = (Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8) -split '(?m)^---\r?\n', 3
    $page = Read-Fields $parts[1]
    $page.Body = $parts[2]
    $page.File = "$($file.BaseName).html"
    $pages[$page.permalink] = $page
}

$navigation = Get-Content "$docs/_data/navigation.yml" -Encoding UTF8
function Get-Navigation([string]$currentUrl) {
    $html = '<nav class="chapter-nav" aria-label="Handbuchkapitel">'
    foreach ($line in $navigation) {
        if ($line -match '^- title: (.+)$') {
            if ($html.EndsWith('</li>')) { $html += '</ul></div>' }
            $group = [Net.WebUtility]::HtmlEncode($Matches[1])
            $html += "<div class='chapter-group'><p class='chapter-group-title'>$group</p><ul>"
        }
        if ($line -match '^    - title: (.+)$') {
            $label = [Net.WebUtility]::HtmlEncode($Matches[1])
        }
        if ($line -match '^      url: (.+)$') {
            $url = $Matches[1]
            $active = if ($url -eq $currentUrl) { ' aria-current="page"' }
            $html += "<li><a href='$($pages[$url].File)'$active>$label</a></li>"
        }
    }
    return "$html</ul></div></nav>"
}

function Resolve-HandbookLinks([string]$text) {
    return [regex]::Replace($text, "\{\{ '(/[^']*?)' \| relative_url \}\}", {
        param($match)
        $url = $match.Groups[1].Value
        if ($url.StartsWith('/assets/')) { return $url.TrimStart('/') }
        if (!$pages.ContainsKey($url)) { throw "Unbekannter Handbuchlink: $url" }
        return $pages[$url].File
    })
}

New-Item -ItemType Directory -Path $output -Force | Out-Null
Copy-Item "$docs/assets" $output -Recurse -Force
foreach ($page in $pages.Values) {
    $html = $layout.Replace('{% include navigation.html %}', (Get-Navigation $page.permalink))
    $html = $html.Replace('{{ page.title | escape }}', [Net.WebUtility]::HtmlEncode($page.title))
    if (!$page.description) {
        $html = $html -replace '{% if page.description %}.*?{% endif %}', ''
    }
    $html = $html.Replace('{% if page.description %}', '').Replace('{% endif %}', '')
    $html = $html.Replace('{{ page.description | escape }}', [Net.WebUtility]::HtmlEncode($page.description))
    $html = (Resolve-HandbookLinks $html).Replace('{{ content }}',
        (Convert-HandbookMarkdown (Resolve-HandbookLinks $page.Body)))
    Set-Content -LiteralPath (Join-Path $output $page.File) -Value $html -Encoding utf8
}

$start = Join-Path $output $pages['/'].File
Write-Host "Handbuchvorschau: $start"
Start-Process $start
