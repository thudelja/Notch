<img src="../branding/notch.png" width="96" height="96" alt="Notch icon">

# Notch for Windows

The Windows 10 and 11 version of Notch. It does exactly what the Mac version does (see the
[main README](../README.md)) and shares its folder layout and project files, so a projects
folder on an exFAT SSD works on both. In English or Slovenian (*slovensko*: [README.sl.md](README.sl.md)).

- Lives in the **notification area** (bottom right, next to Wi-Fi and the clock). Click the Notch
  icon (an orange SD card with a check) to open a panel styled like Windows 11 Quick Settings. Right-click for a menu.
- When a card goes in, it reads the shoot dates and cameras, shows a notification, and the panel
  asks which project each shoot date belongs to (a new project, a day of a multi-day shoot, a pinned
  project, or one of your last two projects). You tick the dates to import.
- Copies photos into `Projects\2026\Photo\11 November\02.11.2026 Name\<Camera>\` and videos into
  `Projects\2026\Video\11 November\02.11.2026 Name\Media\<Camera>\` (plus `Project`, `Assets`,
  `Export`), or each to a folder and structure of your own, verifies every file with SHA-256, never
  overwrites, and only offers new files when a card comes back.
- **Moves a whole year** to an external drive from Settings, deleting each file from the PC only
  after its copy is verified.
- Follows Windows' light/dark mode, accent colour and display language (English or Slovenian).

## Requirements

- Windows 11, or Windows 10 version 1809 or later
- x64 or ARM64 (Snapdragon) PCs

## Install

### Option A: download the installer

1. Download [Notch-Setup.exe](https://github.com/thudelja/Notch/releases/latest/download/Notch-Setup.exe)
   (all versions are on the [Releases](https://github.com/thudelja/Notch/releases) page).
2. Run it. The app isn't code-signed (that needs a paid certificate), so Windows may say
   *"Windows protected your PC"*: click **More info**, then **Run anyway**.
3. Click **Install**, then **Finish**. Notch starts.

It installs for your user only, without administrator rights, into
`%LOCALAPPDATA%\Programs\Notch`, with a Start menu entry. The same installer works on normal (x64)
and ARM (Snapdragon) PCs. To update, run the installer of the new version; your settings and
projects stay.

### Option B: build it yourself

1. Install the .NET 10 SDK. In PowerShell:

   ```powershell
   winget install Microsoft.DotNet.SDK.10
   ```

2. Download the repository (**Code → Download ZIP** on GitHub) and unzip it.
3. Open PowerShell in the `windows` folder and run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\build.ps1 -Install
   ```

This runs the tests, builds `Notch.exe`, installs it to `%LOCALAPPDATA%\Programs\Notch`,
adds **Notch** to the Start menu, sets it to start with Windows and starts it. Apps you build
yourself don't trigger SmartScreen.

### First launch

- **Find the icon.** Windows 11 hides new notification-area icons behind the **^** arrow. Drag the SD
  card icon onto the taskbar, or turn it on in **Settings › Personalization › Taskbar › Other system
  tray icons**.
- **Turn off Windows' own prompt (optional).** Windows shows its own AutoPlay prompt when a card goes in.
  To stop it, set **Memory card** to **Take no action** in **Settings › Bluetooth & devices ›
  AutoPlay**.
- **Projects folder.** The default is `Pictures\Projects`. Change it in **Settings**, where you can also
  choose a separate folder for videos (for example on an SSD). Videos of new projects then go there, with
  their own folder structure. The version is shown at the bottom of Settings.
- **Language.** Notch follows Windows' display language. To choose English or Slovenian yourself, use
  **Settings › General › Language**, then **Restart now**. The installer follows Windows' language too.

## Using it

The panel shows, from top to bottom:

- **Two buttons** that open the projects folder and Settings.
- **Import:** one row per shoot date with a project picker (Choose a project…, New project, New
  multi-day shoot…, New in “…” for each open multi-day shoot, In “…” for each remembered folder, Same as
  the previous day, Same as another new project, your pinned projects, then your last two projects), a tick box to
  import the date (tick it any time; ticked by itself when you type a name or choose a project; a new project without a
  name gets a folder named with the date alone; unticked dates are offered again next time), a pin
  button that offers the project on every date (up to 10; also next to each import in Recent), and the camera folder names. **Choose a
  project…** puts the project in
  any folder without changing your settings: it asks for the photos' folder and the videos' folder (close
  the second to keep videos in their usual place); **New folder for this project** makes the dated folder
  in it, or, switched off, puts the files straight in. The folder is remembered as **In “Folder”**. A new project goes to the folders set in Settings. A day in a
  multi-day shoot has a **Hold to finish** button: hold it for 1.5 seconds when the shoot is done.
- **Progress:** reading a card, an import, or a year being moved, each with a cancel button.
- **Cards:** connected cards, when each was last imported, and **Import** and **Eject** buttons.
- **Recent:** the last imports. Click one to open its folder.
- **Open log:** the record of every import, at the bottom of the panel.

**Settings › Cards** has two switches: ask for a project as soon as a card is inserted, and eject the
card when the import finishes. Every copy is always verified.

**Settings › Folder structure…** changes how new projects are laid out, with a **Photos** and a
**Videos** tab (each has its own structure): text before or after the year in the year folder's name
(`Leto 2026`, `2026 Projekti`; the year folder always comes first), then below it the Photo or Video folder (renamed or left
out), the month (number, name or both, English or Slovenian names), folders with a fixed name, the
project folder's date format and order, an optional **Unedited / Exported** pair (imports go into the
first; an empty second folder with the same path is made for exports), camera folders on or off, and the
folders in each video project. The structures are saved in the projects folder, so a drive shared with
the Mac builds the same folders. Existing projects keep their folders. A new, empty projects folder gets
Slovenian folder names when Notch is in Slovenian (`Foto`, `Video`, `11 november`; `Posnetki`, `Projekt`,
`Viri`, `Izvoz`).

**Multi-day shoots** (a calendar, a festival) keep all their days in one folder, which takes the month's
place: `2026\Photo\AMD Koledar 2026\02.11.2026 Ana\…` and, for videos, one editing project for the
whole shoot, `2026\Video\AMD Koledar 2026\Media\02.11.2026 Ana\…`. **Settings › Multi-day shoots**
lists them, to finish or reopen; see the [main README](../README.md#multi-day-shoots).

In **Settings › After importing** you can have Notch open the new photos of every import in
**Lightroom Classic** or **Lightroom**. The app opens its own import window with them (videos aren't
sent). In Lightroom Classic, choose **Add** to keep the photos where Notch put them; Lightroom copies
them into its own library and syncs them to Adobe's cloud.

### Sharing a drive with the Mac

Format the SSD as **exFAT**. Windows can't read APFS, and macOS can't write NTFS. Each projects
folder contains a hidden `.sdbackup` folder with its projects and an ID. When you connect a drive,
Notch looks for projects folders at its root and one level down, and adds their projects to
your recent list. This works even if the drive gets a different letter than last time.

### Where things are

| What | Where |
| --- | --- |
| The app | `%LOCALAPPDATA%\Programs\Notch\Notch.exe` |
| Settings, saved projects, import records | `%APPDATA%\Notch` |
| Log | `%LOCALAPPDATA%\Notch\Logs\backups.log` |

### Uninstall

Open **Settings › Apps › Installed apps**, find **Notch** and choose **Uninstall**. If you installed
it with `build.ps1` instead, run:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Uninstall
```

Either way, the app, its shortcut and its **Start with Windows** entry are removed. Your projects
are never touched. Settings and import records stay in `%APPDATA%\Notch`; delete that folder to remove
them too.

## Differences from the Mac version

- **Ejecting from File Explorer during an import** is refused by Windows, because the card is in use.
  Cancel the import in the panel first, then eject.
- **Verification:** copies are written with write-through to the drive, then read back for the
  SHA-256 check. On Windows the read-back can be served from the file cache.
- **Card identity** uses the volume serial number Windows shows. It changes when a card is
  reformatted, just as on the Mac.
- **Shared drives:** projects folders on connected drives are found automatically (section above). On
  the Mac, a drive's projects show up once you move a year to it or choose it as the projects folder.

## Development

```
windows/
├── src/SDBackup.Core      Import, copy and project logic. No Windows code; runs on any OS.
├── src/SDBackup.Windows   Drive watching, card detection, eject, settings, view models (no XAML).
├── src/SDBackup.App       The WPF app: tray icon, panel, settings window, theme, self-test.
├── tests/                 xUnit tests for the core (105), including the Slovenian translation.
├── installer/Notch.iss    The installer (Inno Setup); CI builds dist\Notch-Setup.exe from it.
└── build.ps1              Test, build, install, uninstall.
```

```powershell
dotnet test tests/SDBackup.Core.Tests                     # core tests (any OS)
dotnet run --project src/SDBackup.App                     # run the app
dotnet run --project src/SDBackup.App -- --self-test out  # render every window with sample data into .\out
```

- **Icons:** `Assets/` holds files generated by `branding/make_icons.py` at the repository root, which
  draws the logo for both apps.
- **Self-test:** `--self-test` opens the panel, the settings window and the folder structure editor in
  light and dark mode and in Slovenian, with sample data, writes screenshots, and fails on any XAML or
  data-binding error. CI runs it on every push.
- **Translations:** texts are written in English and translated with `Loc.T("…")` in C# and
  `{l:T '…'}` in XAML; the Slovenian is in `src/SDBackup.Core/Strings/sl.json`, by English text. Texts
  about a count have four Slovenian forms (1, 2, 3–4, 5+). A test fails if a text has no translation.
- **Compile-checking on macOS or Linux:** the core and `SDBackup.Windows` build anywhere:
  `dotnet build src/SDBackup.Windows -p:ImportWindowsDesktopTargets=false`. The XAML app itself
  needs the Windows Desktop SDK, which ships with the .NET SDK on Windows.
- **The specification** both versions follow is [PORTING.md](../PORTING.md).
