param([string]$YMM4 = "$env:USERPROFILE\Documents\YukkuriMovieMaker_v4\", [string]$DotNet = "dotnet")
$ErrorActionPreference = "Stop"
$name = "YMM4AIChatEdit"
$project = Join-Path $PSScriptRoot "src\$name.csproj"
$version = ([xml](Get-Content $project -Encoding UTF8)).Project.PropertyGroup.Version
$out = Join-Path $PSScriptRoot "dist"
if (-not $YMM4.EndsWith("\")) { $YMM4 += "\" }
& $DotNet build $project -c Release --nologo -v q "-p:YMM4DirPath=$YMM4" -o (Join-Path $out "build")
if ($LASTEXITCODE -ne 0) { throw "build failed" }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$package = Join-Path $out "$name-$version.ymme"
if (Test-Path $package) { Remove-Item $package }
$zip = [System.IO.Compression.ZipFile]::Open($package, "Create")
try {
    foreach ($file in (Join-Path $out "build\$name.dll"), (Join-Path $PSScriptRoot "src\Readme.txt"), (Join-Path $PSScriptRoot "LICENSE")) {
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file, "$name/" + (Split-Path $file -Leaf))
    }
} finally { $zip.Dispose() }
Get-Item $package | Select-Object Name, Length
(Get-FileHash $package -Algorithm SHA256).Hash
