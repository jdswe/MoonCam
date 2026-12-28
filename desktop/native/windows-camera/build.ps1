<#
Builds mooncam-camera.dll (x64), MoonCam's virtual camera for Windows, into build/.
Uses Visual Studio's C++ tools and Windows SDK or, with -Zig <path to zig.exe>, the portable Zig compiler.
#>
param([string]$Zig, [string]$Output = "$PSScriptRoot\build")
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Output | Out-Null
$source = "$PSScriptRoot\mooncam_camera.cpp"; $def = "$PSScriptRoot\mooncam_camera.def"; $dll = "$Output\mooncam-camera.dll"
if ($Zig) {
    & $Zig c++ -target x86_64-windows-gnu -std=c++20 -O2 -s -shared -Wall -Wextra -Werror -Wno-unknown-pragmas `
        -DUNICODE -D_UNICODE -o $dll $source $def -lole32 -lstrmiids -luuid -luser32
} else {
    $vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * `
        -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $vs) { throw 'Install the "Desktop development with C++" workload of Visual Studio, or pass -Zig.' }
    & cmd.exe /c "`"$vs\VC\Auxiliary\Build\vcvars64.bat`" >nul && cl.exe /nologo /std:c++20 /O2 /W4 /WX /EHsc /permissive- /MT /guard:cf /DUNICODE /D_UNICODE `"/Fo$Output\\`" /LD `"$source`" /link /DEF:`"$def`" /OUT:`"$dll`" /guard:cf ole32.lib strmiids.lib user32.lib"
}
if ($LASTEXITCODE -ne 0) { throw 'The camera did not compile.' }
"Built $dll"
