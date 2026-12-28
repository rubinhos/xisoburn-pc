<p align="center">
  <img src="src/xISOBurn/Assets/Banner.png" alt="xISOBurn" width="640">
</p>

# xISOBurn for Windows and Linux

The PC version of [xISOBurn](https://github.com/rubinhos/xisoburn). It copies the disc in a PC
optical drive, internal or external (USB), to an image, sector by sector: DVD, Blu-ray or CD. It uses
the same copy engine as the Xbox app, with a Windows window in place of the console screen and the web
page, a [terminal screen](#terminal-version-linux-and-windows) for a Linux server (Ubuntu Server
over SSH) or any terminal, or a [web server](#web-server-linux-and-windows) used from a browser on the
local network.

- **Damaged discs:** the copy runs in multiple resumable passes, in the style of ddrescue. The
  readable data is copied first, then the damaged areas. A map records every sector, and the
  SHA-256 is computed when nothing is left to read.
- **CSS-protected DVD-Video:** the app authenticates with the drive and decrypts the video while
  copying, so the ISO plays in any player. The disc's region has to match the drive's region
  (unless the drive is region-free: then the keys are recovered from the video). DVD-Audio discs
  (CPPM) are decrypted the same way.
- **AACS / BD+ Blu-ray (experimental):** with the key files you add under **Blu-ray keys**
  (`KEYDB.cfg`, and for BD+ the libbdplus `vm0` player files or cached conversion tables), the app
  decrypts the `.m2ts` streams while copying and applies the BD+ fixups. The app ships no keys.
  **Mark the image as decrypted** (Settings) renames the `AACS` folder in the image, so VLC and Kodi
  open it without asking for keys.
- **BD+ with MakeMKV (optional):** if MakeMKV is installed, xISOBurn finds its library (`libmmbd`,
  the one VLC and Kodi can use for BD+) and, when a disc uses BD+, asks before the copy whether to use
  it. With yes, MakeMKV reads the disc's BD+ first (about two minutes), then xISOBurn copies the disc
  with the BD+ fixups, newer BD+ discs included, still with its damaged-disc rescue. MakeMKV must be
  registered (or have a current beta key), and its terms apply; xISOBurn neither ships nor stores
  anything of it. Copy / resume over a finished image applies the fixups to it too.
- **External drives:** USB drives are listed together with internal ones and the list refreshes when
  a drive is plugged in. When the USB connection limits how much can be read at once, the app reads
  in smaller blocks by itself. During a copy the app has the drive to itself and the tray is locked.
- **CDs:** data CDs give an ISO; audio and mixed-mode CDs are copied raw to `.bin` + `.cue`, named
  "Artist - Album" with the track titles in the cue sheet, from the disc's CD-TEXT or from MusicBrainz.
- **Checksums:** besides the SHA-256, a `.hashes` file with the size, CRC32, MD5 and SHA-1 that
  [redump.org](http://redump.org) lists, to check a copy against its entry.
- **Notification:** when a copy finishes or stops, a Windows notification, a sound and a flashing
  taskbar button, so you can leave the PC while it copies.

![xISOBurn for Windows](docs/images/pc-main.png)

## Supported discs

| Disc | Image | Tested on the PC |
|------|-------|------------------|
| Data DVD, DVD-Video without protection | `.iso` | Same engine as the Xbox app, tested there |
| CSS-protected DVD-Video | `.iso`, video decrypted | Same engine as the Xbox app, tested there |
| DVD-Audio (CPPM) | `.iso`, audio decrypted | Not yet |
| Blu-ray, AACS 1 / BD+ (experimental) | `.iso`, streams decrypted with your key files | Yes, a Blu-ray in an external USB drive |
| Blu-ray, AACS 2 (UHD) | `.iso`, only with a VUK or unit keys in `KEYDB.cfg` | Not yet |
| Data CD-ROM | `.iso` | Tested on the Xbox ([xisoburn#7](https://github.com/rubinhos/xisoburn/issues/7)) |
| Audio CD, mixed-mode CD | `.bin` + `.cue` | Not yet |

If you try one that says "Not yet", an issue with the log (`%LOCALAPPDATA%\xISOBurn`) is very welcome.

## Download and run

1. Open the repository's **Releases** page. Every build of `master` is published there.
2. Download `xISOBurn-<version>-win-x64.exe` (Intel / AMD PCs) or `-win-arm64.exe` (Windows on ARM).
   `SHA256SUMS.txt` has the checksums of both.
3. Run it. You don't need to install anything: the `.exe` includes .NET.

The executable is not code-signed yet, so Windows may stop it:

- **SmartScreen** ("Windows protected your PC"): choose **More info > Run anyway**.
- **Smart App Control** (Windows 11; "Smart App Control blocked an app that may be unsafe"): it has no
  "run anyway", and unblocking the file in its properties does not help. It only allows signed or
  well-known programs. Until the releases are signed, the only way is to turn it off in **Windows
  Security > App & browser control > Smart App Control settings**. On older Windows 11 builds turning
  it off cannot be undone without reinstalling Windows; recent builds let you turn it on again.

If Windows refuses SCSI commands to the drive for a standard user, the app offers to restart as
administrator.

## Terminal version (Linux and Windows)

The same buttons and copy engine in a terminal screen, for a machine with no desktop: a Linux server
reached over SSH, or any terminal on Linux or Windows. It works with the keyboard (Tab, arrows, Enter,
and the underlined letter of each button with Alt) and the mouse.

```
┌┤xISOBurn 1.0.80 (Esc quits)├─────────────────────────────────────────────────┐
│Drive:         /dev/sr0  ASUS BW-16D1HT (3.10)  [ATA]             ⟦ Refresh ⟧ │
│Copies go to: /srv/isos                                         ⟦ Change... ⟧ │
│⟦ Detect disc ⟧  ⟦ Copy / resume ⟧  ⟦ Pause / cancel ⟧  ⟦ Retry failed ⟧      │
│⟦ Scan disc ⟧  ⟦ Settings... ⟧  ⟦ Blu-ray keys... ⟧  ⟦ Quit ⟧                 │
│╭┤Disc├──────────────────────────────────────────────────────────────────────╮│
```

**Linux** (64-bit, x64 or ARM64; any distribution with glibc, such as Ubuntu Server):

1. Download `xISOBurn-terminal-<version>-linux-x64.tar.gz` (or `-linux-arm64`) from **Releases** and
   extract it: `tar xzf xISOBurn-terminal-*-linux-x64.tar.gz`. It is one file, `xisoburn-tui`, with
   .NET included.
2. Give your user access to the drive (no root needed): `sudo usermod -aG cdrom $USER`, then log out
   and in again. `ls -l /dev/sr0` shows the drive's group if it is not `cdrom`.
3. For long copies over SSH, start a `tmux` session first (`tmux new -s xisoburn`), then run
   `./xisoburn-tui`. If the connection drops the copy keeps going; `tmux attach -t xisoburn` brings it
   back. Without tmux a dropped connection stops the copy, and **Copy / resume** continues it later.

**Windows**: `xISOBurn-terminal-<version>-win-x64.exe` (or `-win-arm64`), run from a terminal opened as
administrator.

What differs from the Windows window:

- **Drives** are `/dev/sr0`, `/dev/sr1`... on Linux, listed from `/sys` with their model and bus. The
  list refreshes by itself every few seconds while nothing is running (a USB drive plugged in, a disc
  inserted).
- **Copies go to** `~/xISOBurn` by default (`Documents/xISOBurn` when the desktop has a Documents
  folder). **Change...** asks for the folder path. Settings, logs and keys are in
  `~/.local/share/xISOBurn`, the same files as on Windows.
- **Blu-ray keys**: copy the files to the server (e.g. with `scp`) and type their path (several are
  separated by `;`), or put them directly in `~/.local/share/xISOBurn/keys`.
- **Notification**: the terminal bell when a copy finishes or stops (tmux marks the window), and a
  line in the log.
- **During a copy** xISOBurn holds the drive exclusively (`O_EXCL`: the disc can't be mounted
  meanwhile), locks the tray, and keeps the machine from sleeping through `systemd-inhibit` when
  systemd is there.

## Web server (Linux and Windows)

`xisoburn-web` runs on the machine with the drive (a home server, a NAS, a Raspberry Pi with a USB
drive) and has no screen of its own: you use it from a browser on any machine of the local network,
phone included. It is the page of the Xbox app, adapted to the PC: the drive list, **Detect disc**,
**Copy / resume**, **Pause / cancel**, **Retry failed**, **Scan disc**, **Eject**, the settings, the
Blu-ray keys (uploaded from the browser), the log, and the copies, which you can download from the
page (also while the disc is still being copied: the download waits for the sectors being read) or
delete. The page updates itself every 5 seconds.

Unlike the terminal version, a copy does not depend on an SSH session: the server keeps running, and
any browser can look at it later.

**Linux:**

1. Download `xISOBurn-web-<version>-linux-x64.tar.gz` (or `-linux-arm64`) from **Releases** and
   extract it. Give the user access to the drive: `sudo usermod -aG cdrom $USER`.
2. Run `./xisoburn-web`. It prints the address to open (`http://<server>:8770/`) and the PIN.
3. To start it with the machine, install it as a service with the `xisoburn-web.service` file
   that comes in the archive (the steps are at the top of that file). The address and the PIN are
   then in `journalctl -u xisoburn-web`. Stopping the service pauses a running copy;
   **Copy / resume** continues it later.

**Windows:** `xISOBurn-web-<version>-win-x64.exe` (or `-win-arm64`), run as administrator.

Options (they are kept in `web.json` in the data folder for the next start; the port and the PIN can
also be changed on the Settings page):

| Option | What it does |
|--------|--------------|
| `--port N` | Port of the page (default 8770) |
| `--pin NNNN` | PIN of the page, 4 to 8 digits. The first start makes a random one |
| `--no-pin` | No PIN: anyone on the network can use the page |
| `--bind ADDR` | Listen on one address only, e.g. `127.0.0.1` for this machine only (behind a reverse proxy) |
| `--data DIR` | Data folder (settings, logs, keys); default `~/.local/share/xISOBurn` or `%LOCALAPPDATA%\xISOBurn` |

The page is plain HTTP, meant for a home network: the PIN keeps other people on the network out
(wrong PINs are slowed down, and the browser keeps a session cookie, not the PIN), and forms sent
from other sites are refused. To reach it from outside the home, put it behind a VPN or a reverse
proxy with HTTPS rather than opening the port to the internet.

## How to use

| In the window | What it is |
|---------------|------------|
| **Drive** | The optical drive to use, with its model and bus (USB, SATA...). **Refresh** lists the drives again |
| **Copies go to** | The folder for the copies (default `Documents\xISOBurn`): the `.iso` (or the `.bin` + `.cue` of an audio CD, in a folder of its own), `.map`, `.sha256` and `.hashes` files. **Change...** picks another folder, **Open folder** shows it in Explorer |
| **Detect disc** | Reads the disc type, size, volume name and protection (and the album and track names of an audio CD), and shows them in **Disc** |
| **Copy / resume** | Starts the copy, or continues a paused or unfinished one from where it stopped |
| **Pause / cancel** | Pauses the copy. Nothing is lost: **Copy / resume** continues later, even after the app was closed |
| **Retry failed** | Tries the sectors that could not be read once more. It is only enabled when there are some |
| **Scan disc** | A quick read-only health check that reads about 90 spots across the disc. It writes nothing |
| **Settings...** | The settings below |
| **Blu-ray keys...** | Adds key files (or a `.zip` of them), opens the keys folder, or deletes every key |
| **Progress** | The bar shows how much of the disc is copied. The text shows the current pass, speed and time left |
| Log | Everything the app does, line by line. Select lines and press Ctrl+C to copy them |

Usually you only need **Detect disc** and then **Copy / resume**. While a copy or a scan is running:

- the PC does not go to sleep, and when the copy finishes or stops you get a Windows notification
  and a sound (Settings can turn that off);
- xISOBurn has the drive to itself, so Explorer, AutoPlay or an antivirus can't read the disc at the
  same time and disturb slow retries;
- the tray is locked, so the eject button does nothing. **Pause / cancel** unlocks it;
- when the copy is complete (every sector read), the app ejects the disc. With unreadable sectors
  left it stays in, for **Retry failed** (Settings can turn the ejecting off).

If Windows refuses the exclusive access or the tray lock, the copy goes on without it and the log
says why.

Blu-ray images are larger than 4 GiB: the destination must be NTFS or exFAT, not FAT32.

## Settings

| Settings | Blu-ray keys |
|----------|--------------|
| ![Settings](docs/images/pc-settings.png) | ![Blu-ray keys](docs/images/pc-bluray-keys.png) |

| Setting | Default | What it does |
|---------|---------|--------------|
| File name | empty | Name of the image. Empty uses the disc's volume name, or "Artist - Album" for an audio CD |
| Destination | empty | Folder for the copies. Empty uses `Documents\xISOBurn` |
| Write the image | on | Off only tests the drive and builds the map, without saving the ISO |
| Decrypt CSS and CPPM | on | Off copies DVD-Video and DVD-Audio as they are on the disc, still encrypted |
| Decrypt Blu-ray | on | Off copies the Blu-ray streams as they are on the disc, still encrypted |
| Mark the image as decrypted | off | Renames `AACS` in the image so libbluray players open it without keys |
| Look up CD names on MusicBrainz | on | Audio CDs without CD-TEXT: asks MusicBrainz for the album and track names (sends only the disc ID). Off = no internet access |
| Eject the disc when the copy is complete | on | Ejects the disc once every sector is read and the checksums are written. With unreadable sectors left, the disc stays in for **Retry failed** |
| Notify me when a copy finishes or stops | on | A Windows notification, a sound and a flashing taskbar button. Clicking the notification brings xISOBurn to the front. Pausing it yourself gives no notification |
| Sectors per read | 32 | How much is read at once in the good areas (lowered automatically to what the drive's connection accepts) |
| Timeout per command | 20 s | How long to wait for the drive on each read |
| Skip ahead over areas with many errors | on | Copies the easy parts first and comes back to the damaged ones |
| Retry passes | 2 | Extra passes over the sectors that still fail |
| Drive speed for retries | DVD 1x | Reading slowly often recovers scratched sectors (DVD and BD speeds to choose from) |
| Drive's own retries | do not change | Experimental. Lower values make failing reads give up sooner |
| First sector / Sectors | 0 / 0 | Copies only part of the disc, for tests. 0 sectors means to the end |

The settings, the logs, the Blu-ray keys and the names of the audio CDs already seen are stored in
`%LOCALAPPDATA%\xISOBurn` (`config.json`, `xisoburn-*.log`, `keys\`, `cdinfo\`). The copy passes, the `.map` format and the CSS and AACS
details are described in the Xbox repository:
[how-it-works.md](https://github.com/rubinhos/xisoburn/blob/master/docs/how-it-works.md).

## Output

A raw image, 2048 bytes per sector, the same as a plain ISO. On CSS discs the video sectors are
decrypted. Sectors that can't be read stay zeros, and the `.map` file next to the image lists them.

**CDs:** a data CD is copied as an ISO. A CD with audio tracks (music, or mixed mode) is copied raw,
2352 bytes per sector, to `NAME.bin` with a `NAME.cue` cue sheet, so it can be played, mounted or
burned again. Its files (`.bin`, `.cue`, `.map` and the checksums) go into a folder of their own
inside the destination, named like the image:

```
Documents\xISOBurn\
    Artist - Album\
        Artist - Album.bin
        Artist - Album.cue
        Artist - Album.map, .sha256, .hashes
```

The image is named "Artist - Album" and the cue sheet lists the track titles and
performers, from the disc's CD-TEXT or from MusicBrainz (only the disc ID is sent; Settings can turn
that off); a disc named once keeps its name in `%LOCALAPPDATA%\xISOBurn\cdinfo`. Only the first
session is copied, and there is no read offset correction, so the checksums of audio tracks
usually differ from redump.org.

The `.sha256` file holds the hash of the finished image, and the `.hashes` file its size, CRC32,
MD5, SHA-1 and SHA-256: the checksums [redump.org](http://redump.org) lists, so the copy can be
checked against its entry. On CSS discs the image is decrypted, so it only matches a Redump entry made
from decrypted data; turn off **Decrypt CSS and CPPM** to keep the sectors as on the disc.

## Building

Everything builds on GitHub Actions ([.github/workflows/build.yml](.github/workflows/build.yml)):
`dotnet publish` makes a single self-contained `.exe` for `win-x64` and `win-arm64`, and the terminal
version and the web server for `linux-x64`, `linux-arm64`, `win-x64` and `win-arm64`. Pull requests are built too, and
every push to `master` creates a release. To build on your own PC you need the .NET 10 SDK and the
submodule:

```
git clone --recurse-submodules https://github.com/rubinhos/xisoburn-pc.git
dotnet publish src/xISOBurn/xISOBurn.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
dotnet publish src/xISOBurn.Tui/xISOBurn.Tui.csproj -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true
```

The terminal version builds on Linux and Windows; the Windows window builds on Linux too with
`-p:EnableWindowsTargeting=true` (to check that it compiles; it runs only on Windows).

The screenshots in `docs/images/` come from the **screenshots** workflow (Actions tab → Run workflow):
it runs the app with `--screenshots <folder>`, which saves the real windows as PNG files and exits.

## Repository layout

| Folder | Contents |
|--------|----------|
| `xisoburn/` | Git submodule: the [xisoburn](https://github.com/rubinhos/xisoburn) repository. The app compiles its `engine/` folder (disc detection, multi-pass copy, sector map, disc scan, CSS, AACS and BD+) |
| `src/xISOBurn/Scsi/` | Drive access, shared by both apps: `OpticalDrive` with a Windows backend (`CreateFile` + `IOCTL_SCSI_PASS_THROUGH`) and a Linux one (`/dev/sr*` + `SG_IO`), drive list |
| `src/xISOBurn/Core/` | Settings, copy folder and data folder, shared by the apps; `MmbdLocator` (finds MakeMKV's libmmbd) and `MmbdBdplus` (BD+ through it, libbluray's sequence) |
| `src/xISOBurn/*.cs` | The Windows window, the settings and the Blu-ray keys dialogs, `Platform.cs` |
| `src/xISOBurn.Tui/` | The terminal version ([Terminal.Gui](https://github.com/tui-cs/Terminal.Gui)): main screen, settings, Blu-ray keys. It compiles the engine and the two shared folders above |
| `src/xISOBurn.Web/` | The web server: `CopyService` (the app's flow without a screen), `WebServer` (HTTP and the pages, adapted from the Xbox app's), `web.json` settings. Also compiles the engine and the shared folders |
| `docs/xisoburn-web.service` | systemd unit for the web server |

The Xbox app and this one compile the same engine, so a fix there reaches both. To take a new engine
version: `git submodule update --remote xisoburn`, then commit the new pointer.

## License

GPL-2.0-or-later, like xISOBurn and the libraries it ports (libdvdcss, libaacs, libbdplus). See
[LICENSE](LICENSE). The code and the specifications the engine builds on (libdvdcss, libaacs, libbdplus,
GNU ddrescue, MusicBrainz) are credited in the
[Xbox repository's references](https://github.com/rubinhos/xisoburn#references).
