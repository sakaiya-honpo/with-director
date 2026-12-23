# Builds the app and the two FM plugins and packs the zip for a GitHub release: dist\WithDirector-<version>.zip
param([string]$GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Football Manager 27')
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath (Join-Path $GameDir 'BepInEx\interop'))) {
    throw "BepInEx\interop not found in '$GameDir': install BepInEx and start FM27 once"
}
$version = ([xml](Get-Content -LiteralPath "$PSScriptRoot\Directory.Build.props" -Raw)).SelectSingleNode('//Version').InnerText
$dist = Join-Path $PSScriptRoot 'dist'
$work = Join-Path $dist "WithDirector-$version"
$zip = "$work.zip"
foreach ($old in $work, $zip) { if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Recurse -Force } }

function Invoke-Dotnet {
    & dotnet @args --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "failed: dotnet $args" }
}
# the app carries its own .NET inside one exe: nothing else to install
Invoke-Dotnet publish "$PSScriptRoot\WithDirector\WithDirector.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "$work\WithDirector"
$plugins = "$work\BepInEx\plugins\DirectorJP"
New-Item -ItemType Directory -Path $plugins -Force | Out-Null
foreach ($name in 'DirectorJP', 'ContractConversation') {
    $out = Join-Path $dist "build\$name"
    Invoke-Dotnet build "$PSScriptRoot\$name\$name.csproj" -c Release "-p:GameDir=$GameDir" "-p:Research=false" -o $out
}
Copy-Item "$dist\build\DirectorJP\DirectorJP.dll", "$dist\build\DirectorJP\DirectorJP.pdb",
    "$dist\build\ContractConversation\WithDirector.ContractConversation.dll", "$dist\build\ContractConversation\WithDirector.ContractConversation.pdb" $plugins
Copy-Item "$PSScriptRoot\README.md", "$PSScriptRoot\README.en.md" $work
New-Item -ItemType Directory -Path "$work\licenses\ZstdSharp" -Force | Out-Null
Copy-Item "$PSScriptRoot\licenses\ZstdSharp\LICENSE" "$work\licenses\ZstdSharp"
# the exe contains .NET: its own licence texts go with it
$dotnet = Split-Path (Get-Command dotnet).Source
New-Item -ItemType Directory -Path "$work\licenses\dotnet" -Force | Out-Null
Copy-Item "$dotnet\LICENSE.txt", "$dotnet\ThirdPartyNotices.txt" "$work\licenses\dotnet"
if (Test-Path -LiteralPath "$PSScriptRoot\LICENSE") { Copy-Item "$PSScriptRoot\LICENSE" $work }

# nothing of the builder's own computer may be in the files
$home8 = [Text.Encoding]::UTF8.GetBytes($env:USERPROFILE), [Text.Encoding]::Unicode.GetBytes($env:USERPROFILE)
$latin = [Text.Encoding]::GetEncoding(28591)
foreach ($file in Get-ChildItem -LiteralPath $work -Recurse -File) {
    $text = $latin.GetString([IO.File]::ReadAllBytes($file.FullName))
    foreach ($bytes in $home8) {
        if ($text.IndexOf($latin.GetString($bytes), [StringComparison]::OrdinalIgnoreCase) -ge 0) { throw "the user folder is named in $($file.FullName)" }
    }
}
Compress-Archive -Path "$work\*" -DestinationPath $zip
"$zip  $([math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 1)) MB"
