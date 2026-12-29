# Getting started | start | E80F

SuperSFTP copies files between this computer and a server. The left panel shows this computer, the right one the server.

## Connect for the first time

1. Press **Ctrl+N**, or choose **New Tab**. The Site Manager opens.
2. Choose the **file protocol** that your provider names. SFTP is the usual one.
3. Enter the **host name**, your **user name** and your **password**, and choose **Login**.
4. The first time, the program shows the *fingerprint* of the server's key. Compare it with the one that your provider publishes. See [Host keys](#security).

Choose **Save** before you log in to keep the site for next time.

## Copy files

- Drag them from one panel to the other, or select them and press **F5**.
- **F6** moves them.
- Double-click a file to edit it. Saving uploads it again.

## Where to go from here

- [Transfers and the queue](#transfers)
- [Synchronizing directories](#synchronize)
- [Editing remote files](#editing)
- [Scripts](#scripting)
- [All keyboard shortcuts](#keys)

# Sites and login | sites | E774

The Site Manager keeps everything that is needed to connect: **Ctrl+N** opens it.

## Organize sites

- A slash in the name makes folders: `Customers/Example/Web`. Drag sites to move them.
- **Login** on a folder opens all of its sites, each in a tab.
- **Tabs, Save Workspace** remembers all open tabs under one name.
- **Tools, Import Sites** takes sites over from WinSCP, PuTTY, FileZilla and OpenSSH. Passwords and encryption keys that WinSCP saved are not taken over.
- **Tools, Export/Backup Configuration** writes all sites and settings into one file.

## Advanced settings

**Advanced…** has everything else about a site. The most used pages:

| Page | What for |
| Directories | Where to start on both sides; synchronized browsing |
| Recycle bin | Keep deleted and overwritten files on the server |
| Encryption | Encrypt files before they leave this computer |
| Connection | Timeout, keepalives, IPv4 or IPv6 |
| Proxy | SOCKS, HTTP, telnet or a local command |
| Tunnel | Reach the server through another SSH server |
| SSH | Compression, ciphers and key exchange |
| Authentication | Private key, agent, Kerberos |
| Compatibility | Settings for old SSH servers |

## Links

`sftp://user@example.com/folder/` and similar addresses open a session. **Tabs, Generate Session URL/Code** makes them. To open such links from other programs, turn them on in Preferences, **Integration**.

## When the login fails

- The host is not found, refuses the connection or does not answer: check the host name, the port and your internet connection.
- Access is denied: check user name and password. Many servers accept only keys: see [Keys](#sshkeys).
- Everything that both sides said is in **Tabs, Session Log** (Ctrl+Shift+G). Preferences, **Logging** writes it to a file.
- Old servers may need the page **Compatibility** in the advanced settings of the site.

# Host keys and certificates | security | E72E

When you connect to an SSH server for the first time, the program shows the fingerprint of its key. It proves that you talk to your server and not to somebody in between.

- Compare it with the fingerprint that the owner of the server gives you by another way, such as a web page or the phone.
- **Accept** keeps the key, and **Connect once** does not. You are not asked again as long as it stays the same.
- If a key that you accepted has *changed*, the program warns you. A server that was set up anew is a harmless reason. If you do not know the reason, do not connect, and ask the owner.

Servers with TLS (FTPS, WebDAV and S3) show a certificate. The program asks only when Windows does not trust it.

You can enter the fingerprint in advance: **Advanced…**, **Authentication**, *Accepted host keys*.

## Passwords

Saved passwords are encrypted for your Windows account, so another account cannot read them. For protection against programs that run as you, set a **master password** in Preferences, **Security**. A key with a passphrase and an agent is better than any saved password.

## Encrypted files

With a key in **Advanced…**, **Encryption**, names and contents are encrypted with AES-256 before they leave this computer. Keep a copy of the key: without it nobody can read the files. WinSCP uses the same format.

# SSH keys | sshkeys | E8D7

A key pair replaces the password. The private key stays with you, and the public key goes to the server.

1. Choose **Tabs, Generate or Convert SSH Key**, then *New key*. Ed25519 is the right type unless an old server needs RSA.
2. Give it a passphrase, and save it.
3. Connect with your password, and choose **Tabs, Install Public Key into Server**.
4. Enter the key file in **Advanced…**, **Authentication**, *Private key file*. From now on no password is needed.

## Formats

The program reads the keys of PuTTY (`.ppk`), OpenSSH and PEM. The same window converts keys to PuTTY's format and changes passphrase and comment.

## Agents

With *Attempt authentication using agent* on, the keys in **Pageant** and in the **OpenSSH agent** of Windows are tried by themselves. **Allow agent forwarding** lets commands on the server use them, too. Allow it only for servers that you trust.

## Certificates

A certificate that an authority has signed for your key goes into *Certificate to use with the key*. It can also be put into the key file: *Convert or change this key*, or `/keygen` with `/certificate`.

# Transfers and the queue | transfers | E8AB

**F5** copies the selected files to the other panel and **F6** moves them. The window that appears chooses the directory and the transfer settings. *Do not show this dialog box again* leaves it out; Preferences, **Environment** brings it back.

## Names

The end of the target is an *operation mask*. `*.*` keeps the names, `*.bak` changes the extension, and `new-*.*` puts something in front.

## Transfer settings

| Setting | Meaning |
| Transfer mode | *Binary* copies files as they are. *Text* converts line ends. *Automatic* uses text for the files that match the mask. |
| Preserve timestamp | The copy gets the time of the original |
| Set permissions | For uploads, such as 644 |
| File mask | Which files to transfer: see [File masks](#masks) |
| New and updated files only | Skips files that are not newer than those on the other side |
| Speed limit | In KB per second |

**Presets** store such settings under a name. A preset can also choose itself for certain servers, users or directories: Preferences, **Presets**.

## Background

**Copy in Background**, or the button in the progress window, puts a transfer into the queue at the bottom. You can go on working while it runs. A click with the right button pauses, removes and moves transfers and sets their speed.

## Broken transfers

Large files are transferred under a temporary name with the ending `.filepart`. If the connection breaks, the program connects again and goes on where it stopped. Copying a file again also offers to resume. This works with SFTP and FTP; the other protocols start again from the beginning.

# Synchronizing | synchronize | E117

**Ctrl+S** makes two directories the same.

| Direction | What happens |
| Remote | The server gets what is new or changed here |
| Local | This computer gets what is new or changed there |
| Both | Whichever side has the newer file wins |

- *Synchronize files* copies newer files. *Mirror files* also replaces newer files with older ones, so that the target becomes an exact copy.
- *Delete files* removes from the target what the source does not have.
- *Existing files only* never adds anything new.
- **Preview changes** first shows everything that would happen, and you can leave out single lines. Leave it on until you trust your settings.

Files are compared by their time. *File size* and *Checksum* can be used, too; a checksum has to read every file.

## Keep a remote directory up to date

**Ctrl+U** watches a local directory and uploads every change at once. This is useful when you work on a web site.

## Compare directories

**Shift+F2** selects in both panels the files that differ. **Synchronize Browsing** (Ctrl+Alt+B) makes both panels change directories together.

# Editing remote files | editing | E70F

**F4** or a double-click opens the file in an editor. When you save, the program uploads it. The file stays connected with its session as long as the editor is open.

- The built-in editor knows encodings, line ends, search and replace, and going to a line.
- Preferences, **Editors** chooses other editors, for each kind of file if you like. The first line whose mask matches is used.
- **Edit With** opens a file once in some other program.
- If somebody else has changed the file on the server in the meantime, you are asked before it is overwritten.

If the connection is lost, the editor keeps your text. Save again after connecting.

# Working in the panels | panels | E8A9

- Type the first letters of a name to jump to it. **Ctrl+Alt+F** shows only files that match a mask.
- Click a part of the path to go there. Double-click the bar to type a path.
- **Num +** and **Num -** select by a mask, and **Num \*** inverts the selection.
- The right button on the column headings shows and hides columns.
- **Ctrl+O** opens a directory by its path and keeps bookmarks. **Ctrl+B** adds the current one.
- **Alt+F7** finds files on the server or on this computer.
- **Space** calculates the size of a directory.
- **F9** shows properties: permissions, owner, group, tags, checksums.
- **Ctrl+C** and **Ctrl+V** copy between tabs, and to and from Explorer.
- Preferences, **File colors** paints names by a mask.

With **Options, One Panel (Explorer Interface)** the window has only the panel of the server.

# Terminal | terminal | E7F8

**Ctrl+Shift+T** shows and hides the terminal below the panels. It is a real one: programs such as `top`, `vim` and `less` work in it.

- For SFTP and SCP sessions the shell runs on the server and starts in the directory of the panel. Other sessions and local tabs get PowerShell on this computer.
- **+** opens another one. The button beside it opens one on this computer, whatever the session is.
- The folder button takes the shell to the directory that the panel shows. It types a `cd` command, so use it at the prompt.
- When you switch to another session, its own terminal comes to the front. Closing a session closes its terminals.
- Select text with the mouse; a double click takes a word, a triple click a line. **Ctrl+C** copies the selection, and interrupts the program when nothing is selected. **Ctrl+V** pastes.
- Some programs use the mouse themselves. Hold **Shift** to select text anyway.
- **Ctrl+click** opens a web address.

While the terminal has the keyboard, all keys go to the shell, except Ctrl+Tab and the ones that show, hide and open terminals.

Prompts such as Oh My Zsh, Oh My Posh and Starship work, with all their colors. The symbols of Nerd Fonts come with SuperSFTP, so you need not install a font, also for a shell on a server. If you prefer the look of a particular Nerd Font, choose it in Preferences, **Terminal**.

Preferences, **Terminal** has the font, the number of lines to scroll back, and the shell of this computer, such as `cmd.exe` or `wsl.exe`.

The server has to allow a shell. Accounts that are only for file transfer have none. **Commands, Run Single Commands…** runs commands without a terminal, also over FTP. **Commands, Open in PuTTY/Terminal** starts another program.

# File masks | masks | E71C

Many settings take a mask that says which files are meant.

| Mask | Matches |
| `*.html` | Names that end with .html |
| `photo-??.jpg` | A question mark is any one character |
| `[a-c]*` | Names that begin with a, b or c |
| `*.html; *.css` | Either |
| `*.* \| *.tmp; *.bak` | Everything except what stands after the line |
| `temp/` | A directory with this name |
| `\| temp/; .git/` | Everything except these directories |
| `/var/www/*.php` | Only in this directory |
| `*.log>1M` | Larger than 1 MB; also K and G |
| `*<2025-01-31` | Older than a date |
| `*>=7D` | Changed in the last 7 days; also `H`, `N` (minutes) and `Y` |

`<<`, `>>`, `;;`, `,,` and `||` stand for these characters themselves.

# Custom commands | commands | E756

Custom commands run a program on the server or on this computer with the selected files. Preferences, **Custom commands** keeps them; the menu **Files, File Custom Commands** and the menu of a file run them. **Enter command…** runs one that is not kept.

| Pattern | Stands for |
| `!` | The name of the file. The command runs once for each. |
| `!&` | All selected files, in quotes. The command runs once. |
| `!/` | The remote directory |
| `!\` | The local directory |
| `!^!` | The file selected in the local panel |
| `!?Question?default!` | Asks you for a value |
| `!@` `!U` `!#` | Host name, user name, port |
| `!P` `!K` | Password, private key file |
| `!N` `!S` | Name of the site, session URL |
| ``!`command` `` | The output of a local command |
| `!!` | An exclamation mark |

Examples: `tar -czf backup.tar.gz !&` packs the selected files, and `grep "!?Text?!" "!"` searches in them.

Local commands get copies of remote files when they need them.

# Scripts | scripting | E943

`SuperSFTP.Console.exe` runs without a window. It understands the scripts and switches of WinSCP.

```
SuperSFTP.Console.exe /ini=nul /log=C:\logs\web.log /command ^
  "open sftp://user@example.com/ -hostkey=""SHA256:..."" -privatekey=C:\keys\web.ppk" ^
  "synchronize remote C:\web /var/www -delete" ^
  "exit"
```

- **Tabs, Generate Session URL/Code** writes this for the current session: as a script, a batch file, for PowerShell or in C#.
- The program returns 0 when everything worked, and 1 when something failed. Check it: `if %ERRORLEVEL% neq 0 …`
- `/ini=nul` ignores your saved sites and settings, so that the script does not depend on them. Then the fingerprint of the server has to be given.
- Unattended scripts begin with `option batch abort` and `option confirm off`. With `/script` and `/command` this is the default.
- `/xmllog=<file>` writes what was done in a form that programs can read.
- In a script file, `%1%` and `%NAME%` stand for parameters and environment variables, and `%TIMESTAMP#yyyy-mm-dd%` for the time. In a *batch file* every `%` has to be doubled.

To run a script regularly, make a task for it in the Task Scheduler of Windows.

See also [Commands of scripts](#scriptcommands), [Command line](#commandline) and [Programs](#automation).

# Use from programs | automation | E9F5

The library **SuperSFTP.Automation** lets programs transfer files. Its classes and members have the names of WinSCP's .NET assembly, so existing code needs little more than another namespace.

```
using SuperSFTP.Automation;

var options = new SessionOptions
{
    Protocol = Protocol.Sftp,
    HostName = "example.com",
    UserName = "user",
    SshPrivateKeyPath = @"C:\keys\web.ppk",
    SshHostKeyFingerprint = "SHA256:...",
};
using var session = new Session();
session.Open(options);
session.PutFiles(@"C:\web\*", "/var/www/").Check();
```

Reference `SuperSFTP.Automation.dll` from the folder of the program. It needs .NET 11. No other program is started.

## PowerShell, VBScript, Excel and others

They use the library through COM. Setup registers it. With the portable version, turn on *Let scripts and other programs use SuperSFTP* in Preferences, **Integration**.

```
$options = New-Object -ComObject SuperSFTP.SessionOptions
$options.HostName = 'example.com'
$options.UserName = 'user'
$options.Password = 'secret'
$options.SshHostKeyFingerprint = 'SHA256:...'

$session = New-Object -ComObject SuperSFTP.Session
try {
    $session.Open($options)
    $session.PutFiles('C:\web\*', '/var/www/').Check()
    foreach ($file in $session.ListDirectory('/var/www').Files) { $file.Name }
}
finally { $session.Dispose() }
```

- Choices are numbers, or their names as text: `$options.Protocol = 'Ftp'`.
- `SuperSFTP.TransferOptions`, `SuperSFTP.FilePermissions` and `SuperSFTP.RemotePath` are the other objects that can be created.
- Handlers of events are set with `session.SetEventHandler "FileTransferred", GetRef("OnFile")`.
- `FindRemoteFiles` takes the place of `EnumerateRemoteFiles`.

# Problems and answers | problems | E9CE

## A transfer stops or is slow

- Preferences, **Endurance** sets how long the program tries to reconnect.
- If long pauses break the connection, turn on *Keepalives* in **Advanced…**, **Connection**.
- For large files over long distances, *Use several connections for a single transfer* in Preferences, **Background** can help.

## Permission denied

Your user may not write there. Upload to a directory of your own and move the files with a command, or ask the administrator. For servers where you may use `sudo`, set *SFTP server* in **Advanced…**, **SFTP / Shell** to something like `sudo /usr/lib/openssh/sftp-server`.

## Names look wrong

Set *UTF-8 encoding for file names* on the page **Environment** of the advanced settings to On or Off.

## FTP connects, but shows no files

Turn *Passive mode* on or off in **Advanced…**, **FTP**. A firewall that blocks the data connection is the usual reason.

## Text files have wrong line ends

Set *Transfer mode* to *Automatic* or *Text*.

## Where are my settings?

In `%APPDATA%\SuperSFTP`, or in the folder `Settings` beside a portable program.

## Find out more

The session log says what happened: **Tabs, Session Log**. *Debug* levels in Preferences, **Logging** say more. The log can contain names of files and servers; read it before you give it to somebody. [WinSCP's documentation](https://winscp.net/eng/docs/) explains many things that work the same here.
