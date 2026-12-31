# Local mod classification

For a Chinese troubleshooting guide with sources and reproduction steps, see
[MEGA39+ 曲包排查指南](SongLibrary.md). Classification, library findings and
manual run status answer different questions. A category alone cannot tell
whether the game will display a song.

Diva Mod Manager keeps the category reported by a mod author or download site,
but it does not trust that value as the only source of truth. `ModClassifier`
scans installed content without modifying it and returns a separate primary
category, additional category labels, format variant, confidence, and evidence.

## Reliable signatures

| Structure | Interpretation |
| --- | --- |
| `rom/mod_pv_db.txt` plus charts or song media | Legacy custom song |
| `rom/nc_db.toml` | New Classics content format |
| `nc_db.toml` plus charts, but no song audio or movie | Additional difficulties |
| Song database or charts plus `rom/sound/song` or `rom/movie` | Custom song |
| Only `rom/sound/song/*.ogg` | Cover |
| `rom/mod_gm_module_tbl.farc` | Module |
| `rom/mod_gm_customize_item_tbl.farc` without the module table | Accessory |
| `spr_nswgam_*`, `aet_nswgam_*`, or common game-menu archives | User interface |
| `rom/sound/bgm/*.ogg` without song-pack signals | Sound replacement |
| A non-empty DLL listed by root `config.toml`, with the file present | Plugin |

Matches are case-insensitive. A `rom` directory may be below a configured
include root such as `AP/rom` or `Base Songs/rom`. Database filenames must be
direct children of that `rom`; `rom/backup/nc_db.toml` does not count. When a
valid `include` list exists, files outside those roots are ignored.

The classifier collects all flags before assigning scores. This is important
for mixed packs: a single mod may legitimately be both `Custom Song` and
`Module`, or `Custom Song`, `Plugin`, and `User Interface`. Folder names are
never used as evidence.

## New Classics details

The plugin reads `rom/nc_db.toml` under a mounted content root. The
`[[songs]]` table uses positive integer IDs and flat difficulty keys such as
`ex_extreme`. The inspected version accepts up to three entries per difficulty,
defaults to `ARCADE`, and also supports `CONSOLE` and `MIXED`. A repeated style
can replace another entry. A second definition of a difficulty can clear the
preceding list. The library flags these cases, nested legacy keys, and
unavailable base songs or plugins. A script may live outside `script_nc`.

An explicit New Classics chart can extend an existing stock song. A separate
Legacy exception recognizes a locally supplied `extreme.1` marked as extra,
with length at least two and the standard `rom/script/pv_NNN_extreme_1.dsc`
path. Outside Eden Core the database must reference the stock audio and base
Extreme chart, and no included root may supply a replacement for either.
Unregistered local charts aimed at a stock PVID still need review.

The first four bytes of a DSC help identify the chart encoding.

| Signature | Chart encoding |
| --- | --- |
| `0x12020220` | F |
| `0x43535650` (`PVSC`) | F 2nd / X |
| `0x25061313` | New Classics |
| Plausible `yyMMddHH` stamp from `0x10101514` onwards, including `0x14050921`, `0x13122519` and `0x15122517` | Future Tone hint after excluding the explicit formats above |

The classifier combines DSC encoding with databases and media to distinguish
custom songs from added difficulties. Header inspection is
bounded to 64 charts per mod so selection remains responsive on large packs.

## Eden Project details

The Eden Project collection contains Eden Core, themed song packs, a Module
Pack and resource patches. Some pack releases list Core as a requirement.
The manager warns when it cannot confirm the expected Core installation and
checks the actual files separately. Stock-PVID mappings in the Module Pack
receive the same protection as other shared metadata.

Legacy Eden databases use `difficulty.<name>.length` as the active array size.
Indexed template fields at or above that length are ignored. If a declared
active slot is absent, it remains a real missing-chart error. `another_song.*`
records are optional vocal alternatives, so missing alternate audio degrades a
song to a warning without making its base chart unplayable.

For active content the library resolves local audio and video in DML priority
order, including higher-priority covers. A nonempty priority list limits which
mods load. Without that list the manager estimates order by directory name.
A missing include disables file mounting but does not preclude a DLL-only mod.
The manager can check the game's CPK file index for inherited media. Playback
only opens local Ogg Vorbis and WAV files from the selected package or library.
Inactive packs and isolated package previews do not borrow other mods' files.
Chart ownership checks require the declaring mod to supply the chart locally
except for explicitly supported inherited charts.

Eden Core is accepted only when its configured name and author match the
official release and `settings.toml`, `rom/mod_pv_db.txt`, `DLCChecker.dll`,
`OldMan.dll`, and `SaveDataMigrator.dll` are present and declared. A matching Core
may add Extra Extreme charts to stock PVIDs 83, 93, 95, 276, 434, and 623 only
when slot `extreme.1` is marked extra, the declared Extreme length is at least
two, and the exact local file is `rom/script/pv_NNN_extreme_1.dsc`. Its stock
base chart and media may then be inherited. PVIDs 19, 27, and 207 are restored
PC songs and are handled as full songs.

Chartless records can be linked to a full-song provider for editing protection.
Multiple active Legacy definitions for one ID still trigger a load-order
finding, including patches. Ordinary DML can select a whole record even when
difficulty names or levels differ. A detected Patch PV DB plugin makes the
actual merged result uncertain. Shared Core, Module and artwork records
remain protected from whole-song deletion.

## Database ownership and abandoned resources

Song Manager treats active entries in `mod_pv_db.txt`, `mod_nc_pv_db.txt`, and
`nc_db.toml` as the authoritative song manifest. It compares that manifest with
files in the conventional MEGA39+ song locations below:

| Location | Candidate resource |
| --- | --- |
| `rom/script/**/*.dsc`, `rom/script_nc/**/*.dsc` | Chart |
| `rom/sound/song/**/*.ogg` | Song audio |
| `rom/movie/**/*.{mp4,usm}` | PV video |
| `rom/2d/spr_sel_pv*.farc` | Per-PVID song artwork |
| `rom/add_param/**/*.adp` | Additional parameter |

An existing file is declared when an active database field resolves to its
exact path. New Classics scripts use the exact `script_file_name`; Legacy array
slots beyond a valid `difficulty.<name>.length` remain inactive. Per-PVID
artwork and additional parameters are also accepted through the standard raw
PVID naming convention. A FARC named by a local `mod_spr_db.bin` sprite set is
database-owned even when its filename has a custom suffix. Shared
`spr_sel_pvtmb*` archives are not classified as abandoned files because one
archive may contain thumbnails for many songs.

The remaining candidates are shown as abandoned resources. They stay outside
`Difficulties`, health checks, PVID conflict and patch matching, and
`ReferencedAssetPaths`, so deleting a song cannot silently delete a draft.
Files actually resolved as media for another enabled mod are removed from the
abandoned set after the complete virtual-file-system scan.

If a PVID has no database entry, Song Manager creates a searchable, read-only
abandoned-resource row when a chart establishes that the content is a song
draft. Audio-only content is left to the Cover classifier rather than being
promoted to a song. Unregistered charts targeting an MM+ stock PVID remain a
blocking exception: DivaModLoader can overlay those physical paths without a
song metadata record. The row remains read-only and is labelled as abandoned,
but it reports the stock-song override risk in red. Declared New Classics and
verified Legacy Extra Extreme extensions receive specific exemptions.

## Song health and manual overrides

Runtime checks are specific to MEGA39+ and distinguish required assets from
optional or inherited content. Missing main audio, every usable chart, or a
video that is explicitly declared by the database is blocking. If at least one
chart remains usable, unresolved chart slots are a warning instead. Empty
Legacy/New Classics placeholders already satisfied by a matching local chart
do not produce a warning. `another_song.*` audio is an optional vocal variant,
so its absence remains a warning even when the song supplies media for a patch
or an Additional Difficulty target.

A full song with no declared movie is treated as a 3D PV and does not require a
video file. This exception does not apply to Additional Difficulty entries,
which inherit their target song's media. Missing Thumbnail, Jacket, or
Background sprites are warnings and are reported separately.

Two enabled full-song definitions that reuse a PVID normally conflict. A
compatibility exception applies when every definition has the same configured
mod name, declared authors do not disagree, and the entries share a song name.
Only charts whose DSC files exist are compared. Difficulty identity uses the
normalized difficulty name, including the `ex_` distinction, but not the
database array index:

| Same-source overlap | Automatic status |
| --- | --- |
| No shared difficulty, both have working local charts | Warning |
| Shared difficulty, disjoint known star ratings | Warning |
| Shared difficulty and star rating | Broken |
| Shared difficulty with an unknown/invalid star rating | Broken |

An explicit Extra chart in slot 1 can exist without any base fields in slot 0.
The library keeps declared but unresolved references visible. Rows containing
only stray metadata stay available for inspection and are excluded from song
counts, preview comparisons and install identity checks.

The visible load-order findings also cover intended replacements. The
independent selection-risk filter checks file headers, menu cue times and
optional silent decoding. Selection and visibility findings raise otherwise
ready records to Warning. Artwork checks validate sprite and texture bounds
and flag overlapping IDs across mounted sources. None of these checks loads
a mod DLL or runs the game. Users can persistently override the
final status to Ready, Warning, or Broken, or return it to Automatic. Overrides
are stored in `%LocalAppData%\DivaModManager\song-run-status-overrides.json`.
They change filtering and display without deleting the automatic diagnostic.
Invalid, incomplete, or unsupported override documents are ignored.
User-facing song-management errors and
health reasons are displayed in Chinese, while original exception details are
retained only in the log.

## Sources

- [DIVA Mod Loader configuration and `mod_pv_db.txt`](https://github.com/blueskythlikesclouds/DivaModLoader)
- [New Classics database loader](https://github.com/mrcloverthecoder/nc/blob/c41d4f1c7113ff44dbc7afb888803ea252e201f6/src/db.cpp)
- [New Classics DSC parser](https://github.com/mrcloverthecoder/nc/blob/c41d4f1c7113ff44dbc7afb888803ea252e201f6/src/game/dsc.cpp)
- [MM+ Song Mod Creation Guide](https://gamebanana.com/tuts/15681)
- [Comfy Studio chart tooling](https://docs.divamodarchive.com/Comfy_Studio_F2X)
- [Diva Mod Archive: New Classics](https://divamodarchive.com/post/169)
- [Diva Mod Archive: Console Charts](https://divamodarchive.com/post/149)
- [Eden Project v5.6](https://gamebanana.com/mods/405848)
- [Eden Project Core](https://gamebanana.com/mods/478684)
- [Eden Project official pack collection](https://gamebanana.com/collections/75181)
- [Eden Project v5.6 archive](https://archive.org/details/v-5.6-full)
