#Requires -Version 7
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$publisher = Join-Path $root 'scripts/acceptance/Publish-Release.ps1'
if (-not (Test-Path -LiteralPath $publisher -PathType Leaf)) {
    throw "找不到项目发布脚本：$publisher"
}

# 传递 SDK 的退出码，供双击入口和自动化调用方判断发布结果。
& (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File $publisher
exit $LASTEXITCODE
