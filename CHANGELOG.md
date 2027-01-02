# Changelog

Newest version first. For everything NexusSSH can do, see [FEATURES.md](FEATURES.md).

## 0.8.5 – 2027-01-02

- **See where the terminal is:** the file list highlights the folder the terminal is in, even if the file browser does not follow
  it. The shell has to report its folder; the help has the line for bash and now a button to copy it
- **Fixed (Windows):** dragging files or folders from the server into Explorer did nothing when the mouse was moved quickly:
  Explorer showed no "Copy to …" and nothing was downloaded
- **Fixed:** the line for bash in the help on "Follow the terminal folder" replaced the prompt of Oh My Bash and similar setups. The
  new line keeps it, and folders with a `%` in their name are followed correctly. If you added the old line to your `~/.bashrc`,
  replace it

## 0.8.4 – 2026-12-29

- **Fixed (Windows):** an update could sit at "Closing applications..." for 30 seconds while AI tools had the MCP server of
  NexusSSH (`nexusssh-mcp`) running. The setup now ends it right away
- **Fixed (Linux):** the app could now and then freeze for good while starting, before the terminal appeared (since 0.8.0)
- **Fixed:** Help → "New in version …" still showed the news of 0.6.0; it now lists what is new in 0.8, on Linux too

## 0.8.3 – 2026-12-29

- **Fixed (Linux):** on systems with FreeType 2.14 or later (Ubuntu 26.04, for example) the app crashed on its first start after a font
  had been installed ("free(): invalid pointer"); the second start worked

## 0.8.2 – 2026-12-28

- **Security:** the SSH library (russh 0.67.1) now also checks the host key when a running connection negotiates new keys, and
  refuses channels a server opens without being asked
- **Faster over long distances:** downloads and terminal output over a connection with 40 ms of delay ran about 1.7 times as
  fast in our measurements
- **Updated:** .NET runtime 10.0.16 with its security fixes, Windows App SDK 2.7.2, Avalonia 12.2.2 (Linux)
- **Uploads come into view:** when you upload files, the bottom pane switches to "Transfers" and scrolls to the first of
  them. If the pane is closed, it stays closed and scrolls there the next time you open it

## 0.8.1 – 2026-12-11

- **Fixed (Windows):** "Update now" did nothing while an AI tool had the MCP server of NexusSSH (`nexusssh-mcp`) running: the
  setup could not replace its files and stopped without a word. The setup now closes it, and if an update does not get
  installed, the update notice says so after the restart

## 0.8.0 – 2026-12-10

- **Linux version (preview):** NexusSSH now runs on Linux too – x64 and ARM64, as a `.tar.gz` archive (`install.sh` /
  `uninstall.sh` into `~/.local`), a `.deb` package for Debian and Ubuntu and an `.rpm` package for Fedora and openSUSE.
  Terminal (WebKitGTK), SFTP browser with transfers, the editor and the viewer (also PDF, through Poppler), server stats,
  tunnels, split terminals, the local terminal, saved commands, extensions and plugins, AI access over MCP (a private Unix
  socket), the keyring of the desktop (Secret Service) and input methods such as Pinyin over `ibus` or `fcitx` work as on
  Windows. Tested on Debian 13 (GNOME, Plasma, Xfce, sway), Ubuntu 26.04, Fedora 44 and a Raspberry Pi 5. It is a preview:
  please report what does not work. Not yet on Linux: dragging files out of the app, per-app zoom, the PuTTY/WinSCP
  registry import, serial ports and the in-app installer (the update notice opens the release page)
- **Smaller program**: the executable is about 6 MB smaller and starts faster
- **Keep timestamps and permissions when transferring** (Settings → Transfers, off by default): files keep their
  modification time in every direction, from server to server also their permissions; "skip what has the same size"
  and folder sync then require the same age where the time arrives and the server names it to the second, elsewhere "not
  older" as before. Over FTP where the server knows `MFMT` (not vsftpd or IIS). Saving from the editor sends only the
  content, so the file on the server keeps its permissions
- **Shell integration** (OSC 133): when the shell marks its commands, Ctrl+PgUp/PgDn jump to the previous and next
  command, "Copy output of last command" (command palette) copies exactly that output, and a failed command gets a
  red bar at the left edge. fish 4.0 and later does this by itself; Help → "Shell integration" has the lines for
  bash and zsh. Only positions are kept, nothing that is typed
- **Adjustable scrollback** (Settings → Terminal): how many lines each terminal keeps, from 1,000 to 500,000
  (10,000 as before). Applies at once, also to open terminals. Above 50,000 lines the setting says how much memory a
  full terminal needs
- **Implicit FTPS uses the profile's connection settings:** the connect timeout and the address family (IPv4/IPv6)
  now apply to implicit FTPS too, as they already did for plain FTP and explicit FTPS – made possible by our
  contribution to suppaftp 13.1.0
- **Changed:** a failed upload of a new file leaves its partial file (`.nexus-part`) on the server for "Retry"; removing the row removes only
  what lies on this computer (an existing file is still written in place). A file named like another one's partial file is
  left out of a folder, and the log says so
- **Changed:** the host key question warns when the server is known with a key of another kind (as a replaced server
  would look), and when it warns – also for a changed key – "Connect" works only after ticking "I understand"
- **Changed:** questions that open by themselves (host key, password, "already exists", sync, excludes, a command of an AI
  tool, attaching to tmux/screen) ignore keys and clicks for a short quiet moment, so typing meant for the terminal no
  longer answers them
- **Updated:** suppaftp 13.1.0, russh-sftp 4.0.0 (contains our fix for servers that answer with an unknown status
  code; NexusSSH already worked around it)
- **Changed:** confirmations you trigger yourself (delete, remove, leave the editor) accept the first click; only unexpected
  prompts keep the short input pause
- **Faster:** comparing two large files of the same size finds a difference near the end without reading everything first
- **Fixed:** "Retry" could produce a file mixed from two versions when the source had changed with the same size and the
  listing names times only roughly or not at all (FTP without `MLSD`, servers without SFTP), and between two servers; the
  editor and the viewer now notice such a change, too, and copies and files dragged to Explorer no longer get 1970
- **Fixed:** a terminal moved to its own window and back while it was busy could lose its history, stop after 1 MiB of
  output or stay missing in the main window; a paused SSH or Telnet session could stand still for ever when typing or
  resizing at the same time; after taking a terminal back the server could keep the wrong size
- **Fixed:** a menu or the command palette could act on another tab than the one it was opened for (for instance when the
  server ended the tab meanwhile); the palette now says so and waits a moment before Enter counts for the tab now active
- **Fixed:** a file action with a question before it (delete, rename, upload, download, paste, …) could act on another
  folder or another server when the folder or the connection changed while the question was open, and a download into the
  local column could land in another local folder; transfers now go to the folder that was asked about, and what can no
  longer be done is said
- **Fixed:** a question of a server (password, host key, keyboard-interactive) now closes when its connection ends,
  instead of staying open until answered
- **Fixed:** two transfers to the same target at the same time (two downloads of one file, two uploads, a folder and a
  file inside it) could write into one file and both report "completed" with mixed content; now the second one waits and then
  ends with "written by another transfer" instead of overwriting what the first one brought ("Retry" leaves it out, too)
- **Fixed:** "Send to server" between two tabs of one server in the same folder, or over two accounts or names of one
  server, emptied the file and reported "completed"; likewise an upload whose local file lies on a share of the same
  server. A file with the same content is now left as it is instead of being written onto itself (only its time
  is set, unless timestamps are kept)
- **Fixed:** after saving from the editor failed or was cancelled, the next save could overwrite a newer file on the server
  without asking
- **Fixed:** settings, open tabs and the window's place were saved only when the window closed, so a crash or the end of
  the Windows session lost what changed since the start; they are now saved a moment after each change
- **Fixed:** a `known_hosts` file that could not be read counted as empty, so a changed host key looked like a first
  contact; now the question says "Host key cannot be checked" and names the file and why. A host name written in capitals
  now finds the entries `ssh` wrote in lower case, and "line N" in the warning counts comment lines too
- **Fixed:** a server known only by its RSA key (also from `~/.ssh/known_hosts`) that offered an Ed25519 key as well was
  asked about as unknown
- **Fixed:** a transfer from server to server was remembered as an upload, so "Retry" after a restart began from the start
- **Fixed (Windows):** the image viewer now checks an image's dimensions before decoding it and shows a notice instead of
  trying to load oversized images that could crash the app
- **Fixed (Windows):** a detached terminal window now uses the cleaned tab title instead of raw text sent by the server
- **Fixed (Windows):** keyboard shortcuts pressed in a detached terminal window are now filtered so they no longer act
  unseen on the main window (for example switching or closing another tab)
- **Fixed (Windows):** the built-in viewer editor no longer takes focus after loading while a connection prompt is open
- **Fixed:** plugin output patterns could miss matching lines under heavy load when a regular expression took longer than
  100 ms to prepare; the time limit is now one second
- **Fixed:** a paused terminal no longer holds up file transfers, server stats, tunnels and keepalive on the same connection
- **Fixed:** downloading a file while it is being uploaded can no longer end with a shortened file reported as complete
- **Fixed:** keys typed right after opening the command palette no longer reach the shell while the terminal is busy
- **Fixed:** settings written by a newer version keep their unknown fields; saving retries with growing pauses after errors
- **Fixed:** copying a folder on an FTP server no longer sets a wrong folder time from an ambiguous listing
- **Fixed:** moving a terminal to another window or pane while it prints a lot no longer loses output
- **Fixed (Windows):** a crashed or hanging terminal page shows a "Reload" card instead of leaving the session stuck
- **Fixed (Windows):** a dead key (`^`, `´`, `` ` ``) typed while a prompt that opened by itself was still ignoring input no
  longer attaches to the first character typed afterwards (a password `demo` arrived as `^demo`)
- **Fixed (Windows):** if the app hung for a moment just as a password prompt opened, keys typed meanwhile could land in the
  password field once it caught up; the pause now counts from when a key was pressed

## 0.7.0 – 2026-11-23

- **Plugins** (`.nxplugin`, Settings → Extensions): code as WebAssembly, run sealed off in the core without access to
  files, network or passwords. You tick which permissions a plugin gets; its commands show up in the command palette
  and their results as text and tables. With permission it can read files of the active session and suggest
  commands on its server – each command only runs after you approve it. Plugins can react when a session connects
  or disconnects and watch the output for their patterns. A plugin that misbehaves is switched off. To write one:
  a Rust SDK, an example plugin and a guide in [`docs/plugins.md`](docs/plugins.md)
- **Extension packages** (`.nxext`, Settings → Extensions): install color schemes, saved commands, highlighting rules
  and completion for more programs from one file – no code. A preview shows everything first; commands from a
  package only run after you allow them. "Save as package" passes your own on
- **Update from the app:** "Update now" in the notice about a new version downloads the setup from GitHub, checks it
  against the size and SHA-256 GitHub names, closes NexusSSH, installs the new version and starts it again – after
  asking, and only for an installed app
- **Authorized keys on the server** (command palette, on a connected SSH session): see which keys may sign in to
  the account – type, fingerprint, comment and options, with your own key files recognised and the profile's key
  marked – remove one, or add one of your own keys. Both go over SFTP, so they also work on Windows servers and on
  accounts without a shell; removing takes out exactly that one line, and if the file changed since it was shown,
  nothing is removed
- **Activity and silence on the tab:** a dot on a tab whose session printed something while you looked elsewhere;
  "Watch for silence" in the tab menu tells you – with a clock on the tab and a Windows notification – when a
  session has been quiet for a set time, e.g. when a long build is done
- **Always ask before pasting several lines** (Settings → Terminal, off by default): until now the app only asked
  when the shell would run each pasted line at once; with the switch it also asks when the shell waits for Enter
- **Clicking a Windows notification brings NexusSSH to the front.** Until now the click did nothing: the Windows
  App SDK could not register the app for it (fixed in the SDK), and Windows did not let the window come forward
- **Fixed:** starting NexusSSH while it was already running opened a second app next to the first. The two
  overwrote each other's settings when closed – a server released for MCP in one window could be gone again – and
  AI tools kept talking to the first one, so a server released in the new window never showed up there. Now only
  one NexusSSH runs per data folder: starting it again brings the running window to the front. If NexusSSH was
  just closed and is still shutting down, the new start waits for it and then opens; if the running one does not
  respond at all, the new start says so instead of opening a second one
- **Fixed:** switching a tunnel off and on again quickly could leave it in the wrong state – running although it was
  switched off, or "port already in use" because the old listener had not let go of the port yet. The last switch
  now always wins, and a tunnel that is off has freed its port
- **Fixed:** right after the app gave up listing a huge folder on the server, the next folder could fail with
  "the directory lists more entries than this app reads" (seen once in a test run). Each listing now counts only
  the answers to its own requests
- **Fixed:** on a Windows server whose SSH login shell is Windows PowerShell, a command run by an AI tool
  (`run_command`) reported exit code 1 whenever it failed, instead of its real code
- **Updated:** Windows App SDK 2.7.0, russh 0.65.3, suppaftp 13.0.0 (FTP). FileZilla Server's directory listings
  are now read by the FTP library itself

## 0.6.1 – 2026-11-20

- **Fixed:** dropping files from the server list onto a ZIP file in Explorer showed an Explorer error ("The
  specified directory … is empty"). Explorer now simply does not accept the drop there, as before 0.6.0 – it never
  took files from the app into an archive. Download first, then add to the archive

## 0.6.0 – 2026-11-20

- **Dragging into Explorer downloads directly.** Files and folders dragged from the server list into an Explorer
  window, onto a folder in it or in the navigation pane, or onto the desktop are now downloaded by the app itself
  into that folder – with progress and Cancel in its transfers and its own question before overwriting, without
  Explorer's copy dialog that sat at "Calculating time" until everything was loaded. Folders with paths over 259
  characters or more than 20,000 files no longer fail. Other programs, such as a browser, get the files as before
- **Known limits:** dropping onto a ZIP file in Explorer shows an error from Explorer and downloads nothing (fixed
  in the next version: the drop is not accepted there, as before). Copying (Ctrl+C) and pasting into Explorer still
  shows Explorer's copy dialog

## 0.5.0 – 2026-11-19

- **Deleting shows in the bottom bar like a transfer.** Deleting on the server – and "Delete permanently" in the
  local column – no longer seems to do nothing for minutes on a large folder: the Transfers pill shows a bin, the name
  and how many items are already gone ("node_modules · 1,234 deleted"), then "deleted" in green or "delete failed" in
  red. Each deletion has a row in the transfers with its count and a **Cancel** button that stops after the current
  item. Several selected items are one deletion, and the app stays usable meanwhile

## 0.4.0 – 2026-11-19

- **Transfers show in the bottom bar.** While an up- or download runs, the Transfers pill turns blue and shows the
  direction, the file name (or how many), the percentage and a thin progress bar; the tooltip adds server, speed and
  time left. Afterwards it says how it went: done stays green for five seconds, a failure stays red until clicked,
  paused shows amber. Screen readers hear the change of state, not every percent
- **Fixed:** closing the window could leave sessions, the core and a `mosh-server` on the server running
- **Fixed:** on servers with a low `MaxSessions`, closed tabs kept their channel taken, and right after connecting a
  command could be typed into a non-POSIX shell such as fish. Commands now wait for a free channel instead
- **Fixed:** errors from commands on Windows servers (Windows PowerShell 5.1) came back as CLIXML instead of text
- **Fixed:** AI access (MCP) answers could exceed their size limit, for example for long command output
- **Fixed:** the folder headings in the saved commands sat a few pixels too low

## 0.3.0 – 2026-11-16

- **Select files by drawing a frame**, like in Explorer: in the server list and the local one, press next to a name or
  below the last row and drag. Ctrl adds to the selection, Shift extends it, Esc cancels, and the list scrolls along at
  its edges. Dragging on an icon or name still moves the files

## 0.2.0 – 2026-11-08

- **AI access: the prompt for a command shows its time limit.** The "Decline" button counts down, a bar below the
  command shows the same, and the limit (30 seconds to 5 minutes, two by default) is set under Settings → AI access
- **AI access: "Always allow".** A command can be allowed permanently from the prompt – exactly that text on that
  server, no patterns. It then runs without asking in a channel of its own, never typed into your terminal. The
  allowed commands are listed under Settings → AI access, where they can be removed; ending a server's release removes
  them as well
- **Settings and help close on "Home" or a tab.** Before, a click there changed what lay behind the page, and the page
  stayed in front

## 0.1.1 – 2026-11-08

- **Fixed:** after a reconnect, a terminal kept the modes of a program that was running when the connection dropped
  (htop, vim, tmux). Mouse clicks then showed up as text like `0;64;34M` at the shell prompt. A reconnect now switches
  mouse reporting and the alternate screen off and soft-resets the terminal; its content stays

## 0.1.0 – 2026-11-06

The first public release: a Windows SSH client with a built-in SFTP file manager, a lightweight alternative to
MobaXterm. WinUI 3 front end, Rust core, shipped as a Native AOT build with a per-user installer (no admin rights).

- **Terminal:** tabs in the title bar, up to sixteen terminals split in any arrangement, search across terminals,
  eight color schemes, saved commands (snippets) in folders, a command palette (`Ctrl+Shift+P`), tmux control mode,
  terminals in their own windows, and suggestions while typing. Typing `exit` closes the tab
- **Connections:** SSH with key files, the SSH agent (Windows OpenSSH agent or Pageant, also keys held in Bitwarden
  or Vaultwarden), passwords and 2FA prompts; chained jump hosts, agent forwarding (off by default), local, remote
  and dynamic (SOCKS) tunnels, X11 forwarding, Mosh, Telnet, serial ports, FTP and FTPS, and local terminals
  (PowerShell, Command Prompt, WSL, Git Bash). Sessions to the same server share one connection and reconnect by
  themselves after a drop
- **Files:** an SFTP browser next to the terminal or in two columns, up- and download of files and whole folders,
  transfers that resume after a reconnect, an app restart or a crash, drag and drop into Explorer, edit-in-place in
  your editor, a viewer for text, hex, images and PDF, folder sync, and file access over shell commands where a
  server has no SFTP
- **Servers:** a start page with server tiles and operating system logos, `~/.ssh/config` import (also kept in sync),
  identities, known hosts with host certificate authorities, key file management (including `.ppk`), and server load
  (CPU, RAM, network, disk) for Linux, FreeBSD, OpenBSD and Windows servers under the terminal
- **AI access through MCP:** programs like Claude Code can use NexusSSH's connections, for example to debug a
  server, without ever seeing a key or password. It is off by default and set up under Settings → AI access. Only
  servers you release are visible, and every command needs your approval in a dialog that shows it in full
- **Privacy and safety:** fully local, no account, no telemetry. Passwords and passphrases live in the Windows
  Credential Manager and only on request; `~/.ssh/known_hosts` and `~/.ssh/config` are read, never written. An
  optional update check asks GitHub once a day
- **Languages:** English, German, French and Spanish
