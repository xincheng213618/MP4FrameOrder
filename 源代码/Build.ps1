param([string]$Runtime = '10.0.16')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path -LiteralPath (Join-Path $root '组件\ffprobe.exe'))) { throw '请先将 ffprobe.exe 放入组件文件夹' }
$dist = Join-Path $PSScriptRoot 'artifacts\publish'
$project = Join-Path $PSScriptRoot 'App\FrameOrder.csproj'
if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'App\FrameOrder.ico'))) { & (Join-Path $PSScriptRoot 'Icon.ps1') }
dotnet publish $project -c Release -r win-x64 --self-contained true -o $dist --nologo -p:RuntimeFrameworkVersion=$Runtime -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) {throw "dotnet publish 失败"}
$exe = Join-Path $dist 'MP4帧序检查.exe'
Copy-Item -LiteralPath $exe -Destination (Join-Path $root 'MP4帧序检查.exe') -Force
Get-Item -LiteralPath (Join-Path $root 'MP4帧序检查.exe') | Select-Object FullName,Length
