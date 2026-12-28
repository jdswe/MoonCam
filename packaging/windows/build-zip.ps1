<#
Builds dist/mooncam-windows-x64.zip: MoonCam for 64-bit Windows 10 and 11 with .NET included. Unzip and open
mooncam.exe; nothing needs administrator rights. MoonCam itself offers to install FFmpeg and adb (winget).
Build the camera first: desktop/native/windows-camera/build.ps1
#>
param([string]$Version = '0.7.0')
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot\..\.."
$camera = "$root\desktop\native\windows-camera\build\mooncam-camera.dll"
if (-not (Test-Path $camera)) { throw 'Build the camera first: desktop\native\windows-camera\build.ps1' }
$stage = Join-Path ([IO.Path]::GetTempPath()) "mooncam-$([Guid]::NewGuid())"
try {
    dotnet publish "$root\desktop\src\MoonCam.App" -c Release -r win-x64 --self-contained true `
        "-p:Version=$Version" -p:DebugType=none -o "$stage\MoonCam" -nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
    Remove-Item "$stage\MoonCam\mooncam-setup" -ErrorAction SilentlyContinue # the Linux helper
    Copy-Item "$root\LICENSE", "$root\NOTICE" "$stage\MoonCam"
    if (-not (Test-Path "$stage\MoonCam\mooncam-camera.dll")) { throw 'The camera is not in the package.' }
    New-Item -ItemType Directory -Force "$root\dist" | Out-Null
    Compress-Archive "$stage\MoonCam" "$root\dist\mooncam-windows-x64.zip" -Force
    "Built $root\dist\mooncam-windows-x64.zip"
} finally {
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
}
