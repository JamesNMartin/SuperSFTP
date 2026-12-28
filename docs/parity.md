# Compared with WinSCP

Works = implemented. The integration tests run the engine against real servers; the windows were tried by hand.

## Works

| Area | Notes |
| --- | --- |
| SFTP, SCP, FTP, FTPS, WebDAV, S3 | Listing, transfers, rename, delete, folders; permissions, links and checksums where the protocol has them |
| Login | Password, keyboard-interactive, private keys (OpenSSH, PuTTY), SSH certificates, Pageant and OpenSSH agent, Kerberos (GSSAPI), agent forwarding |
| Proxies and tunnel | SOCKS4, SOCKS5, HTTP; telnet and local command for SSH; SSH jump host |
| Transfers | Resume, temporary names, queue, several connections for one large file, move to the background, speed limit, presets, masks, text mode, permissions, overwrite questions |
| Synchronization | Both, remote, local; mirror; timestamps; by time, size or checksum; preview; keep up to date |
| Two-panel window | Tabs, local tabs, tree, thumbnails, filter, file colors, bookmarks, synchronized browsing, command line, custom commands |
| Explorer window | One panel; files are uploaded from Explorer or with the Upload commands |
| Terminal | A panel with several terminals, on the server or on this computer. WinSCP has none and starts PuTTY, which works here, too. |
| Editor | Internal and external, several files, upload on save |
| Encrypted files | AES-256, the same format as WinSCP |
| Keys | Make, convert, change passphrase and comment, add a certificate (window and `/keygen`), install on a server (window and `/copyid`) |
| Scripts and command line | WinSCP's script commands and switches, among them `/batchsettings`, `/fingerprintscan`, `/refresh`, `/explore`, `/rawtransfersettings`; XML log |
| Automation library | `SuperSFTP.Automation`, for .NET and as COM classes, with the classes and members of WinSCP's assembly |
| Workarounds for old SSH servers | Old group exchange (found automatically for OpenSSH 2.2, 2.3 and 2.5), long algorithm lists, servers that drop early data, ignore messages |
| Help | Pages with search, F1 in every window |
| Import | WinSCP (registry and INI), PuTTY, FileZilla, OpenSSH |
| Windows | Setup program, portable folder, links such as `sftp://`, "Send to" menu, notification area, update check |
| Languages | English, German, French, Spanish; more can be added as files |

## Different

| WinSCP | SuperSFTP |
| --- | --- |
| Classic toolbars that can be moved | WinUI 3 commands that can be shown or hidden in groups |
| Settings in the registry or an INI file | JSON files in `%APPDATA%\SuperSFTP`, or in a `Settings` folder beside the program |
| COM library loaded into the calling program | A program of its own, `SuperSFTP.Automation.exe`, so 32-bit and 64-bit callers use the same one. Switch it on under Preferences > Integration. |
| Names `WinSCP.*` for COM and the .NET namespace | Names of its own, so both programs can be installed side by side. Scripts need the names changed. |
| `/rawconfig` lasts for one run | In the window, the values are saved on exit. In the console they are not. |
| Console window for commands | "Run Single Commands" runs one command at a time, as in WinSCP. Programs that need a terminal, such as `top`, work in the terminal panel. |
| Update check asks winscp.net | Asks GitHub for the newest release of SuperSFTP. The address is `UpdateFeed` in `Directory.Build.props`. |
| Dozens of languages | Four. Script and console output is always English. |

## Missing

- Most of PuTTY's other workarounds (`Bug...` settings). They are read and ignored: they concern things that this SSH
  library does not do, or SSH-1. "Drops what it receives before its greeting" has no effect through a SOCKS or HTTP proxy.
- The help pages are in English in every language.
- Dragging or pasting out of the program always copies the server's files; it never moves them.

Resuming transfers does not work over WebDAV, S3 and SCP, nor for encrypted files. WinSCP does not resume over those protocols either.

## Not verified

- Dragging with a real mouse. Dropping the server's files on a folder was tried without one, in a separate process that
  used Explorer's own drop code. Dropping files from Explorer on the program was not tried; pasting them was, and works.
- Kerberos with the Windows account. A test logs in with a ticket, but on Linux.
- The agent service that comes with Windows. The tests use an agent of their own that speaks the same protocol, on the same pipe.
- Amazon's own S3: the tests use a compatible local server
- The ARM64 build and setup program compile but have not been run
- The translations were not read by native speakers
