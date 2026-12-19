#Requires -Version 7
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$testRoot = Join-Path $root ('artifacts/publish-tests/' + [Guid]::NewGuid().ToString('N'))
$fixture = Join-Path $testRoot '中文 路径'
$publish = Join-Path $fixture 'artifacts/publish'
$entry = Join-Path $publish 'Publish.ps1'
$executable = Join-Path $publish 'VideoPlayer.exe'
foreach ($directory in @('artifacts/publish', 'scripts/acceptance', 'VideoPlayer', 'LICENSES', 'tools')) {
    New-Item -ItemType Directory -Path (Join-Path $fixture $directory) -Force | Out-Null
}
Copy-Item -LiteralPath (Join-Path $root 'artifacts/publish/Publish.ps1') -Destination $entry
Copy-Item -LiteralPath (Join-Path $root 'scripts/acceptance/Publish-Release.ps1') -Destination (Join-Path $fixture 'scripts/acceptance')
Set-Content -LiteralPath (Join-Path $fixture 'VideoPlayer/VideoPlayer.csproj') -Value '<Project />'
Set-Content -LiteralPath (Join-Path $fixture 'VideoPlayer/packages.lock.json') -Value '{}'
Set-Content -LiteralPath (Join-Path $fixture 'LICENSES/README.md') -Value 'license'

$helper = Join-Path $root 'scripts/acceptance/GitHubRelease.ps1'
$testHelper = Join-Path $fixture 'scripts/acceptance/GitHubRelease.ps1'
Copy-Item -LiteralPath $helper -Destination $testHelper
$fakeGitHub = @'
# 隔离所有 Git 和 GitHub 操作。每个子进程代表一次双击发布。
$env:GH_TOKEN = 'fixture-token'
$env:GITHUB_TOKEN = ''
$fakeRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$publishedFile = Join-Path $fakeRoot 'published.txt'
$fakeSha = 'a' * 40
$fakeRelease = $null
$fakeApi = 'https://api.github.com/repos/test-owner/VideoPlayer'

function git {
    $global:LASTEXITCODE = 0
    switch ($args -join ' ') {
        'remote get-url origin' { return 'https://github.com/test-owner/VideoPlayer.git' }
        'rev-parse HEAD' { return $fakeSha }
        default { throw "意外的 git 调用 $args" }
    }
}

function Invoke-RestMethod {
    param($Uri, $Headers, $Method = 'Get', $Body, $ContentType, $InFile, $TimeoutSec)
    if ($Headers.Authorization -ne 'Bearer fixture-token') { throw '发布凭据错误。' }
    $endpoint = "$Method $Uri"
    Add-Content -LiteralPath (Join-Path $fakeRoot 'requests.log') -Value $endpoint
    switch ($endpoint) {
        "Get $fakeApi/commits/$fakeSha" { return @{ sha = $fakeSha } }
        "Get $fakeApi/releases?per_page=100&page=1" {
            $versions = @(
                @{ tag_name = 'v2.1.0'; prerelease = $true },
                @{ tag_name = 'v9.0.0'; draft = $true },
                @{ tag_name = 'v1.0.9' },
                @{ tag_name = 'v1.0.8' }
            )
            if (Test-Path -LiteralPath $publishedFile) {
                $versions += @{ tag_name = [IO.File]::ReadAllText($publishedFile) }
            }
            return $versions
        }
        "Get $fakeApi/tags?per_page=100&page=1" {
            # 在下一页放置已占用的候选标签，确保发布时不会遗漏分页结果。
            return @(1..100 | ForEach-Object { @{ name = "old-$_" } })
        }
        "Get $fakeApi/tags?per_page=100&page=2" { return @(@{ name = 'v1.0.10' }) }
        "Post $fakeApi/releases" {
            $payload = [Text.Encoding]::UTF8.GetString($Body) | ConvertFrom-Json
            if (-not $payload.draft -or $payload.target_commitish -ne $fakeSha -or $payload.prerelease) {
                throw '必须先为当前提交建立发布草稿。'
            }
            $script:fakeRelease = @{
                id = 42; draft = $true; tag_name = $payload.tag_name; target_commitish = $fakeSha
                assets = @(); html_url = 'https://github.com/test-owner/VideoPlayer/releases/42'
            }
            return $fakeRelease
        }
        'Post https://uploads.github.com/repos/test-owner/VideoPlayer/releases/42/assets?name=VideoPlayer.exe' {
            if ($env:PLAYER_TEST_CASE -eq 'upload-failed') { throw '模拟上传失败' }
            $digest = (Get-FileHash -LiteralPath $InFile -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($env:PLAYER_TEST_CASE -eq 'bad-digest') { $digest = 'bad' }
            $asset = @{
                name = 'VideoPlayer.exe'; size = (Get-Item -LiteralPath $InFile).Length
                state = 'uploaded'; digest = "sha256:$digest"; browser_download_url = 'https://example.invalid/VideoPlayer.exe'
            }
            $fakeRelease.assets = @($asset)
            return $asset
        }
        "Get $fakeApi/releases/42" { return $fakeRelease }
        "Patch $fakeApi/releases/42" {
            $payload = [Text.Encoding]::UTF8.GetString($Body) | ConvertFrom-Json
            if ($payload.draft -ne $false -or $payload.make_latest -ne 'true' -or $fakeRelease.assets.Count -ne 1) {
                throw '发布状态不正确。'
            }
            $fakeRelease.draft = $false
            [IO.File]::WriteAllText($publishedFile, $fakeRelease.tag_name)
            if ($env:PLAYER_TEST_CASE -eq 'lost-response') { throw '模拟公开成功后断线' }
            return $fakeRelease
        }
        "Delete $fakeApi/releases/42" {
            if (-not $fakeRelease.draft) { throw '不能删除已发布版本。' }
            $script:fakeRelease = $null
            return
        }
        default { throw "意外的 GitHub 请求 $endpoint" }
    }
}
'@
Add-Content -LiteralPath $testHelper -Value $fakeGitHub -Encoding utf8

# 替换耗时的 SDK 命令，实际执行两个发布入口并检查失败时的旧版本保护。
$fakeSdk = @'
$ErrorActionPreference = 'Stop'
if ((Get-Location).Path -ne (Split-Path -Parent $PSScriptRoot)) { throw '未从项目根目录调用 SDK。' }
$artifacts = $args[[array]::IndexOf($args, '--artifacts-path') + 1]
if ('-p:PublishSingleFile=true' -notin $args) { throw '缺少单文件设置。' }
$version = ($args -like '-p:Version=*')[0] -replace '^-p:Version=', ''
if ($version -notmatch '^\d+\.\d+\.\d+$' -or "-p:FileVersion=$version.0" -notin $args) {
    throw '未将发布版本写入项目及 EXE 文件版本。'
}
if ($args[0] -eq 'restore') {
    if ($env:PLAYER_TEST_CASE -eq 'restore-failed') { exit 22 }
    $obj = Join-Path $artifacts 'obj/VideoPlayer'
    New-Item -ItemType Directory -Path $obj -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $obj 'project.assets.json') -Value '{"libraries":{}}'
    exit 0
}
if ($args[0] -ne 'publish' -or '--self-contained' -notin $args -or
    '-p:IncludeAllContentForSelfExtract=true' -notin $args -or
    '-p:EnableCompressionInSingleFile=true' -notin $args -or
    '-p:Platform=x64' -notin $args -or '--no-restore' -notin $args) {
    throw '发布参数不完整。'
}
$stage = ($args -like '-p:PublishBundleRoot=*')[0].Substring('-p:PublishBundleRoot='.Length)
foreach ($file in @('LICENSES/README.md', 'LICENSES/PACKAGE-NOTICES.txt')) {
    if (-not (Test-Path -LiteralPath (Join-Path $stage $file))) { throw "缺少 $file" }
}
$output = $args[[array]::IndexOf($args, '-o') + 1]
New-Item -ItemType Directory -Path $output -Force | Out-Null
$files = @('VideoPlayer.dll', 'VideoPlayer.deps.json', 'VideoPlayer.runtimeconfig.json',
    'System.Private.CoreLib.dll', 'e_sqlite3.dll', 'libvlc/win-x64/libvlc.dll', 'libvlc/win-x64/libvlccore.dll',
    'LICENSES/README.md', 'LICENSES/PACKAGE-NOTICES.txt')
if ($env:PLAYER_TEST_CASE -ne 'missing-plugins') {
    $files += 'libvlc/win-x64/plugins/codec/sample.dll'
}
Set-Content -LiteralPath (Join-Path $stage 'bundle-files.txt') -Value $files
if ($env:PLAYER_TEST_CASE -ne 'missing-exe') {
    Set-Content -LiteralPath (Join-Path $output 'VideoPlayer.exe') -Value "MZ-$version-$env:PLAYER_TEST_CASE" -NoNewline
}
if ($env:PLAYER_TEST_CASE -eq 'publish-failed') { exit 23 }
if ($env:PLAYER_TEST_CASE -eq 'extra-file') {
    Set-Content -LiteralPath (Join-Path $output 'sidecar.dll') -Value 'unexpected'
}
exit 0
'@
Set-Content -LiteralPath (Join-Path $fixture 'tools/dotnet.ps1') -Value $fakeSdk -Encoding utf8

$originalPath = $env:PATH
$originalCase = $env:PLAYER_TEST_CASE
Push-Location ([IO.Path]::GetPathRoot($root))
try {
    $env:PATH = (Join-Path $fixture 'tools') + [IO.Path]::PathSeparator + $originalPath
    foreach ($case in @(
        @{ Name = 'first'; ExpectedExit = 0; Version = '1.0.11' },
        @{ Name = 'second'; ExpectedExit = 0; Version = '1.0.12' },
        @{ Name = 'restore-failed'; ExpectedExit = 22 },
        @{ Name = 'publish-failed'; ExpectedExit = 23 },
        @{ Name = 'missing-exe'; ExpectedExit = 1 },
        @{ Name = 'extra-file'; ExpectedExit = 1 },
        @{ Name = 'missing-plugins'; ExpectedExit = 1 },
        @{ Name = 'upload-failed'; ExpectedExit = 1; Version = '1.0.13' },
        @{ Name = 'bad-digest'; ExpectedExit = 1; Version = '1.0.13' },
        @{ Name = 'lost-response'; ExpectedExit = 0; Version = '1.0.13' }
    )) {
        $env:PLAYER_TEST_CASE = $case.Name
        $trace = Join-Path $fixture 'requests.log'
        [IO.File]::WriteAllText($trace, '')
        $console = & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File $entry 2>&1
        if ($LASTEXITCODE -ne $case.ExpectedExit) {
            throw "$($case.Name) 退出码异常：$LASTEXITCODE。$console"
        }
        $requests = [IO.File]::ReadAllText($trace)
        if ($case.Version) {
            $expected = "MZ-$($case.Version)-$($case.Name)"
        }
        if ($case.ExpectedExit -eq 0) {
            $lastPublished = "v$($case.Version)"
            if ($requests -notmatch 'Patch ' -or $requests -match 'Delete ') { throw '没有正确公开版本。' }
            $hash = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash
            if (($console -join ' ') -notmatch $hash) { throw '输出的 SHA256 校验值与 EXE 不符。' }
        }
        if ($case.ExpectedExit -ne 0) {
            if ($requests -match 'Patch ') { throw '发布失败时仍公开了草稿。' }
            if ($case.Version -and $requests -notmatch 'Delete ') { throw '失败后遗留了本次上传草稿。' }
            if (-not $case.Version -and $requests -match 'Post ') { throw '构建失败时创建了草稿。' }
        }
        if ([IO.File]::ReadAllText((Join-Path $fixture 'published.txt')) -ne $lastPublished) {
            throw 'GitHub 标签与预期版本不符。'
        }
        if ([IO.File]::ReadAllText($executable) -ne $expected) {
            throw "$($case.Name) 本地 EXE 与最后一次构建成功的版本不符。"
        }
        $extra = Get-ChildItem -LiteralPath $publish -Force | Where-Object Name -notin @('Publish.ps1', 'VideoPlayer.exe')
        if ($extra) { throw "发布目录出现额外文件：$extra" }
        Write-Host "PASS $($case.Name)"
    }
} finally {
    Pop-Location
    $env:PATH = $originalPath
    $env:PLAYER_TEST_CASE = $originalCase
}
Write-Host "Publish automation tests passed. Evidence: $testRoot"
