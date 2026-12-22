# Сборка нативных DLL: виртуальная камера (x64 и x86) и декодер (x64).
# Нужны Visual Studio Build Tools с компонентом «Разработка классических приложений на C++».
# Запуск: powershell -ExecutionPolicy Bypass -File native\build.ps1
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Не найдены Visual Studio Build Tools с C++' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvarsall.bat'
$out = Join-Path $root 'bin'
$env:PATH += ";${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"

function Build([string]$arch, [string]$name, [string]$src, [string]$def) {
    $dir = Join-Path $out $arch
    $obj = Join-Path $root "obj\$arch\$name"
    New-Item -ItemType Directory -Force $dir, $obj | Out-Null
    $defArg = if ($def) { "/DEF:`"$def`"" } else { '' }
    $cmd = "`"$vcvars`" $arch >nul && cl /nologo /utf-8 /O2 /MT /EHsc /W3 /DUNICODE /D_UNICODE /DNDEBUG /LD " +
           "/Fo`"$obj\\`" `"$src`" /Fe`"$dir\$name.dll`" /link /NOLOGO /INCREMENTAL:NO $defArg"
    cmd /c $cmd
    if ($LASTEXITCODE -ne 0) { throw "Сборка $name ($arch) не удалась" }
    Remove-Item "$dir\$name.exp", "$dir\$name.lib" -ErrorAction SilentlyContinue
}

Build 'x64' 'CamTetherCam' "$root\cam\cam.cpp" "$root\cam\cam.def"
Build 'x86' 'CamTetherCam' "$root\cam\cam.cpp" "$root\cam\cam.def"
Build 'x64' 'CamTetherCodec' "$root\codec\codec.cpp" $null
Get-ChildItem $out -Recurse -Filter *.dll | ForEach-Object { '{0}  {1:N0} байт' -f $_.FullName, $_.Length }
