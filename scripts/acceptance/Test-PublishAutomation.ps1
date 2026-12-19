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

# 只替换耗时的 SDK 命令，实际执行两个发布入口并检查失败时的旧版本保护。
$fakeSdk = @'
$ErrorActionPreference = 'Stop'
if ((Get-Location).Path -ne (Split-Path -Parent $PSScriptRoot)) { throw '未从项目根目录调用 SDK。' }
$artifacts = $args[[array]::IndexOf($args, '--artifacts-path') + 1]
if ('-p:PublishSingleFile=true' -notin $args) { throw '缺少单文件设置。' }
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
    Set-Content -LiteralPath (Join-Path $output 'VideoPlayer.exe') -Value "MZ-$env:PLAYER_TEST_CASE" -NoNewline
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
        @{ Name = 'first'; ExpectedExit = 0 },
        @{ Name = 'second'; ExpectedExit = 0 },
        @{ Name = 'restore-failed'; ExpectedExit = 22 },
        @{ Name = 'publish-failed'; ExpectedExit = 23 },
        @{ Name = 'missing-exe'; ExpectedExit = 1 },
        @{ Name = 'extra-file'; ExpectedExit = 1 },
        @{ Name = 'missing-plugins'; ExpectedExit = 1 }
    )) {
        $env:PLAYER_TEST_CASE = $case.Name
        $console = & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File $entry 2>&1
        if ($LASTEXITCODE -ne $case.ExpectedExit) {
            throw "$($case.Name) 退出码异常：$LASTEXITCODE。$console"
        }
        if ($case.ExpectedExit -eq 0) {
            $expected = "MZ-$($case.Name)"
            $hash = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash
            if (($console -join ' ') -notmatch $hash) { throw '输出的 SHA256 校验值与 EXE 不符。' }
        }
        if ([IO.File]::ReadAllText($executable) -ne $expected) {
            throw "$($case.Name) 没有保留最近一次发布成功的 EXE。"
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
