#requires -Version 7
<#
.SYNOPSIS
    Ogg Vorbis と Ogg Opus のデコードに使う native/win-x64/xiphcodecs.dll を、xiph の公式のソースから作る。
.DESCRIPTION
    libogg・libopus・libvorbis・opusfile のリリースのタグを取得し、静的ライブラリとしてビルドして、
    必要な関数だけを公開する 1 つの DLL にまとめる（native/xiphcodecs/xiphcodecs.def）。
    - Visual C++ の実行時ライブラリも取り込む（/MT）。VCRUNTIME140.dll がない PC でも動くように
    - 外から来たファイルを読むコードなので、制御フローガード（/guard:cf）と CET（/CETCOMPAT）を有効にする
    - ソースとビルドの途中のファイルは artifacts/xiph に置く。調査用の xiphcodecs.pdb も artifacts/xiph/out に残る
    ライブラリの版を変えたら、native/README.md の表も直すこと。
.EXAMPLE
    ./tools/Build-XiphCodecs.ps1
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$work = Join-Path $root 'artifacts/xiph'
$src = Join-Path $work 'src'
$build = Join-Path $work 'build'
$prefix = Join-Path $work 'out'
$target = Join-Path $root 'native/win-x64/xiphcodecs.dll'

$libraries = [ordered]@{
    ogg    = @{ Url = 'https://github.com/xiph/ogg.git';    Tag = 'v1.3.6'; Options = @() }
    opus   = @{ Url = 'https://github.com/xiph/opus.git';   Tag = 'v1.6.1'; Options = @('-DOPUS_BUILD_TESTING=OFF', '-DOPUS_BUILD_PROGRAMS=OFF', '-DOPUS_STATIC_RUNTIME=ON') }
    vorbis = @{ Url = 'https://github.com/xiph/vorbis.git'; Tag = 'v1.3.7'; Options = @() }
}
# opusfile の最新のリリース（v0.12）には CMake の設定がないので、C のソースを直接コンパイルする。
$opusfile = @{ Url = 'https://github.com/xiph/opusfile.git'; Tag = 'v0.12' }

# Visual Studio の C++ のビルドツール（Native AOT のビルドにも使っているもの）の環境を取り込む。
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -property installationPath
$cmake = (Get-ChildItem "$vs\Common7\IDE\CommonExtensions\Microsoft\CMake" -Recurse -Filter cmake.exe | Select-Object -First 1).FullName
$ninja = (Get-ChildItem "$vs\Common7\IDE\CommonExtensions\Microsoft\CMake" -Recurse -Filter ninja.exe | Select-Object -First 1).FullName
cmd /c "`"$vs\VC\Auxiliary\Build\vcvars64.bat`" >nul && set" | ForEach-Object {
    if ($_ -match '^([^=]+)=(.*)$') { Set-Item "env:$($Matches[1])" $Matches[2] }
}

foreach ($dir in $build, $prefix) {
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
}
New-Item -ItemType Directory -Force $src, $build, $prefix | Out-Null

function Get-Source([string] $name, [hashtable] $library) {
    $dir = Join-Path $src $name
    # 版を変えたときに、前に取得した古い版のソースのままビルドしないようにする。
    if ((Test-Path $dir) -and (git -C $dir describe --tags --exact-match 2>$null) -ne $library.Tag) {
        Write-Host "$name のソースが $($library.Tag) ではないので、取得し直します。"
        Remove-Item $dir -Recurse -Force
    }
    if (-not (Test-Path $dir)) {
        git -c advice.detachedHead=false clone --quiet --depth 1 --branch $library.Tag $library.Url $dir
        if ($LASTEXITCODE -ne 0) { throw "$name のソースを取得できませんでした。" }
    }
    Write-Host "$name $($library.Tag) $(git -C $dir rev-parse --short HEAD)"
    return $dir
}

$hardening = '/guard:cf'
$cmakeCommon = @(
    '-G', 'Ninja', "-DCMAKE_MAKE_PROGRAM=$ninja", '-DBUILD_SHARED_LIBS=OFF', '-DCMAKE_BUILD_TYPE=Release',
    '-DCMAKE_POLICY_DEFAULT_CMP0091=NEW', '-DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded',
    # libvorbis 1.3.7 は古い cmake_minimum_required を指定していて、CMake 4 では指定がないと構成できない。
    '-DCMAKE_POLICY_VERSION_MINIMUM=3.5',
    "-DCMAKE_C_FLAGS=$hardening", "-DCMAKE_PREFIX_PATH=$prefix", "-DCMAKE_INSTALL_PREFIX=$prefix")

foreach ($name in $libraries.Keys) {
    $library = $libraries[$name]
    $dir = Get-Source $name $library
    & $cmake -S $dir -B (Join-Path $build $name) @cmakeCommon @($library.Options) | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$name を構成できませんでした。" }
    & $cmake --build (Join-Path $build $name) | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$name をビルドできませんでした。" }
    & $cmake --install (Join-Path $build $name) | Out-Null
}

$opusfileDir = Get-Source 'opusfile' $opusfile
$objects = Join-Path $build 'objects'
New-Item -ItemType Directory -Force $objects | Out-Null
$includes = @("/I$opusfileDir\include", "/I$prefix\include", "/I$prefix\include\opus")
$sources = @('info.c', 'internal.c', 'opusfile.c', 'stream.c') | ForEach-Object { Join-Path $opusfileDir "src\$_" }
cl.exe /nologo /c /O2 /MT $hardening /Zi /W3 /utf-8 /D_CRT_SECURE_NO_WARNINGS @includes "/Fo$objects\" "/Fd$objects\opusfile.pdb" @sources (Join-Path $root 'native/xiphcodecs/xiphcodecs.c')
if ($LASTEXITCODE -ne 0) { throw 'opusfile と中継のソースをコンパイルできませんでした。' }

link.exe /nologo /DLL /MACHINE:X64 /OPT:REF /OPT:ICF /DEBUG /GUARD:CF /CETCOMPAT /DYNAMICBASE /NXCOMPAT `
    "/DEF:$(Join-Path $root 'native/xiphcodecs/xiphcodecs.def')" "/OUT:$prefix\xiphcodecs.dll" "/PDB:$prefix\xiphcodecs.pdb" `
    "/LIBPATH:$prefix\lib" (Get-ChildItem $objects -Filter *.obj | ForEach-Object FullName) opus.lib vorbisfile.lib vorbis.lib ogg.lib
if ($LASTEXITCODE -ne 0) { throw 'xiphcodecs.dll をリンクできませんでした。' }

New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null
Copy-Item "$prefix\xiphcodecs.dll" $target -Force
Write-Host ('{0} {1:N0} バイト' -f $target, (Get-Item $target).Length)
