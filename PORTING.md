# Porting Notch to Windows

This document is the specification for the Windows version of Notch (formerly SD Backup). It describes **what the
app does**, independent of Swift and macOS, so a Windows implementation behaves the same and can
share projects folders (for example on an external SSD) with the Mac version.

The Mac source is the reference implementation. Where this document and the code disagree, the
code in `Sources/SDBackupCore` wins; please update this file.

**Status:** the Windows version exists in [`windows/`](windows/) (C#/.NET, WPF). It implements
this specification. `windows/src/SDBackup.Core` mirrors `Sources/SDBackupCore` file for file, and
its 105 tests include the ported Mac tests plus tests that read JSON exactly as the Mac writes it,
and check the Slovenian translation.
Windows-specific behaviour is described in [windows/README.md](windows/README.md#differences-from-the-mac-version).

**Contents**

1. [Architecture](#1-architecture)
2. [Folder layout](#2-folder-layout)
3. [Reading a card](#3-reading-a-card)
4. [Importing](#4-importing)
5. [The copy engine](#5-the-copy-engine)
6. [Moving a year to another drive](#6-moving-a-year-to-another-drive)
7. [Data files](#7-data-files)
8. [Windows equivalents](#8-windows-equivalents)
9. [Windows-specific rules](#9-windows-specific-rules)
10. [Tests to port](#10-tests-to-port)

---

## 1. Architecture

| Layer | Mac | Responsibility |
| --- | --- | --- |
| Core | `Sources/SDBackupCore` | Scanning, classification, metadata, camera names, folder layout, copy engine, year moves, data formats. No UI. Fully unit tested. |
| App | `Sources/SDBackup` | Detecting cards, the import flow, saved state, menu bar UI, notifications, settings. |

Port the core first, with its tests (section 10), then build the Windows app around it.

## 2. Folder layout

Everything goes into a **projects folder** chosen by the user (Mac default:
`~/Pictures/Projects`; suggested Windows default: `%USERPROFILE%\Pictures\Projects`). The
**standard structure** below is the default; the user can choose another for new projects
(section 2.1).

```
<projects folder>/
├── .sdbackup/library.json                     ← identity and project list (section 7.1)
└── 2026/
    ├── Photo/
    │   └── 11 November/
    │       └── 02.11.2026 Ana Wedding/
    │           └── <Camera>/                  ← photos and their sidecars
    └── Video/
        └── 11 November/
            └── 02.11.2026 Ana Wedding/
                ├── Media/<Camera>/            ← videos, audio and their sidecars
                ├── Project/                   ← created empty
                ├── Assets/                    ← created empty
                └── Export/                    ← created empty
```

| Part | Rule | Example |
| --- | --- | --- |
| Year | Four digits, from the project's **start day** | `2026` |
| Branch | `Photo` for photos; `Video` for videos **and audio** | `Video` |
| Month | Two-digit month, space, English month name (fixed, not localised) | `11 November`, `01 January` |
| Project folder | Start day as `DD.MM.YYYY`, space, sanitised project name; only the date for a project named with its start date (or not named) | `02.11.2026 Ana Wedding`, `02.11.2026` |
| Camera folder | Sanitised camera name, fallback `Camera` | `R5`, `A7 IV`, `Zoom H5` |
| Video subfolders | `Media`, `Project`, `Assets`, `Export`, created when a video project receives files | |

- A project's folders are always derived from its **name, start day and structure**, never stored
  as paths.
- A project keeps the folder of its **first** shoot day. Later days go into the same folder.
- A camera folder is created **even when only one camera was used**, so files never move later.
- **File names are never changed**, except that a different file with a name that is already taken
  gets ` (1)`, ` (2)`, … before the extension: `IMG_0001 (1).JPG`, `README (1)`.

**Cleaning up names** (`BackupEngine.sanitizedFolderName`), identical on every OS so shared
drives get the same folder names:

1. Replace each of `/ \ : * ? " < > |` and every control character with `-`.
2. Trim whitespace. Remove leading dots, then trailing dots and spaces.
3. If nothing is left, use the fallback: `Camera` for cameras. A project with nothing left, or whose
   name is its start day as `DD.MM.YYYY` (1.5.1: a new project imported without a name is named with
   its date), gets a folder with only the date (`02.11.2026`, `2026-11-02`, … per its `dateFormat`).
4. If the part before the first dot is a Windows device name (`CON`, `PRN`, `AUX`, `NUL`,
   `COM1`–`COM9`, `LPT1`–`LPT9`, any case), prefix `_`.

Examples: `What? Yes*` → `What- Yes-`, `CON` → `_CON`, `Trailing dots. . ` → `Trailing dots`.

### 2.1 Your own folder structure

Settings › *Folder Structure…* sets the structure new projects get in the current projects folder
(`FolderStructure`). It is saved in that folder's `library.json` (section 7.1), so every computer
builds the same folders. A structure has:

| Field | Meaning | Standard |
| --- | --- | --- |
| `levels` | The folders below the year, top first (table below) | Photo/Video, month, project |
| `cameraFolders` | A folder per camera for the files | `true` |
| `videoFolders` | Folders made in every video project that receives files | `Media`, `Project`, `Assets`, `Export` |
| `mediaFolder` | The one of `videoFolders` that receives videos and audio; `""` puts them in the project folder | `Media` |
| `yearPrefix`, `yearSuffix` (1.5.2) | Text before and after the year in the year folder's name, trimmed; left out of the JSON when there is none | none: `2026` |

Each level is an object with a `kind` and that kind's options; options a kind doesn't use are left
out of the JSON.

| `kind` | Options | Folder name |
| --- | --- | --- |
| `mediaType` | `photo`, `video` (folder names) | `Photo` for photos, `Video` for videos and audio |
| `month` | `monthStyle`: `numberAndName`, `number`, `name`; `monthLanguage`: `english`, `slovenian` | `11 November`, `11`, `November`; Slovenian names are lower case (`11 november`, `03 marec`) |
| `text` | `text` | That fixed name, e.g. `Clients` |
| `split` | `unedited`, `exported` (folder names) | Files go into `unedited`; an empty `exported` folder is made (below) |
| `project` | `dateFormat`: `dayMonthYear`, `yearMonthDay`, `compact`; `nameOrder`: `dateFirst`, `nameFirst` | `02.11.2026 Ana Wedding`, `2026-11-02 Ana Wedding`, `20261102 Ana Wedding`, `Ana Wedding 02.11.2026` |

**Rules** (`FolderStructure.problems` words them for the editor; a structure with problems can't be
saved):

- The **year** is always the first folder and isn't a level, so a year can still be moved as one
  folder (section 6). Its name (`FolderStructure.yearFolderName`) is the four-digit year with
  `yearPrefix` before it and `yearSuffix` after it, separated by single spaces, then cleaned up like
  any folder name (fallback: the year): `Leto 2026`, `2026 Projekti`. A folder is a year folder of
  a structure when its name equals that structure's name for one of the four-digit numbers
  1900–2999 in it, ignoring case (`year(ofFolder:)`).
- Exactly one `project` level. Only a `split` may come after it. At most one `mediaType`, `month`
  and `split`.
- No blank names. `photo` ≠ `video` and `unedited` ≠ `exported` (ignoring case and surrounding
  spaces). Video folders are unique (ignoring case); `mediaFolder` is one of them or `""`.
- Every name is cleaned up like a project name (section 2), with the fallbacks `Photo`, `Video`,
  `Folder`, `Unedited`, `Exported` and `Media`.

**Paths.** A project's **files folder** for photos or videos is the year followed by each level's
folder (a `split` contributes its `unedited` name). Photos go into `<files folder>/<camera>`;
videos and audio into `<files folder>/<mediaFolder>/<camera>` (without camera folders, the camera
part is left out; with `mediaFolder` `""`, the media part). A video project receiving files gets
each of `videoFolders` inside its video files folder.

**Exported folders** (only with a `split`): above the project folder, it is the same path down to
the project folder with the `exported` name in place of the `unedited` one; inside the project
folder, it is `<project folder>/<exported>`. An import creates it, empty, for each project and
branch (photo, video) that receives files; without a `mediaType` level both branches share one.
Example with `2026 › Photo/Video › Unedited/Exported › month › project`:

```
2026/Photo/Unedited/11 November/02.11.2026 Ana Wedding/R5/IMG_0001.CR3
2026/Photo/Exported/11 November/02.11.2026 Ana Wedding/          ← empty
2026/Video/Unedited/11 November/02.11.2026 Ana Wedding/Media/R5/C0001.MP4
2026/Video/Exported/11 November/02.11.2026 Ana Wedding/          ← empty
```

**Existing projects never move.** A new project stores a copy of the projects folder's structure
(`structure` in section 7.1), and its folders are always built from that copy. A project without
one, including every project made before structures existed, uses the standard structure.
Changing the structure therefore only affects projects created afterwards, and adding a day to an
existing project still puts the files in its folder.

**Compatibility.** A structure equal to the standard one is stored as absent. A structure a
version can't read (an unknown `kind` or option value, a wrong type) or that breaks the rules is
read as absent, without failing the rest of the file. A version that reads a structure as absent
writes the file without it, so extend the format with new optional fields whose absence means the
current behaviour, rather than new kinds or values, wherever possible.

### 2.2 A separate folder for videos (1.2; since 1.3 see section 2.4)

Settings can name a second projects folder for videos (Mac `videosPath`, Windows `VideosFolder`;
empty means "same as photos"). It is a projects folder like any other, with its own
`.sdbackup/library.json` and `libraryID`, found again the same way (section 7.2).

- A project created while it is set stores its ID as `videoLibraryID` (section 7.1). Its videos,
  audio and video folders go to `<videos folder>/<relativeVideoFolder>`. In 1.2 they were built from
  the photos' structure (the Photo / Video level stayed); since 1.3 from the videos' own structure
  (section 2.4). Photos stay under `libraryID`.
- Projects without `videoLibraryID` (all earlier ones) keep their videos with their photos.
- The videos folder's `library.json` also lists the projects whose videos it holds, with their
  own `libraryID`; a reader must not reassign them to the videos folder when merging.
- An import needs the photos' folder connected for photos and the videos' folder for videos and
  audio.

**Picking a projects folder** (photos' or videos'): a year folder ("2026", or as its own or the folder
above's structure names it) stands for the folder it is in, which gets the picked folder's structures if
it had no `library.json`. Then, and at every launch, projects moved there by hand are taken over: a
project whose folder is at the same relative path in this projects folder, and no longer in its old one,
gets this `libraryID` (or `videoLibraryID`). The old projects folder must be reachable, so an unplugged
drive or a copy changes nothing. The photos' folder takes whole projects and photos, the videos' folder
only separate videos.

### 2.3 A project in a folder the user chose

In 1.2, the import panel's **New project in a folder…** made the project folder inside a folder the
user picked; in 1.3 a new project's **Change…** did the same for its photos or its videos alone; since
1.4.1, **Choose a project…** does it (section 2.7), and a new project always goes to its default places. The project folder is `<picked folder>/<project folder name>`, named by the structure's
project level (section 2.1). The project stores `folder` (photos) or `videoFolder` (videos, 1.3): the
path of that project folder below its projects folder, as components, e.g.
`["2026", "AMD Koledar 2026", "02.11.2026 Ana"]`.

- Its projects folder is the nearest folder at or above the picked one that has a
  `.sdbackup/library.json` (usually the main projects folder, so the project moves with its year
  and is found on other computers). A folder outside every projects folder becomes a projects
  folder itself (a `library.json` is written in it).
- Photos go into `<folder>/<camera>`, videos and audio into `<videoFolder>/<mediaFolder>/<camera>`,
  plus the video folders. Of the structure's levels, only an Unedited / Exported split *inside* the
  project folder applies (files go into `<folder>/<unedited>`, and `<folder>/<exported>` is made
  empty). In 1.2 a chosen folder took the videos too (`folder` for both); a 1.2 project keeps that
  (section 2.4).
- (1.2 and 1.3:) if the picked folder was the photo or video project folder of a known project, the day
  was added to that project instead. Choose a project… uses a folder as picked.

### 2.4 Photos and videos each have a destination (1.3)

Photos and videos each have a **destination**: a projects folder and a structure.

- **Defaults** (Settings): photos go to the projects folder, videos to the videos folder (section
  2.2) or, without one, the projects folder. Each projects folder's `library.json` stores
  `structure` (photos) and `videoStructure` (videos; absent in folders set up before 1.3, where
  videos use `structure`). Settings › *Folder Structure…* edits both, in a Photos and a Videos tab.
- **The Photo / Video level is automatic.** When photos and videos go to the same projects folder,
  it keeps them apart (`2026/Photo/…` and `2026/Video/…`). When they go to different projects
  folders, a new project leaves it out of both (`FolderStructure.withoutMediaType`).
- **Per new project:** a new project goes to these defaults. (In 1.3 its row had **Change…** for the
  photos and the videos; since 1.4.1 the import panel has no Change…: **Choose a project…**, section 2.7, picks
  other folders, and Settings changes the defaults.)
- **A new project stores** `structure` and `videoStructure` (both always, since 1.3, with the
  Photo / Video level removed as above), `libraryID` and `videoLibraryID` (when different),
  `folder` and `videoFolder` (when chosen) and `series` (section 2.5).
- **Placement** (`ProjectLayout.placement(branch, project)`): photos use `libraryID`, `structure`,
  `folder` and `series`; videos use `videoLibraryID ?? libraryID`, `videoStructure`, `videoFolder`
  and `series`.
- **Earlier projects keep their folders.** A project without `videoStructure` (made by 1.0–1.2)
  builds its videos exactly as 1.2 did: from `structure`, in `folder` when it has one.

### 2.5 Multi-day shoots (1.3)

A **multi-day shoot** (a calendar, a festival, a series) keeps all its days in one folder: the shoot's
name, sanitised like a project name. A project in a shoot stores the shoot's name as `series`.

- **Its folder takes the month's place** in the structure (or, without a month level, sits just above
  the project folder). Each day is a project inside it:
  `2026/Photo/AMD Koledar 2026/02.11.2026 Ana/R5/IMG_0001.CR3`.
- **Videos are one project for the whole shoot:** the project level is left out, and each day's
  folder goes inside the media folder: `2026/Video/AMD Koledar 2026/Media/02.11.2026 Ana/R5/C0001.MP4`.
  The video folders (`Project`, `Assets`, `Export`) are made once, in the shoot's folder.
- **Exported folders** mirror the files: `2026/Photo/Exported/AMD Koledar 2026/02.11.2026 Ana/`.
- The year is the day's own year, so a shoot that runs into a new year continues in that year's
  folder.
- **The list of shoots is local** (`series.json`, section 7.2): `{id, name, started, lastUsed,
  finished}`. A shoot is **open** while it isn't finished and was used in the last 100 days. Open
  shoots are offered in the import panel as "New in “<name>”", above the recent projects;
  "New multi-day shoot…" asks for the shoot's name and the day's project name. Starting a shoot whose
  name exists (case-insensitive) reopens it.
- **Finishing** is a button held for 1.5 seconds (a ring fills while it's held; it plays a short hint
  when it appears; screen readers invoke it directly), in the panel (the shoot still takes the
  current import) and in Settings › Multi-day shoots, which also reopens a shoot.

### 2.6 Languages (1.3)

Notch shows **English** or **Slovenian**: the computer's language (Mac: the preferred languages;
Windows: the display language), or Settings › General › Language (Mac `language` with
`AppleLanguages`; Windows `Language`). It applies when the app next starts; both offer a restart.

- **Texts are keyed by their English text.** Mac: `Resources/sl.lproj/Localizable.strings`
  (SwiftUI literals and `String(localized:)`); Windows: `windows/src/SDBackup.Core/Strings/sl.json`
  (`Loc.T`, `Loc.F`, `{l:T '…'}`). A text about a count is keyed `"singular|plural"` (e.g.
  `"photo|photos"`, `"{0:N0} file copied|{0:N0} files copied"`) on both, with four Slovenian forms
  separated by `|`: for 1, 2, 3–4 and 5 or more, by the number modulo 100. CI fails when a text has
  no translation (Windows: `LocalizationTests`; Mac: `scripts/check-translations.py`).
- **Folder names never depend on the language,** except for a **new, empty projects folder** (none
  of its entries visible): in Slovenian it gets `FolderStructure.standardSlovenian` (`Foto` /
  `Video`, Slovenian month names, `Posnetki`, `Projekt`, `Viri`, `Izvoz`, media folder `Posnetki`),
  written into its `library.json` when it is first used, so it keeps those names in any language.
  New levels added in the editor get names in the app's language (`Neurejeno` / `Izvoženo`, `Mapa`).
- **Card IDs and other stored keys are never translated.**
- The log stays in English.

### 2.7 Choose a project… (1.4)

**Choose a project…** (the first entry of a day's list; "Other…" at the end of the list in 1.4.0) puts a
new project in folders the user picks, without changing any setting. A day without a project (for
example one whose "same as" day changed) shows "Choose a project…" as a greyed hint; that empty choice
isn't an entry of the list.

- Picking it opens a folder picker for the photos (if the card has photos), then one for the videos (if
  it has videos). Closing the first goes back to the day's previous choice; closing the videos' one
  leaves the videos at their default destination (section 2.4).
- **New folder for this project** (on by default): the project folder ("date name", by the structure's
  project level) is made in the picked folder (section 2.3). Off: the picked folder
  *is* the project folder, so `folder` / `videoFolder` is the path to it, which is `[]` when it is the
  projects folder itself (a picked folder outside every projects folder becomes one). Since 1.4, `[]`
  means "the projects folder itself" and no longer reads as "no chosen folder". The name is then
  optional; without one, the project is named after the photos' folder (or the videos').
- A known project's folder is used as picked; it doesn't switch to that project.
- The row shows where the photos and videos go ("Photos → <folder name>"), without buttons. On the Mac,
  choosing "Choose a project…" again opens the pickers again; on Windows, choose another entry first.
- The folders are **remembered** with the multi-day shoots (`series.json` entries with a `folder`:
  `{photos, videos, newFolder}`, absolute paths, keyed by the photos' folder). An open one is offered as
  **In “<folder name>”** with its folders and switch; it's finished, reopened and hidden after 100 days
  like a shoot, and Settings lists it with its paths.

## 3. Reading a card

### 3.1 Which volumes are cards

A volume is a candidate when it is removable media: removable, local, not the system volume and
not a disk image. External hard drives and SSDs are excluded (they are not removable media).

A candidate must also either:

- sit in an SD card reader (Mac: protocol `Secure Digital`, or a device, vendor or media name
  containing one of the words `sd sdhc sdxc microsd card cardreader reader mmc crw multicard
  cfexpress`), or
- contain one of the folders `DCIM`, `PRIVATE`, `AVCHD`, `MP_ROOT` at its root.

A volume that contains the projects folder is never a card. (Earlier versions had an "any removable
drive" mode; its saved setting, `cardDetection` or `Detection`, is ignored.)

**Card ID:** the volume's UUID (Mac). If there is none, `<volume name>-<capacity in bytes>`.
Reformatting a card changes its ID, so a reformatted card starts with a fresh import record.

### 3.2 Listing files

- Walk the whole card recursively. Skip symbolic links.
- Skip these names everywhere: `.Spotlight-V100`, `.fseventsd`, `.Trashes`, `.TemporaryItems`,
  `.DocumentRevisions-V100`, `.DS_Store`, `.apdisk`, `System Volume Information`, `$RECYCLE.BIN`,
  `RECYCLER`, and anything starting with `._`.
- Other hidden files are **not** skipped.

### 3.3 Classification (by extension, case-insensitive)

| Kind | Extensions |
| --- | --- |
| Photo | jpg jpeg heic heif hif png tif tiff webp avif dng cr2 cr3 crw nef nrw arw srf sr2 raf orf rw2 pef srw x3f 3fr fff iiq rwl gpr insp |
| Video | mp4 mov m4v mxf mts m2ts avi mkv crm braw r3d insv 3gp mpg mpeg wmv |
| Audio | wav bwf mp3 m4a aac aif aiff flac |
| Sidecar | xml xmp thm lrf lrv srt aae |
| Other | everything else: **not imported** |

**Sidecar pairing:** a sidecar belongs to the photo, video or audio file in the **same folder**
whose base name (name without extension, upper-cased) equals its own. Otherwise it belongs to the
file with the **longest** base name that its own base name starts with. Examples: `C0001M01.XML` →
`C0001.MP4`, `GX010123.THM` → `GX010123.MP4`, `IMG_0001.XMP` → `IMG_0001.CR3`. Sidecars that match
nothing are not imported. Sidecars always go into the same folder as their file.

### 3.4 Shoot day

The shoot day is the **calendar date on the camera's clock**, a local wall-clock date. Time-zone
offsets in metadata are ignored on purpose. A shoot day starts at **04:00** (1.4.2): a file shot
before 04:00 belongs to the day before, so an event from 18:00 to 02:00 is one shoot day
(`ShootDay.of(date)` on the Mac, `ShootDay.OfShot(local)` on Windows; on New Year's night,
01:30 on 1 January is 31 December of the previous year).

| Kind | Source, in order |
| --- | --- |
| Photo | EXIF `DateTimeOriginal`, then TIFF `DateTime`, then file creation date, then modification date |
| Video | Clip XML `<CreationDate value="…"/>` (Sony and some Canon), then file creation date, then modification date |
| Audio | File creation date, then modification date |

Date text is parsed by splitting on `: - T + .` and space, then taking year, month, day (and time).
Years ≤ 1980 or invalid months and days mean "no date" (cameras with an unset clock write
`0000:00:00`).

### 3.5 Camera

| Kind | Source, in order |
| --- | --- |
| Photo | EXIF/TIFF `Make` and `Model` |
| Video | Clip XML `<Device manufacturer="…" modelName="…"/>`. Then the container's model metadata, read from at most 3 clips per folder and reused for the rest of that folder. Then, if all photos on the card come from one camera, that camera. |
| Audio | None ("No camera info") |

**Short names** (`CameraNames.shortName`), applied to the model:

1. Remove a leading make: `Canon EOS `, `Canon `, `NIKON `, `Nikon `, `FUJIFILM `, `Fujifilm `,
   `OLYMPUS `, `Olympus `, `PENTAX `, `Panasonic `, `SONY `, `Sony `, `LEICA `, `Leica `, `RICOH `,
   `DJI `, `GoPro `, or otherwise the `Make` value followed by a space.
2. Sony: `ILME-FX3` → `FX3`; `ILCE-7M4` → `A7 IV`, `ILCE-7SM3` → `A7S III`, `ILCE-6400` → `A6400`
   (an `M<digit>` suffix with digit 2–6 becomes a Roman numeral).
3. Panasonic: remove `DC-` (`DC-GH6` → `GH6`).
4. Nikon: if the name starts with `Z `, change `_2` → ` II` and `_3` → ` III`, and remove the space
   after `Z` (`NIKON Z 6_2` → `Z6 II`, `Z f` → `Zf`).

The user can rename every camera folder in the import panel. Names are remembered per model, and
per card for files without camera info.

## 4. Importing

1. **Card inserted** (if Auto Import is on), or **Import** clicked: read the card in the background
   (section 3), leaving out files recorded as imported before (section 7.3).
2. If nothing is new, notify "Nothing new on …" and stop.
3. Otherwise notify the user and show the **Import panel**: one row per shoot day (oldest first)
   with photo, video and audio counts and size. For each day the user picks:
   - **New project** with a name, and where its photos and videos go (section 2.4). By default the
     first day is a new project and every later day is "same as" it.
   - **New in “<shoot>”** for each open multi-day shoot, with a name (section 2.5).
   - **New multi-day shoot…** with the shoot's name and the day's project name.
   - **Same as the previous day** (1.4.2), for every day but the first, right after New project:
     the project of the day listed above, whatever it is (new of any kind, existing, a shoot or a
     folder), following that day's own "Same as". Titled "Same as the previous day (“<name>”)" when
     the project has a name. Not offered when the day above is undecided.
   - **Same as** another day's new project on this card (of any kind).
   - The **pinned projects** (1.5), most recently pinned first, then the **2 most recently used
     projects** that aren't pinned.
   - **Choose a project…** (first; section 2.7) and **In “<folder>”** for each remembered folder.

   **Ticks (1.5)** replace "Skip for now". Each day has a tick box; only ticked days are imported,
   and unticked days are not recorded, so they're offered again next time. Every day starts unticked.
   A day can be ticked at any time (1.5.1). It is imported once it can be (`problem(day)` is nil: it
   has a project, Other… has its folders, a new shoot has its name, the project's drive is connected;
   a "Same as" day inherits the problem of the day it follows). A new project needs no name: without
   one it is named with its start date (`DD.MM.YYYY`), and its folder has only the date. A day is
   ticked by itself when it becomes ready (a project chosen, a new project's name typed, which also
   ticks the days "Same as" it), and when the user chooses a project for it even if it was ready
   already; a ticked day stays ticked until the user unticks it. A ticked day can be "Same as" an
   unticked one: that project is made all the same, starting on its earliest ticked day. Import is
   enabled when at least one day is ticked and every ticked day can be imported; otherwise the panel
   shows "Tick the dates to import." (nothing ticked) or the first ticked day's problem.

   **Pins (1.5).** A pin button next to the day's project pins or unpins it: a known project at
   once, a new project when the import starts (it then appears once the import has saved it). Each
   Recent entry of a card import has a pin for its projects (pinned or unpinned together; the entry
   stores `projectIDs`). At most **10** projects are pinned; the pin is disabled at the limit, with a
   tooltip saying to unpin one first. Pins never expire. They are stored, most recent first, in the
   settings (`pinnedProjects`: UUID strings on the Mac, a GUID list in `settings.json` on Windows).

   Below the days, the user can edit the **camera folder names**.
4. **Resolve projects.** A new project starts on the **earliest** day assigned to it and is
   created at its photos' and videos' destinations (section 2.4), with copies of their structures.
   If a project with the same name (case-insensitive), start day, projects folder, `folder` and
   `series` already exists, it is reused. A new shoot is added to the shoot list; a used one is
   marked used (section 2.5).
5. **Plan:** each file goes to `targetDirectory(kind, project, camera)` (sections 2 and 2.1);
   sidecars go with their file. Video projects receiving files get their video folders; with an
   Unedited / Exported split, projects receiving files get their empty Exported folders.
6. **Copy** with the copy engine (section 5) into the projects' folder. Projects moved to another
   drive are imported there, and the import is refused if that drive isn't connected.
7. **Record:** every file that is now safely in place (copied, or an identical copy was already
   there) is added to the card's import record. Projects are marked as used (recent list).
8. **Hand off** (optional, Settings › After importing: *Lightroom Classic* or *Lightroom*; default
   none). If the import copied at least one new **photo** (complete or with problems), open the
   distinct folders those photos went to in the chosen app (`PhotoHandoff.folders`), which shows its
   own import window with them. Videos, audio, sidecars and files that were already there are left
   out. Mac: `NSWorkspace.open(_:withApplicationAt:)`; an app that isn't running is launched first
   and given time to finish (Lightroom Classic 15 ignores files received while launching). Windows:
   the app's `Lightroom.exe` (found under `Program Files\Adobe\Adobe Lightroom Classic*` or
   `…\Adobe Lightroom CC`) started with one folder per argument. The hand-off never changes the
   import's outcome: it is logged, and the user is notified only when the app isn't installed.

Only one import copies at a time; others queue. Imports wait while a year is being moved.

## 5. The copy engine

Input: a list of (source file, target folder) pairs, a destination root (which holds the staging
folder) and options. Guarantees:

1. **The source is only read.**
2. **Never overwrite.** For each file try `name.ext`, then `name (1).ext`, … `name (9999).ext`:
   - free → copy there (and reserve the name, case-insensitively, so two files in one run can't
     claim it);
   - a file is there that **is the same file** → nothing to copy;
   - otherwise → try the next name.

   "Same file" means: same size, and modification times within **2 seconds** (FAT precision) or,
   if the times differ, **identical bytes**. FAT cards store local time, so a time-zone change shifts
   every date; the byte comparison prevents duplicates. In *strict* mode (used for year moves) the
   bytes are always compared.
3. **Free space:** refuse to start unless the files to copy plus 200 MB fit on the destination.
   Running out of space mid-way stops the run.
4. **Staged writes:** each file is written to `<destination root>/.sdbackup-staging/<random>`, then
   flushed to disk (`fsync`). Then it is always read back from disk, bypassing the
   cache, and its SHA-256 is compared with the SHA-256 computed while reading the source. Then the
   source's modification and creation dates (and, on Mac, extended attributes such as Finder tags)
   are applied, and the file is **moved** into place. The move fails rather than overwrite. The
   staging folder is emptied before and removed after each run.
5. **Errors:** a failing file is reported and the run continues, except: card removed → stop
   ("card removed"); destination gone → stop; out of space → stop.
6. **Cancellation** is checked between 4 MB chunks. A cancelled run leaves no partial files.
7. Callbacks: progress (at most about 10 per second), and "file completed" as soon as each file is
   safely in place.

## 6. Moving a year to another drive

Moves `<projects folder>/<year>` to `<chosen folder>/<year>` (`YearMigrator`). The year folders are
those named as the structures of that projects folder name them: its own photo and video
structures, the structures its projects were made with, and the standard one (a plain `2026`)
(`yearStructures(at:)`). The year list shows the years found that way, and every existing folder of
the chosen year is moved under its own name (`2026` and `2026 Projekti`, one after the other). A
folder that only contains a year (`Clients 2026`) is never moved.

1. Refuse if the destination is the same folder, or if the chosen drive folder doesn't exist.
2. Recreate **every folder**, including empty ones.
3. Copy every file with the copy engine in **strict** mode.
4. As soon as each file is safely in place, **delete the original**. A file that couldn't be
   copied, checked or deleted stays and is reported.
5. Afterwards delete `.DS_Store` and `._*` files and empty folders in the old year folder, deepest
   first, and the year folder itself if empty. Report how many items remain (for example symlinks).
6. Projects whose photo folder starts with one of that year's folders in the old projects folder now belong to the
   new one (their `libraryID` changes, section 7.1). With a separate videos folder, the user picks
   which folder to move the year from; moving it from the videos folder changes `videoLibraryID`
   instead. New projects are still created in the main projects folder.

Interrupted moves are safe to repeat: identical files already at the destination are recognised
byte for byte and the originals deleted.

## 7. Data files

All JSON is UTF-8 and pretty-printed with sorted keys. Dates are ISO 8601 in UTC
(`2026-11-02T14:08:00Z`), UUIDs are upper-case strings, and a shoot day is
`{"year": 2026, "month": 11, "day": 2}`. Readers must ignore unknown keys.

### 7.1 Shared: `<projects folder>/.sdbackup/library.json`

This file makes a projects folder portable between computers and operating systems. It contains
**no absolute paths**.

```json
{
  "formatVersion" : 1,
  "libraryID" : "7F1C2E0A-3B9D-4C51-9E2A-6D8B1F4A2C33",
  "projects" : [
    {
      "id" : "C3A15B7E-0D2F-4E8A-9B61-2F7C4D9E8A10",
      "lastUsed" : "2026-11-02T14:08:00Z",
      "libraryID" : "7F1C2E0A-3B9D-4C51-9E2A-6D8B1F4A2C33",
      "name" : "Ana Wedding",
      "startDay" : { "day" : 2, "month" : 11, "year" : 2026 }
    }
  ],
  "structure" : {
    "cameraFolders" : true,
    "levels" : [
      { "kind" : "mediaType", "photo" : "Photo", "video" : "Video" },
      { "exported" : "Exported", "kind" : "split", "unedited" : "Unedited" },
      { "kind" : "month", "monthLanguage" : "english", "monthStyle" : "numberAndName" },
      { "dateFormat" : "dayMonthYear", "kind" : "project", "nameOrder" : "dateFirst" }
    ],
    "mediaFolder" : "Media",
    "videoFolders" : [ "Media", "Project", "Assets", "Export" ]
  }
}
```

- `libraryID` identifies the projects folder. A folder without the file gets one with a new ID the
  first time it is used.
- `structure` (optional) is the folder structure for new projects (section 2.1); absent means
  standard. A project may have its own `structure`, the one it was created with (above, the
  project was made before the structure changed, so it has none and keeps the standard folders).
- A project's folders are derived from its own structure: with the standard one,
  `relativePhotoFolder` = `["2026", "Photo", "11 November", "02.11.2026 Ana Wedding"]`, joined with
  the OS separator under the projects folder.
- `folder` (optional, a project made in a chosen folder, section 2.3) and `videoLibraryID`
  (optional, videos in a separate projects folder, section 2.2) are left out when unused. A
  `videoLibraryID` equal to the project's own `libraryID` means the same folder.
- Since 1.3 (section 2.4): `videoStructure` in the file (the videos' structure for new projects) and
  in each new project (always written), `videoFolder` (the videos' chosen folder) and `series` (a
  multi-day shoot, section 2.5), all optional and left out when unused. A `videoStructure` that can't
  be read is read as the standard structure. Keep `videoStructure` when rewriting the file.
- When a folder is opened, its projects are merged into the local list. A project already known
  locally is replaced only if the file's `lastUsed` is newer. Write the file only when its content
  would change, and keep its `structure` when rewriting it.
- On Windows, set the Hidden attribute on `.sdbackup`.

### 7.2 Local to each computer

These hold paths or IDs that only make sense on one computer. They are not shared.

| What | Mac location | Content |
| --- | --- | --- |
| Where projects folders are | `~/Library/Application Support/SD Backup/libraries.json` | `[{libraryID, lastKnownPath, pathOnVolume, volumeName, markerPending?}]` |
| Project cache | `…/SD Backup/projects.json` | `{"formatVersion": 2, "projects": [...]}`, same project objects as 7.1 |
| Import records | `…/SD Backup/Imports/<card ID>.json` | section 7.3 |
| Multi-day shoots | `…/SD Backup/series.json` | `[{id, name, started, lastUsed, finished}]` (section 2.5) |
| Settings, camera names, history | UserDefaults (`destinationPath`, `videosPath`, `autoBackupEnabled`, `ejectWhenDone`, `notificationsEnabled`, `photoApp`, `lastMigrationPath`, `language`, `pinnedProjects`, `AppleLanguages`, `cameraModelAliases`, `cameraCardAliases`, `importHistory`) | |
| Log | `~/Library/Logs/SD Backup/backups.log` | plain text |

The Mac folders keep the app's earlier name, SD Backup, so existing data carries over. The Mac app's
identifier is `io.github.thudelja.notch` since 1.2; before, it was `com.sdbackup.SDBackup` (from the
icon-less SD Backup builds, whose blank icon macOS kept showing in notifications). On first launch,
1.2 copies the UserDefaults saved under the old identifier, once (`DefaultsMigration`). The Windows version uses `%APPDATA%\Notch\` for the files and `%LOCALAPPDATA%\Notch\Logs\` for the log.

**Finding a projects folder again:** try `lastKnownPath`; it counts only if its `library.json` has
the expected `libraryID`. Otherwise try `<root of each connected drive>/<pathOnVolume>`. On Mac the
drive roots are `/` and `/Volumes/*`; on Windows, every drive letter. `pathOnVolume` always uses
`/` separators. A drive mounted as `/Volumes/SSD 1` or `F:\` instead of `E:\` is therefore still
found. If the folder isn't found, its projects show "drive not connected" and can't be imported
into.

### 7.3 Import records (per card, local)

```json
{ "entries" : { "dcim/100canon/img_0001.cr3|25165824|895000000" : "/path/of/the/copy" } }
```

The key is `<path on card, lower-case, "/" separators>|<size in bytes>|<floor(modification time in
Unix seconds / 2)>`. A media file whose key is present is "imported before" and not offered again.
The value is informational only.

## 8. Windows equivalents

| Concern | Mac | Windows |
| --- | --- | --- |
| Language / UI | Swift, SwiftUI | C#, WinUI 3 or WPF |
| Menu bar panel | `MenuBarExtra` (window style) | Notification-area (tray) icon with a flyout, e.g. the H.NotifyIcon library |
| Card inserted / removed | `NSWorkspace` mount notifications | `WM_DEVICECHANGE` (`DBT_DEVICEARRIVAL`) or WMI `Win32_VolumeChangeEvent` |
| Removable media, reader info | DiskArbitration | `DriveInfo.DriveType == Removable`, `Win32_DiskDrive` (model, interface type) |
| Card ID | Volume UUID | Volume serial number (`GetVolumeInformation`) |
| EXIF / video metadata | ImageIO, AVFoundation | MetadataExtractor (NuGet): EXIF, most RAW formats, QuickTime/MP4 |
| SHA-256 | CryptoKit | `System.Security.Cryptography.SHA256` |
| Bypass cache, flush | `F_NOCACHE`, `fsync` | `FILE_FLAG_NO_BUFFERING` or `FILE_FLAG_WRITE_THROUGH`, `FlushFileBuffers` |
| Copy dates | `setAttributes` | `File.SetCreationTimeUtc`, `File.SetLastWriteTimeUtc` |
| Extended attributes | `copyfile(COPYFILE_XATTR)` | Not needed (optionally copy alternate data streams) |
| Move without overwriting | `FileManager.moveItem` | `File.Move(src, dst, overwrite: false)` |
| Notifications | UserNotifications | Windows App SDK app notifications (toast) |
| Start at login | `SMAppService` | MSIX `StartupTask`, or `HKCU\…\Run` |
| Eject | `NSWorkspace.unmountAndEjectDevice` | `CM_Request_Device_Eject` |
| Prevent sleep | `ProcessInfo.beginActivity` | `SetThreadExecutionState(ES_CONTINUOUS \| ES_SYSTEM_REQUIRED)` |
| Folder picker / alerts | `NSOpenPanel`, `NSAlert` | `FolderPicker`, `ContentDialog` |
| Packaging | `.app`, ad-hoc signing | MSIX or installer, code-signing certificate (avoids SmartScreen warnings) |

## 9. Windows-specific rules

- **Names:** apply the name rules of section 2 exactly. The Mac already uses them, so the same
  project gets the same folder name on both systems.
- **Long paths:** project paths can exceed 260 characters. Enable long-path awareness in the app
  manifest, or use `\\?\` paths.
- **Case:** treat names case-insensitively, as on Mac.
- **Shared drives:** format SSDs as **exFAT** to use them on both systems. Windows can't read APFS,
  and macOS can't write NTFS. Expect `.DS_Store` and `._*` files on drives used by a Mac; they are
  metadata and already skipped.
- **Time precision:** NTFS stores 100 ns, exFAT 10 ms, FAT 2 s. The 2-second tolerance covers all
  of them.
- **AutoPlay:** Windows shows its own prompt when a card is inserted. Register the app as an
  AutoPlay handler ("Import with Notch") rather than competing with it.
- **Drive letters change:** never store them. Identify cards by volume serial and projects folders
  by `library.json` (section 7.2).

## 10. Tests to port

The core tests describe the required behaviour. Port them first, then make them pass.

| File | Tests | Covers |
| --- | --- | --- |
| `BackupEngineTests.swift` | 15 | Structure and dates, incremental runs, never overwriting, time-zone shifts, same size with different bytes, numbered names, skipped metadata, empty files, progress, refusing unsafe destinations, cancellation, name rules |
| `ProjectImportTests.swift` | 12 | Classification, sidecar pairing, camera short names, date parsing, Sony XML, folder names, import records, card analysis, end-to-end import into the project layout, the photo hand-off |
| `YearMigratorTests.swift` | 7 | Moving a year, resuming, strict duplicate checks, leftovers, refusing the same folder, disconnected drives, listing years |
| `ProjectLibraryTests.swift` | 7 | `library.json` without absolute paths, stable IDs, finding a folder at a new mount point, rejecting look-alikes, relative project folders |
| `ProjectLocationTests.swift` | 9 | Projects in a chosen folder (paths, the structure's folders inside it), videos in a separate projects folder (paths, Exported folders), the new `library.json` fields and the other platform's JSON |
| `DestinationTests.swift` | 11 | Photos and videos with their own structures and folders, the automatic Photo / Video level, chosen folders per kind, multi-day shoots (a calendar shoot's layout), 1.2 projects keeping their videos, the new fields in both platforms' JSON, the Slovenian default folders |
| `FolderStructureTests.swift` | 17 | The standard structure matches section 2, month and date styles, custom structures, Unedited / Exported above and inside the project folder, validation, projects keeping their structure, `structure` in `library.json` (round trip, the other platform's JSON, unreadable structures), the year folder's name, moving a year (with named year folders) |
