# SuperSFTP

A file transfer client for Windows, based on [WinSCP](https://winscp.net) and rewritten in C# on .NET 11 and WinUI 3, with a terminal in Rust and WinSCP's
features and two-panel layout. It is not made or endorsed by the WinSCP project.

![Main window](docs/main-light.png)

- **Protocols:** SFTP, SCP, FTP, FTPS, WebDAV and S3
- **Transfers:** resume, background queue, speed limit, presets, file masks, text mode, automatic reconnect
- **Synchronization:** both ways or mirror, with a preview; keep a remote directory up to date; compare directories
- **Editing:** internal editor or any other, with upload on save
- **Sites:** folders, workspaces, bookmarks, import from WinSCP, PuTTY, FileZilla and OpenSSH
- **Terminal:** a real one below the panels, on the server or on this computer, drawn on the graphics card, with Nerd Font symbols
  and true color for prompts such as Oh My Zsh, Oh My Posh and Starship
- **Automation:** WinSCP's script language and command line, XML logs, generated scripts and C# code, a library for .NET and COM
- **Keys:** make and convert SSH keys, install them on a server, SSH certificates, agents, Kerberos
- **Languages:** English, German, French and Spanish
- **Security:** host key and certificate checks, stored passwords encrypted for your Windows account or with a master password, encrypted remote files in WinSCP's format

[docs/parity.md](docs/parity.md) compares it with WinSCP feature by feature, including what is missing.

## Build and run

You need Windows 10 1809 or later, the .NET 11 SDK, [Rust](https://rustup.rs) 1.88 or later and the C++ build tools of Visual
Studio, which Rust uses for linking.

```powershell
dotnet run --project src/SuperSFTP
```

To build a setup program and a portable archive, which bring everything they need, into `artifacts` (for ARM64, Rust needs
`rustup target add aarch64-pc-windows-msvc` first):

```powershell
./package.ps1 -Architecture x64,arm64
```

- **Setup** installs for the current user, without administrator rights. `/silent` asks nothing, `/folder=<folder>` chooses the place.
  The files are not signed, so Windows warns about them.
- **Portable** keeps its settings in the `Settings` folder beside the program. Delete that folder to use `%APPDATA%\SuperSFTP`.

`SuperSFTP.exe` is the program with windows and `SuperSFTP.Console.exe` the one for scripts:

```powershell
SuperSFTP.Console.exe /command "open sftp://user@example.com/" "put C:\site\* /var/www/" "exit"
```

`SuperSFTP.Console.exe /help` lists the switches, and `help` inside the console the commands.

Settings are in `%APPDATA%\SuperSFTP`. `/ini=<folder>` uses another folder and `/ini=nul` none.

## Tests

```powershell
./run-tests.ps1 -Servers
```

`-Servers` starts disposable SSH, FTP, WebDAV and S3 servers in Docker, on loopback addresses only. Without them the
integration tests are skipped. Stop them with `docker compose -f tests/server/compose.yaml down`.

`tests/kerberos/run.sh` checks the Kerberos login in a container with its own Kerberos server.

## Languages

A language is one file in `src/SuperSFTP/Translations`, such as `de.json`: `$name` holds its name, and every English text its
translation. Texts without one stay English. Users can put a file into a `Translations` folder in their settings folder, too.

## Releases

Every push to `main` makes a release on GitHub: the workflow in `.github/workflows/release.yml` builds the setup programs and
portable archives for x64 and ARM64 and publishes them with their checksums. The last number of the version goes up by one
each time. For a bigger step, such as `0.2.0`, raise `Version` in `Directory.Build.props`. A commit message with `[skip ci]`
makes no release.

The program looks for updates at the address `UpdateFeed` in `Directory.Build.props`. A copy published elsewhere needs its own
address there, or none, which switches the check off.

## Code

| Folder | Content |
| --- | --- |
| `src/SuperSFTP.Core` | Protocols, transfers, synchronization, scripting and settings. No user interface. |
| `src/SuperSFTP` | The WinUI 3 program |
| `src/SuperSFTP.Terminal` | The terminal, a library in Rust: control sequences, drawing with Direct2D, and shells on this computer |
| `src/SuperSFTP.Console` | The console program |
| `src/SuperSFTP.Automation` | The library for .NET programs, and the COM server for scripts |
| `src/SuperSFTP.Setup` | The setup file: unpacks the program, which then installs itself |
| `tests` | Unit and integration tests, and the test servers |

## License

GNU General Public License, version 3 or later; see [LICENSE](LICENSE).

SuperSFTP is based on WinSCP, Copyright (c) 2000-2026 Martin Prikryl, which has the same license. It is a modified version:
since December 2026, WinSCP's settings, file masks, session addresses, encryption and scripting have been rewritten in C# after
its [source code](https://github.com/winscp/winscp), and the windows have been made anew. WinSCP's icons are not used, since
they are not under that license.

SSH.NET, FluentFTP, the AWS SDK, .NET, the Windows App SDK, the symbols of Nerd Fonts and others come under their own licenses. The downloads have them in
`THIRD-PARTY-NOTICES.txt` and `RUST-NOTICES.html`, which `package.ps1` puts together. The folder `licenses` holds those of the font, and those that the NuGet packages leave out.
