# Builds and runs all tests. Integration tests need Docker and are skipped without the servers.
param([switch]$Servers, [Parameter(ValueFromRemainingArguments)] $Rest)
if ($Servers) { docker compose -f "$PSScriptRoot/tests/server/compose.yaml" up -d --build; Start-Sleep 4 }
dotnet build "$PSScriptRoot/tests/SuperSFTP.Tests" -v q
if ($LASTEXITCODE) { exit $LASTEXITCODE }
& "$PSScriptRoot/tests/SuperSFTP.Tests/bin/Debug/net11.0-windows/SuperSFTP.Tests.exe" @Rest
