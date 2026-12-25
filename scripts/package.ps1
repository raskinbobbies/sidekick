$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = Join-Path $root 'artifacts/package/Sidekick'
foreach ($project in 'src/Sidekick.csproj', 'helper/Sidekick.Input.csproj') {
    dotnet publish (Join-Path $root $project) -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o $output
    if ($LASTEXITCODE -ne 0) { throw "Could not publish $project" }
}
$files = @('Sidekick.exe', 'Sidekick.Input.exe', 'README.md', 'LICENSE')
foreach ($doc in 'README.md', 'LICENSE') {
    Copy-Item -LiteralPath (Join-Path $root $doc) -Destination $output -Force
}
$paths = foreach ($file in $files) {
    $path = Join-Path $output $file
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing $file" }
    $path
}
Compress-Archive -LiteralPath $paths -DestinationPath (Join-Path $root 'artifacts/Sidekick-win-x64.zip') -Force
