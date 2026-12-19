#Requires -Version 7
<#
.SYNOPSIS
构建 Release 并输出 Windows 11 x64 便携包到 artifacts。

.DESCRIPTION
把媒体库、播放器宿主和源宿主三个程序的 Release 输出，连同许可与启动说明，
收集到 artifacts/<Name> 并生成同名 ZIP 与 SHA-256 清单。
包内不含 PDB、libmpv 二进制或本机 libmpv-2.dll。

.EXAMPLE
.\packaging\pack-release.ps1

.EXAMPLE
.\packaging\pack-release.ps1 -Configuration Release -SkipBuild

.EXAMPLE
.\packaging\pack-release.ps1 -Version 0.1.2 -Name muqi-v0.1.2-portable-win-x64
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $Name = 'muqi-portable-win-x64',
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version,
    [switch] $SkipBuild
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $repo 'artifacts'
$stage = Join-Path $artifacts $Name
$zip = Join-Path $artifacts ($Name + '.zip')
$manifest = Join-Path $artifacts ($Name + '.sha256.txt')
$framework = 'net10.0-windows'

function Get-BinPath([string] $project) {
    Join-Path $repo "src\$project\bin\$Configuration\$framework"
}

if (-not $SkipBuild) {
    Push-Location $repo
    try {
        $buildArgs = @('build', (Join-Path $repo 'muqi.slnx'), '-c', $Configuration, '-m:1')
        if ($Version) { $buildArgs += "-p:Version=$Version" }
        & dotnet @buildArgs
        if ($LASTEXITCODE -ne 0) { throw "Release 构建失败（exit $LASTEXITCODE）。" }
    }
    finally { Pop-Location }
}

# 运行文件按程序分组；宿主目录各自独立，媒体库与源宿主不共用输出。
$layout = @(
    @{ Project = 'Desktop'; Files = @('Muqi.exe', 'Muqi.dll', 'Muqi.deps.json', 'Muqi.runtimeconfig.json',
        'Domain.dll', 'Application.dll', 'Infrastructure.dll') },
    @{ Project = 'PlayerHost'; Files = @('Muqi.PlayerHost.exe', 'Muqi.PlayerHost.dll',
        'Muqi.PlayerHost.deps.json', 'Muqi.PlayerHost.runtimeconfig.json') },
    @{ Project = 'SourceHost'; Files = @('Muqi.SourceHost.exe', 'Muqi.SourceHost.dll',
        'Muqi.SourceHost.deps.json', 'Muqi.SourceHost.runtimeconfig.json') }
)

$actualVersion = [Reflection.AssemblyName]::GetAssemblyName((Join-Path (Get-BinPath 'Desktop') 'Muqi.dll')).Version.ToString(3)
if ($Version -and $Version -ne $actualVersion) {
    throw "构建输出版本为 $actualVersion，与指定的 $Version 不符。"
}

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path (Join-Path $stage 'licenses') -Force | Out-Null

foreach ($group in $layout) {
    $from = Get-BinPath $group.Project
    foreach ($file in $group.Files) {
        $source = Join-Path $from $file
        if (-not (Test-Path $source)) { throw "缺少构建输出：$source" }
        Copy-Item $source (Join-Path $stage $file) -Force
    }
}

Copy-Item (Join-Path $repo 'LICENSE') (Join-Path $stage 'LICENSE') -Force
Copy-Item (Join-Path $repo 'licenses\Lucide.txt') (Join-Path $stage 'licenses\Lucide.txt') -Force
$readme = Get-Content -Raw -Encoding utf8 -LiteralPath (Join-Path $PSScriptRoot 'README.portable.md')
$readme.Replace('{{Version}}', $actualVersion) | Set-Content -Encoding utf8NoBOM -NoNewline -LiteralPath (Join-Path $stage 'README.md')

if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $true, [Text.Encoding]::UTF8)

$lines = Get-ChildItem -Recurse $stage -File | Sort-Object FullName | ForEach-Object {
    $relative = $_.FullName.Substring($stage.Length + 1).Replace('\', '/')
    "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $relative"
}
[IO.File]::WriteAllLines($manifest, $lines, [Text.UTF8Encoding]::new($false))

$files = Get-ChildItem -Recurse $stage -File
$bytes = ($files | Measure-Object -Property Length -Sum).Sum
$zipHash = (Get-FileHash $zip -Algorithm SHA256).Hash
Write-Host ("打包完成：{0} 个文件，{1:N0} 字节；ZIP {2:N2} MiB" -f $files.Count, $bytes, ((Get-Item $zip).Length / 1MB))
Write-Host ("目录：{0}" -f $stage)
Write-Host ("ZIP ：{0}" -f $zip)
Write-Host ("SHA256：{0}" -f $zipHash)
Write-Host ("清单：{0}" -f $manifest)
