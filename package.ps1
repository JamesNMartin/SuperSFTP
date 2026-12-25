# Builds what people download, into artifacts/: a setup program and a portable archive. Both bring .NET and the Windows App SDK along.
# Without a version it takes the one in Directory.Build.props.
param([ValidateSet('x64', 'arm64')][string[]]$Architecture = @('x64'), [string]$Version)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'artifacts'
if (-not $Version) { $Version = ([xml](Get-Content "$root/Directory.Build.props")).Project.PropertyGroup.Version }
New-Item -ItemType Directory -Force $out | Out-Null

function Publish([string]$Project, [string]$Folder, [string[]]$More) {
    dotnet publish "$root/src/$Project" -c Release -r $rid -o $Folder -v q -nologo -p:DebugType=none "-p:Version=$Version" @More
    if ($LASTEXITCODE) { throw "Publishing $Project failed." }
}

foreach ($a in $Architecture) {
    $rid = "win-$a"
    $work = Join-Path $out "build-$a"
    if (Test-Path $work) { Remove-Item -Recurse -Force $work }
    $program = Join-Path $work 'SuperSFTP'
    Publish 'SuperSFTP' $program @("-p:Platform=$(if ($a -eq 'arm64') { 'ARM64' } else { 'x64' })", '--self-contained')
    # After the program, which brings copies of them that need an installed .NET.
    Publish 'SuperSFTP.Console' $program @('--self-contained')
    Publish 'SuperSFTP.Automation' $program @('--self-contained')
    Copy-Item "$root/LICENSE" "$program/LICENSE.txt"

    $payload = Join-Path $work 'program.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($program, $payload, 'Optimal', $false)
    Publish 'SuperSFTP.Setup' (Join-Path $work 'setup') @("-p:Payload=$payload")
    Copy-Item "$work/setup/SuperSFTP-Setup.exe" "$out/SuperSFTP-$version-$a-Setup.exe" -Force

    # With a Settings folder beside it, the program keeps its settings there.
    New-Item -ItemType Directory "$program/Settings" | Out-Null
    Set-Content "$program/Settings/README.txt" @'
SuperSFTP keeps its sites and settings in this folder, so you can carry them along.
Stored passwords can only be read by the Windows account that saved them. To use them on
other computers, set a master password in Preferences, Security.
'@
    $zip = "$out/SuperSFTP-$version-$a-Portable.zip"
    if (Test-Path $zip) { Remove-Item $zip }
    [IO.Compression.ZipFile]::CreateFromDirectory($program, $zip, 'Optimal', $true)
    Remove-Item -Recurse -Force $work
}
Get-ChildItem $out -File | ForEach-Object { '{0}  {1:N1} MB  SHA-256 {2}' -f $_.Name, ($_.Length / 1MB), (Get-FileHash $_).Hash }
