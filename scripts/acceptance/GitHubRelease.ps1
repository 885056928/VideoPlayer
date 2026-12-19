#Requires -Version 7

function Get-GitHubReleasePlan {
    $remote = git remote get-url origin
    if ($LASTEXITCODE -ne 0 -or $remote -notmatch '^(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([\w.-]+/[\w.-]+?)(?:\.git)?/?$') {
        throw '发布需要指向 GitHub 仓库的 origin 远程地址。'
    }
    $repository = $Matches[1]
    $commit = git rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-f]{40}$') { throw '无法读取当前 Git 提交。' }

    $token = $env:GH_TOKEN
    if ([string]::IsNullOrWhiteSpace($token)) { $token = $env:GITHUB_TOKEN }
    if ([string]::IsNullOrWhiteSpace($token)) {
        # 复用该仓库的 Git 凭据，令牌仅通过请求头发送给 GitHub。
        $credential = @('protocol=https', 'host=github.com', "path=$repository.git", '') | git credential fill
        $token = ($credential | Where-Object { $_.StartsWith('password=') } | Select-Object -First 1) -replace '^password=', ''
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($token)) {
            throw '请登录 GitHub 或配置有仓库内容写入权限的 GH_TOKEN。'
        }
    }

    $headers = @{ Authorization = "Bearer $token"; Accept = 'application/vnd.github+json' }
    $api = "https://api.github.com/repos/$repository"
    $target = Invoke-RestMethod -Uri "$api/commits/$commit" -Headers $headers -TimeoutSec 30
    if ($target.sha -ne $commit) { throw '请先将当前提交推送至 GitHub。' }

    # 按数值比较正式版。预发布、草稿和独立标签占用的名称也不能复用。
    $highest = $null
    $reserved = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($kind in @('releases', 'tags')) {
        $page = 1
        do {
            $uri = "$api/$($kind)?per_page=100&page=$page"
            $items = Invoke-RestMethod -Uri $uri -Headers $headers -TimeoutSec 30
            foreach ($item in $items) {
                if ($kind -eq 'tags') {
                    [void]$reserved.Add($item.name)
                    continue
                }
                [void]$reserved.Add($item.tag_name)
                if ($item.draft -or $item.prerelease -or $item.tag_name -notmatch '^v?(\d+\.\d+\.\d+)$') { continue }
                $version = [version]$Matches[1]
                if ($null -eq $highest -or $version -gt $highest) { $highest = $version }
            }
            $page++
        } while ($items.Count -eq 100)
    }

    $next = if ($null -eq $highest) { [version]'1.0.0' } else { $highest }
    $patch = if ($null -eq $highest) { 0 } else { $next.Build + 1 }
    do {
        $number = "$($next.Major).$($next.Minor).$patch"
        $patch++
    } while ($reserved.Contains("v$number"))

    return @{
        Repository = $repository
        Headers = $headers
        Api = $api
        Commit = $commit
        Version = $number
        Tag = "v$number"
    }
}

function Publish-GitHubRelease {
    param(
        [hashtable]$Plan,
        [string]$Executable,
        [string]$Hash
    )

    $headers = $Plan.Headers
    $releases = "$($Plan.Api)/releases"
    $tag = $Plan.Tag
    $size = (Get-Item -LiteralPath $Executable).Length
    $jsonType = 'application/json; charset=utf-8'
    $payload = @{
        tag_name = $tag
        target_commitish = $Plan.Commit
        name = "VideoPlayer $tag · Windows x64"
        body = "下载下方的 **VideoPlayer.exe**，双击即可运行。首次启动会自动解包所需组件。$([Environment]::NewLine)$([Environment]::NewLine)SHA256 $Hash"
        draft = $true
        prerelease = $false
    } | ConvertTo-Json
    $draft = Invoke-RestMethod -Method Post -Uri $releases -Headers $headers -ContentType $jsonType -Body ([Text.Encoding]::UTF8.GetBytes($payload)) -TimeoutSec 60
    if (-not $draft.draft -or $draft.tag_name -ne $tag -or $draft.id -le 0) {
        throw 'GitHub 未返回预期的发布草稿。'
    }

    $releaseUri = "$releases/$($draft.id)"
    $upload = "https://uploads.github.com/repos/$($Plan.Repository)/releases/$($draft.id)/assets?name=VideoPlayer.exe"
    try {
        Write-Host "正在上传 VideoPlayer.exe 到 $($Plan.Repository) $tag"
        $asset = Invoke-RestMethod -Method Post -Uri $upload -Headers $headers -ContentType 'application/octet-stream' -InFile $Executable -TimeoutSec 600
        if ($asset.state -ne 'uploaded' -or $asset.name -cne 'VideoPlayer.exe' -or
            $asset.size -ne $size -or $asset.digest -ne "sha256:$Hash") {
            throw 'GitHub 附件校验失败。'
        }

        # 只在附件完整且校验通过后公开，避免下载到空版本。
        $publish = @{ draft = $false; make_latest = 'true' } | ConvertTo-Json
        $result = Invoke-RestMethod -Method Patch -Uri $releaseUri -Headers $headers -ContentType $jsonType -Body ([Text.Encoding]::UTF8.GetBytes($publish)) -TimeoutSec 60
    } catch {
        $failure = $_
        # 公开请求可能已生效但响应丢失。仅回收本次创建且仍未公开的草稿。
        $result = Invoke-RestMethod -Uri $releaseUri -Headers $headers -TimeoutSec 30
        if ($result.draft -and $result.id -eq $draft.id -and $result.tag_name -eq $tag) {
            Invoke-RestMethod -Method Delete -Uri $releaseUri -Headers $headers -TimeoutSec 30 | Out-Null
            throw $failure
        }
    }

    $files = @($result.assets | Where-Object name -CEQ 'VideoPlayer.exe')
    if ($result.draft -or $result.prerelease -or $result.tag_name -ne $tag -or $files.Count -ne 1 -or
        $files[0].size -ne $size -or $files[0].digest -ne "sha256:$Hash" -or -not $files[0].browser_download_url) {
        throw "无法确认 $tag 的发布结果，请检查 $($Plan.Repository) 的 Releases。"
    }
    Write-Host "发布成功 $($result.html_url)"
    Write-Host "直接下载 $($files[0].browser_download_url)"
}
