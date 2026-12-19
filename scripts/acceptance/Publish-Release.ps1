#Requires -Version 7
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$RuntimeIdentifier = 'win-x64'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'GitHubRelease.ps1')

function Assert-PathUnder {
    param(
        [Parameter(Mandatory)] [string]$Path,
        [Parameter(Mandatory)] [string]$Parent
    )

    $canonicalPath = [IO.Path]::GetFullPath($Path)
    $canonicalParent = [IO.Path]::GetFullPath($Parent).TrimEnd(
        [IO.Path]::DirectorySeparatorChar,
        [IO.Path]::AltDirectorySeparatorChar)
    if (Test-Path -LiteralPath $canonicalPath) {
        $canonicalPath = [IO.Path]::GetFullPath(
            (Resolve-Path -LiteralPath $canonicalPath -ErrorAction Stop).Path)
    }

    $relative = [IO.Path]::GetRelativePath($canonicalParent, $canonicalPath)
    if ([IO.Path]::IsPathRooted($relative) -or
        $relative -eq '..' -or
        $relative.StartsWith("..$([IO.Path]::DirectorySeparatorChar)", [StringComparison]::Ordinal)) {
        throw "Refusing path outside $canonicalParent`: $canonicalPath"
    }

    return $canonicalPath
}

function Copy-PublishLicenses {
    param(
        [string]$sourceLicenses,
        [string]$destinationLicenses,
        [string]$assetsFile
    )

    Copy-Item -LiteralPath $sourceLicenses -Destination $destinationLicenses -Recurse
    if (-not (Test-Path -LiteralPath $assetsFile -PathType Leaf)) {
        throw "Project assets file not found after restore: $assetsFile"
    }

    $nugetRoot = if ([string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) {
        Join-Path $env:USERPROFILE '.nuget/packages'
    } else {
        $env:NUGET_PACKAGES
    }
    $nugetRoot = [IO.Path]::GetFullPath($nugetRoot)
    $assets = Get-Content -LiteralPath $assetsFile -Raw | ConvertFrom-Json
    $packageNotices = [Collections.Generic.List[string]]::new()
    $packageLicensesRoot = Join-Path $destinationLicenses 'packages'

    foreach ($libraryProperty in $assets.libraries.PSObject.Properties) {
        if ($libraryProperty.Value.type -ne 'package') {
            continue
        }

        if ($libraryProperty.Name -notmatch '^(?<id>.+)/(?<version>[^/]+)$') {
            continue
        }

        $packageId = $Matches.id
        $packageVersion = $Matches.version
        $packageDirectory = Join-Path $nugetRoot (Join-Path $packageId.ToLowerInvariant() $packageVersion)
        if (-not (Test-Path -LiteralPath $packageDirectory -PathType Container)) {
            throw "NuGet package directory not found: $packageDirectory"
        }

        $nuspec = Get-ChildItem -LiteralPath $packageDirectory -Filter '*.nuspec' -File |
            Select-Object -First 1
        if ($null -ne $nuspec) {
            [xml]$nuspecXml = Get-Content -LiteralPath $nuspec.FullName -Raw
            $metadata = $nuspecXml.package.metadata
            $license = if ($metadata.license.'#text') {
                $metadata.license.'#text'
            } elseif ($metadata.licenseUrl) {
                $metadata.licenseUrl
            } else {
                'See package files'
            }
            $packageNotices.Add(
                "$packageId`t$packageVersion`t$license`t$($metadata.authors)`t$($metadata.projectUrl)")
        } else {
            $packageNotices.Add("$packageId`t$packageVersion`tSee package files`t`t")
        }

        $licenseFiles = Get-ChildItem -LiteralPath $packageDirectory -Recurse -File |
            Where-Object {
                $_.Name -match '(?i)(license|licence|notice|copying|copyright)'
            }
        foreach ($licenseFile in $licenseFiles) {
            $relativeLicensePath = [IO.Path]::GetRelativePath($packageDirectory, $licenseFile.FullName)
            $destination = Assert-PathUnder `
                -Path (Join-Path $packageLicensesRoot (Join-Path $packageId (Join-Path $packageVersion $relativeLicensePath))) `
                -Parent $destinationLicenses
            $destinationDirectory = Split-Path -Parent $destination
            New-Item -ItemType Directory -Force -Path $destinationDirectory | Out-Null
            Copy-Item -LiteralPath $licenseFile.FullName -Destination $destination -Force
        }
    }

    $packageNotices.Sort([StringComparer]::OrdinalIgnoreCase)
    $packageNoticeFile = Join-Path $destinationLicenses 'PACKAGE-NOTICES.txt'
    $noticeLines = @(
        'VideoPlayer publish package dependency notices',
        'Generated from project.assets.json at publish time.',
        'Fields: PackageId<TAB>Version<TAB>License<TAB>Authors<TAB>ProjectUrl',
        ''
    ) + $packageNotices
    [IO.File]::WriteAllLines(
        $packageNoticeFile,
        $noticeLines,
        [Text.UTF8Encoding]::new($false))
}

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$project = Join-Path $root 'VideoPlayer/VideoPlayer.csproj'
$publishRoot = Join-Path $root 'artifacts/publish'
$executable = Join-Path $publishRoot 'VideoPlayer.exe'
$stage = Join-Path $publishRoot ('.build-' + [Guid]::NewGuid().ToString('N'))
$output = Join-Path $stage 'single'
$lockFile = Join-Path $stage 'packages.lock.json'
$assetsFile = Join-Path $stage 'obj/VideoPlayer/project.assets.json'

# 从仓库外启动时也要解析根目录的 global.json 和本地 SDK。
Push-Location -LiteralPath $root
try {
    # 同一工作区的发布串行执行，防止校验与上传之间 EXE 被另一次发布替换。
    $lockPath = Join-Path $publishRoot '.release.lock'
    $releaseLock = [IO.FileStream]::new($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite,
        [IO.FileShare]::None, 1, [IO.FileOptions]::DeleteOnClose)
    $plan = Get-GitHubReleasePlan
    Write-Host "正在生成 $($plan.Repository) $($plan.Tag)"
    New-Item -ItemType Directory -Path $stage | Out-Null
    # 单文件发布会额外还原 SDK 分析工具，隔离中间产物和锁文件，避免影响常规构建。
    Copy-Item -LiteralPath (Join-Path $root 'VideoPlayer/packages.lock.json') -Destination $lockFile
    $commonArgs = @(
        $project,
        '-r', $RuntimeIdentifier,
        '--artifacts-path', $stage,
        "-p:NuGetLockFilePath=$lockFile",
        # 项目使用 AnyCPU 解决方案配置，显式只打包目标架构的 VLC 插件。
        '-p:Platform=x64',
        "-p:Version=$($plan.Version)",
        "-p:FileVersion=$($plan.Version).0",
        '-p:PublishSingleFile=true',
        '-p:SelfContained=true',
        '-p:PublishTrimmed=false',
        '-p:PublishReadyToRun=false'
    )
    & dotnet restore @commonArgs "-p:Configuration=$Configuration"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    Copy-PublishLicenses `
        -sourceLicenses (Join-Path $root 'LICENSES') `
        -destinationLicenses (Join-Path $stage 'LICENSES') `
        -assetsFile $assetsFile

    # LibVLC 按相对目录查找插件，首次运行需保留完整的目录结构。
    $publishArgs = @(
        '-c', $Configuration,
        '--no-restore',
        '--self-contained', 'true',
        '-p:IncludeAllContentForSelfExtract=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true',
        '-p:DebugType=None',
        '-p:DebugSymbols=false',
        "-p:PublishBundleRoot=$stage",
        '-o', $output
    )
    & dotnet publish @commonArgs @publishArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $candidate = Join-Path $output 'VideoPlayer.exe'
    $items = @(Get-ChildItem -LiteralPath $output -Force)
    if ($items.Count -ne 1 -or $items[0].Name -ne 'VideoPlayer.exe' -or
        $items[0].PSIsContainer -or $items[0].Length -eq 0) {
        throw '发布结果应仅包含一个非空的 VideoPlayer.exe。'
    }

    $bundled = (Get-Content -LiteralPath (Join-Path $stage 'bundle-files.txt')).Replace('\', '/')
    foreach ($file in @('VideoPlayer.dll', 'VideoPlayer.deps.json', 'VideoPlayer.runtimeconfig.json',
        'System.Private.CoreLib.dll', 'e_sqlite3.dll', 'libvlc/win-x64/libvlc.dll', 'libvlc/win-x64/libvlccore.dll',
        'LICENSES/README.md', 'LICENSES/PACKAGE-NOTICES.txt')) {
        if ($file -notin $bundled) { throw "单文件发布缺少 $file" }
    }
    if (-not ($bundled -like 'libvlc/win-x64/plugins/*.dll')) { throw '单文件发布缺少 LibVLC 插件。' }

    # 同卷替换，生成失败或目标被占用时保留上一次成功发布的文件。
    $hash = (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::Move($candidate, $executable, $true)
    Write-Host "已生成单文件程序 $executable"
    Write-Host "SHA256 $hash"
    Publish-GitHubRelease -Plan $plan -Executable $executable -Hash $hash
} finally {
    if ($releaseLock) { $releaseLock.Dispose() }
    Pop-Location
    if (Test-Path -LiteralPath $stage) {
        $temporaryDirectory = Assert-PathUnder -Path $stage -Parent $publishRoot
        Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force
    }
}
