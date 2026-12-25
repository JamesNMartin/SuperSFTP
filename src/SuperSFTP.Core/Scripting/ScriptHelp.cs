namespace SuperSFTP.Core.Scripting;

/// <summary>What the commands of scripts do.</summary>
public static class ScriptHelp
{
    private const string Transfer = """
          -speed=<KB/s>          Limit the transfer speed
          -transfer=<mode>       binary, ascii or automatic
          -filemask=<mask>       Transfer only what matches, e.g. "*.txt; *.htm | temp/"
          -resumesupport=<state> on, off or a threshold in KB
          -rawtransfersettings name=value ...
                                 Any transfer setting, named as in WinSCP's INI file
        """;
    private const string Copy = $"""
          -delete                Delete the source after the transfer
          -resume                Resume the target file (single file only)
          -append                Append to the target file
          -preservetime          Preserve the timestamp
          -nopreservetime        Do not preserve the timestamp
          -neweronly             Transfer new and updated files only
          -latest                Transfer only the most recent of the files
        {Transfer}
        """;
    private const string Permissions = """
          -permissions=<mode>    Set permissions (octal)
          -nopermissions         Keep default permissions
        """;

    public static readonly (string Name, string Summary, string Text)[] All =
    [
        ("call", "Executes an arbitrary remote shell command", "call <command>\n  Runs a command in the remote shell (SFTP, SCP), or sends a protocol command (FTP).\n  The command must not need input.\nalias: !\nexample:\n  call touch index.html"),
        ("cd", "Changes the remote working directory", "cd [ <directory> ]\n  Without a directory, returns to the home directory."),
        ("checksum", "Calculates the checksum of a remote file", "checksum <algorithm> <file>\nexample:\n  checksum sha-256 index.html"),
        ("chmod", "Changes permissions of remote files", "chmod <mode> <file> [ <file2> ... ]\nexample:\n  chmod 644 *.html"),
        ("close", "Closes a session", "close [ <session> ]\n  Closes the session with the number, or the active one."),
        ("cp", "Duplicates remote files", "cp <file> [ <file2> ... ] [ <directory>/ ][ <newname> ]\n  A target directory must end with a slash. The new name can be an operation mask.\nexample:\n  cp *.html /home/backup/*.bak"),
        ("echo", "Prints a message", "echo <message>"),
        ("exit", "Closes all sessions and ends the program", "exit\nalias: bye"),
        ("get", "Downloads files", $"get <file> [ [ <file2> ... ] <directory>\\[ <newname> ] ]\n  A target directory must end with a backslash. Use .\\ for the local working directory,\n  and - to write a single file to the standard output.\naliases: recv, mget\nswitches:\n{Copy}\nexamples:\n  get index.html\n  get *.html *.png d:\\www\\*.bak"),
        ("help", "Displays help", "help [ <command> ... ]\nalias: man"),
        ("keepuptodate", "Continuously mirrors local changes to the server", $"keepuptodate [ <local directory> [ <remote directory> ] ]\n  Watches until Ctrl+C.\nswitches:\n  -delete                Delete obsolete files\n{Permissions}\n{Transfer}"),
        ("lcd", "Changes the local working directory", "lcd <directory>"),
        ("lls", "Lists a local directory", "lls [ <directory> ]\\[ <wildcard> ]"),
        ("ln", "Creates a remote symbolic link", "ln <target> <symlink>\nalias: symlink"),
        ("lpwd", "Prints the local working directory", "lpwd"),
        ("ls", "Lists a remote directory", "ls [ <directory> ]/[ <wildcard> ]\nalias: dir"),
        ("mkdir", "Creates a remote directory", "mkdir <directory>"),
        ("mv", "Moves or renames remote files", "mv <file> [ <file2> ... ] [ <directory>/ ][ <newname> ]\n  A target directory must end with a slash. The new name can be an operation mask.\nalias: rename"),
        ("open", "Connects to a server", """
            open <site>
            open sftp|scp|ftp[es]|dav[s]|s3 :// [ <user> [ :<password> ] @ ] <host> [ :<port> ]
            switches:
              -privatekey=<file>         SSH private key
              -hostkey=<fingerprint>     Fingerprint of the SSH host key; several separated by ;,
                                         or acceptnew to trust a server on the first visit
              -certificate=<fingerprint> Fingerprint of the TLS certificate
              -clientcert=<file>         TLS client certificate
              -passphrase=<phrase>       Passphrase of the private key
              -passive=on|off            FTP passive mode
              -implicit, -explicit       FTP over TLS
              -timeout=<seconds>         Server response timeout
              -username=<user>, -password=<password>
              -newpassword=<password>    Changes the password while connecting
              -rawsettings name=value ...
              -filezilla                 Take the site from FileZilla
              -passwordsfromfiles        Password switches name files with the passwords
            examples:
              open mysite
              open sftp://user@example.com:2222/ -hostkey="SHA256:..."
            """),
        ("option", "Sets or shows script options", """
            option [ <option> [ <value> ] ]
              echo          on|off                 Print each command
              batch         on|off|abort|continue  Never ask. With abort, stop at the first error; with continue, ignore errors
              confirm       on|off                 Confirm overwriting
              reconnecttime off|<seconds>          How long to try to restore a broken session
              failonnomatch on|off                 Fail when a mask matches nothing
            """),
        ("put", "Uploads files", $"put <file> [ [ <file2> ... ] <directory>/[ <newname> ] ]\n  A target directory must end with a slash. Use ./ for the remote working directory,\n  and - as the file to read the standard input.\naliases: send, mput\nswitches:\n{Permissions}\n{Copy}\nexamples:\n  put -permissions=644 *.html /var/www/"),
        ("pwd", "Prints the remote working directory", "pwd"),
        ("rm", "Removes remote files", "rm <file> [ <file2> ... ]\nswitch:\n  -onlyfile              Never treat the name as a mask"),
        ("rmdir", "Removes remote directories", "rmdir <directory> [ <directory2> ... ]"),
        ("session", "Lists sessions or selects one", "session [ <session> ]"),
        ("stat", "Shows attributes of a remote file", "stat <file>"),
        ("synchronize", "Synchronizes a remote directory with a local one", $"""
            synchronize local|remote|both [ <local directory> [ <remote directory> ] ]
              The first parameter says which side is changed. Overwriting is never confirmed.
            switches:
              -preview               Only list the changes
              -delete                Delete obsolete files
              -mirror                Also replace newer files by older ones; not for 'both'
              -criteria=<criteria>   none, or a list of time, size and checksum, such as time,size
            {Permissions}
            {Transfer}
            example:
              synchronize remote -delete d:\www /var/www
            """),
    ];
}
