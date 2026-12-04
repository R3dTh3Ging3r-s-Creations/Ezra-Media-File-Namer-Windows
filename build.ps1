$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$taskRoot = $PSScriptRoot
Push-Location -LiteralPath $taskRoot
try {
    dotnet run --project Tests/Tests.csproj
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    foreach ($taskProject in @('App/App.csproj', 'Cli/Cli.csproj')) {
        dotnet publish $taskProject -c Release -r win-x64 --self-contained true '-p:PublishSingleFile=true' '-p:IncludeNativeLibrariesForSelfExtract=true' '-p:EnableCompressionInSingleFile=true' '-p:DebugType=None' -o portable
        if ($LASTEXITCODE -ne 0) { throw "Build failed: $taskProject" }
    }
    Copy-Item -LiteralPath (Join-Path $taskRoot 'README.md') -Destination (Join-Path $taskRoot 'portable\README.md')
} finally { Pop-Location }
