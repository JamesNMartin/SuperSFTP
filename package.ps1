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

# The licenses of everything that ships with the program. They come from the packages themselves; the folder licenses has those
# that a package leaves out. A package without any stops the build. The libraries of Rust can be had under the MIT license.
function Write-Notices([string]$File) {
    $texts = [ordered]@{}
    function Add-Text([string]$Name, [string]$Folder, [string]$Pattern = '^(license|notice|third-?party-?notices)(\.(txt|md))?$') {
        $own = "$root/licenses/$($Name -replace '^AWSSDK\..*', 'AWSSDK').txt"
        $files = @(if (Test-Path $own) { Get-Item $own } else { Get-ChildItem $Folder -File | Where-Object Name -match $Pattern | Sort-Object Name })
        if (-not $files) { throw "$Name has no license text. Add one as licenses/$Name.txt." }
        $text = ($files | ForEach-Object { (Get-Content $_ -Raw).Trim() }) -join "`n`n"
        if (-not $texts.Contains($text)) { $texts[$text] = @() }
        if ($texts[$text] -notcontains $Name) { $texts[$text] += $Name }
    }
    foreach ($project in 'SuperSFTP', 'SuperSFTP.Console', 'SuperSFTP.Automation') {
        $assets = Get-Content "$root/src/$project/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
        $cache = @($assets.packageFolders.Keys)[0]
        foreach ($package in $assets.targets.Values | ForEach-Object { $_.GetEnumerator() } | Where-Object { $_.Value.type -eq 'package' }) {
            $name, $number = $package.Key -split '/'
            $shipped = foreach ($kind in 'runtime', 'native', 'runtimeTargets') { if ($package.Value[$kind]) { $package.Value[$kind].Keys -notmatch '_\._$' } }
            if ($shipped -or $name -like 'Microsoft.WindowsAppSDK.*') { Add-Text $name (Join-Path $cache "$name/$number".ToLowerInvariant()) }
        }
        foreach ($pack in $assets.project.frameworks.Values.downloadDependencies | Where-Object name -in "Microsoft.NETCore.App.Runtime.$rid", 'Microsoft.Windows.SDK.NET.Ref') {
            Add-Text $pack.name (Join-Path $cache "$($pack.name)/$(($pack.version -split '[\[,]')[1])".ToLowerInvariant())
        }
    }
    $manifest = "$root/src/SuperSFTP.Terminal/Cargo.toml"
    $target = if ($rid -eq 'win-arm64') { 'aarch64-pc-windows-msvc' } else { 'x86_64-pc-windows-msvc' }
    $crates = (cargo metadata --format-version 1 --locked --filter-platform $target --manifest-path $manifest | ConvertFrom-Json).packages
    # Without the ones that only take part in the build.
    $shipped = cargo tree --locked -e 'normal,no-proc-macro' --prefix none --format '{p}' --target $target --manifest-path $manifest
    if ($LASTEXITCODE) { throw 'The libraries of the terminal could not be listed.' }
    foreach ($crate in $shipped | ForEach-Object { ($_ -split ' ')[0..1] -join ' ' } | Sort-Object -Unique | Where-Object { $_ -notlike 'supersftp-terminal *' }) {
        $name, $number = $crate -split ' v'
        Add-Text $name (Split-Path ($crates | Where-Object { $_.name -eq $name -and $_.version -eq $number }).manifest_path) '^license-mit(\.txt)?$'
    }
    Add-Text 'Symbols Nerd Font' $root # the text is in the folder licenses
    $parts = @("SuperSFTP is licensed under the GNU General Public License, version 3 or later; see LICENSE.txt.`nIt is based on WinSCP, Copyright (c) 2000-2026 Martin Prikryl, https://winscp.net, which has the same license.`n`nIt comes with the following software of others, each under its own license.`nThe notices for the standard library of Rust are in RUST-NOTICES.html.")
    foreach ($t in $texts.GetEnumerator()) { $parts += ('=' * 80) + "`n" + (($t.Value | Sort-Object) -join "`n") + "`n" + ('=' * 80) + "`n`n" + $t.Key }
    Set-Content $File ($parts -join "`n`n`n")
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
    Write-Notices "$program/THIRD-PARTY-NOTICES.txt"
    Copy-Item "$(rustc --print sysroot)/share/doc/rust/COPYRIGHT-library.html" "$program/RUST-NOTICES.html"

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
