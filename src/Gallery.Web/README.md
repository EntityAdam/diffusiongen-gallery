# DiffusionGen Gallery

A local-only application for organizing an encrypted media library.
Browse, rate, tag, review duplicates, and optionally describe media with your own
vision model. No model is bundled.

The web interface runs on your computer. Media may be stored on local drives or
NAS/SMB shares, but new catalogs must be on a local drive. This is a single-owner
application, not a remotely accessible gallery service.

## Getting started

Install the .NET 11 SDK. From the repository root, run:

```powershell
dotnet run --project .\src\Gallery.Web\Gallery.Web.csproj
```

Open **http://127.0.0.1:5189**.

1. Choose **Create** from **Switch gallery**.
2. Enter a gallery name. A unique local catalog directory is provided; change it
   under **Storage options** if needed.
3. Enable **Split catalog and media folder** to choose a separate **Media folder**,
   including a NAS/SMB path. Otherwise media stays beside the catalog.
4. Choose a unique passphrase of at least 14 characters.
5. **Save the 32 recovery words offline before continuing.** They are shown only
   once. Losing both the passphrase and recovery words makes the gallery
   unrecoverable.
6. Open the gallery, then use **Ingest media** to import media.

The catalog contains the database and encryption header. The app remembers the
last successfully opened gallery; use **Switch gallery** to open, create, or
restore another one. Default galleries are beneath
`%LOCALAPPDATA%\DiffusionGenGallery\galleries` on Windows.

All paths are entered manually and refer to the computer running the application,
not to a separate browser device. Use fully qualified paths, such as
`D:\Pictures` or `\\server\share\media`. New catalog, restore, and whole-gallery
move destinations must be local; UNC and mapped network drives are rejected.
Existing network catalogs can be opened for migration, but local catalogs are
recommended.

## Gallery browsing tests

Run the component and state tests with `dotnet test src/tests/Gallery.Tests` from
the repository root. The keyboard-to-save test uses a real Chromium browser and
starts its own loopback server with a temporary gallery; no running app or
personal gallery is needed. To run it:

```powershell
dotnet build .\src\tests\Gallery.BrowserTests
pwsh .\src\tests\Gallery.BrowserTests\bin\Debug\net11.0\playwright.ps1 install chromium
dotnet test .\src\tests\Gallery.BrowserTests --no-build
```

## Experimental Turso catalog adapter

SQLite remains the default storage adapter. To create an experimental local
Turso vault, set `Gallery__CatalogBackend=Turso` before starting the application:

```sh
Gallery__CatalogBackend=Turso dotnet run --project src/Gallery.Web/Gallery.Web.csproj
```

For PowerShell, set `$env:Gallery__CatalogBackend = 'Turso'` and run the usual
startup command. The setting applies to **new vaults**. Existing vaults select
their adapter from their header, independently of this setting. It does not
convert an existing gallery. Turso vaults use header version 2 and
`CatalogFormat: "turso-v1"`; older application versions reject this format.

The application calls `IGalleryStore` and `IGalleryStoreFactory` ports. The
existing `GalleryStore` adapter retains SQLite/DbUp and its encrypted-record
format. `TursoGalleryStore` owns its native connection handling, operational SQL, typed
record mapping, indexed first-page reads, snapshots, and logical fingerprints.
`Gallery.Migrations` owns schema scripts and DbUp upgrades for both adapters.
Catalog edits and their queued drive work still share a transaction.

The Turso catalog has ordinary typed media columns, separate metadata,
generation, collection membership, and thumbnail tables, and no `images.record`
column. Turso encrypts database/WAL pages using AES-256-GCM and a separate key
derived from the vault master key. Catalog records, settings, and thumbnails
do not use application-level encryption envelopes in this adapter. External
media, queued-operation payloads, vault key wrapping, and backup manifests
retain their existing application encryption. Passphrase changes and recovery
continue to unlock the same vault key.

This uses the published `Turso.Data.Common` 0.8.3 driver directly: that release's
SQLite facade does not accept the local encryption keywords. Connections are
unpooled and serialized per store. Explicit import/recovery operations reuse a
connection that closes before their vault-key leases are released; isolated calls
close their connections after use. Automatic WAL maintenance requests a truncating checkpoint
at 64 MiB between completed operations, allowing one transaction of overshoot.
Failed maintenance is counted and retried on a later call after at least 30
seconds; it cannot turn a successful import commit into a failure. The adapter
checkpoints and closes a catalog before copying a snapshot or publishing staged
files, because the native driver retains an exclusive file handle while open.
No remote connection, cloud account, or replication is configured.

This is an experiment with [Turso's native encryption](https://docs.turso.tech/tursodb/encryption),
which upstream still marks experimental. The database header, filesystem sizes,
and modification timing remain visible. Decrypted pages/keys exist in process
memory; lock is not a memory-erasure guarantee. Temporary-store configuration
uses memory, but this is not a security audit of the native driver or its output
paths. Use disposable data or independently retained backups while evaluating it.

The first page is selected through a persistent SQL index. The existing
full-catalog UI load/filter/search path is retained for compatibility; this
experiment does not yet deliver SQL paging for every view or eliminate global
full-record memory use. The stress harness supports `--catalog-backend turso` for new build, simulation,
and large-image galleries and detects the backend for opening measurements. Its
read-only catalog profiler still targets the SQLite format. A local macOS run
reached 200,000 items at approximately 102 imports/second, with warm first-page
readiness of 206 ms at 200k. See the [measurements and comparison](../../docs/performance/2026-10-31-turso-results.md).
Windows native execution, cold-cache opening, and full-catalog loading need
separate validation.

To override the initial gallery directory:

```powershell
$env:Gallery__DataDirectory = 'D:\PrivateGallery'
dotnet run --project .\src\Gallery.Web\Gallery.Web.csproj
```

Do not expose the application through a proxy, tunnel, or public port. An unlocked
gallery has an exclusive checkout: another session or process cannot unlock that
gallery until it is released. Different galleries can run on different loopback
ports.

## Opening large galleries

Opening uses an encrypted index of the newest items to make the first page usable
before reading the rest of the catalog. You can view and edit those items while
the remaining library loads in the background. Search, filters, grouping, further
pages, ingestion, duplicate finding and library counts become available when the
full load finishes. A status message shows this pending state and offers a retry
if the background load fails. Locking or switching galleries cancels the load.

The first open after upgrading, or after a membership change invalidates the
index, needs one full scan to rebuild it. Rating, favorite and notes edits preserve
a valid index. Imports, removals and deletion-mark changes invalidate it; the next
completed catalog load rebuilds it. The index contains encrypted IDs and a catalog
revision; page items are read from authoritative records in a consistent snapshot.
This improves opening time but still loads the full records into memory eventually.

### Experimental infinite scroll

Open **Settings → Experimental features** and switch on **Infinite scroll gallery**.
The preference is saved in the current vault and takes effect when you return to
the gallery. **Change view** contains the thumbnail-size slider. Switching off
the experiment restores paging and your previous Compact or Detail setting.

### Capturing local gallery performance

Start the app with the `Gallery:BrowsingDiagnostics` configuration value set to
`true` to enable browser timing for this run. For example, on macOS or Linux:

```sh
Gallery__BrowsingDiagnostics=true dotnet run --project src/Gallery.Web --no-launch-profile
```

Install the `dotnet-counters` .NET tool if needed. Run `dotnet-counters ps` to find
the Gallery.Web process, then start a capture before entering the gallery.
Browse in either mode and stop the capture with Ctrl+C. The command below
explicitly saves a local JSON file.

```sh
dotnet-counters collect --process-id <PID> --format json --output gallery-browsing.json \
  --counters Gallery.Web.Browsing,Gallery.Core.Catalog,System.Runtime
```

The browsing meter records retained thumbnail payload bytes, pending and active reads,
discarded reads, mounted cards, and sampled browser preview readiness. Entry
timing starts when the gallery mounts. Paged navigation starts at the page
button, and infinite scrolling samples the final window after a scroll burst.
The app reports unavailable previews separately. For browser process memory, use
the browser's performance tools alongside the .NET capture.
The experimental view uses revocable browser URLs for streamed thumbnails.

Browser timing is off on a normal launch. The diagnostic payload uses counts,
bytes, durations, and fixed labels. The app has no automatic upload or report
file for this feature. The vault-open trace and storage meter remain available
to local diagnostic tools. Ingestion's **Save performance information** switch
continues to show a per-import summary in the app and write it to the configured
application log. [Stress harness and existing diagnostic sources](../perf/Gallery.Stress/README.md).

## Importing media

1. Open **Ingest media**, enter a source folder, and select **Scan**.
2. Choose whether to include subfolders, images, and videos.
3. Check the selected count, available disk space, and estimated size change.
4. Leave **Delete original media** off to keep the source files.
5. Select **Ingest**. Review the final counts and per-file issues.

Changing the source or recursion setting requires another scan. Newly added files
also require rescanning. If a selected file changes or disappears, ingestion stops
and requires a new scan. Do not edit, rename, or replace source files during import.
Browser uploads and drag-and-drop imports are not supported.

| Media | Requirements and limits |
|---|---|
| PNG, JPEG, WebP | Up to 50 MiB, 40 megapixels, and 16384 pixels per dimension. Animated images are rejected. |
| MP4 video | Up to 256 MiB and 16384 pixels per dimension. Both ffmpeg and ffprobe are required; browser playback also needs a compatible codec, such as H.264. |

The **Supported Media** and **3rd party** sections show support and video-tool
availability. The app finds ffmpeg/ffprobe using `Gallery:FFmpegPath` (a folder or
executable), then PATH, then Windows WinGet links.

New imports preserve the original media bytes without re-encoding. Images use
encrypted `.dpng` containers regardless of image format; videos use `.dmp4`.
The encrypted catalog retains the original filename, full source path, containing
folder, and source creation date when available. Earlier records may not have a
creation date, and older converted imports retain their stored format.
Exact source-byte duplicates are reported rather than imported again.

**Delete original media** permanently deletes each source only after the encrypted
import is committed and verified. Deletion failures are reported even when import
succeeds. This bypasses the Recycle Bin and is not secure erasure.
Video import briefly uses a plaintext temporary file; see
[Privacy and recovery](#privacy-and-recovery).

### Delete originals after import

In **Import media**, open **Originals** and choose **Scan originals**. The scan
checks the recorded source paths and file sizes without reading file contents.
Select originals individually or use **Select all** to select eligible files on
every page. **Select none** clears the selection. Choose **Delete originals** and
review the paths before confirming permanent deletion. The gallery copies are kept.

For each selected file, the app verifies the encrypted gallery copy and checks
the original's hash as part of deletion. It reports results per file. You can
delete an original while its gallery copy is in Trash. Older imports without a
byte-for-byte gallery copy and originals that have moved or have no recorded path
are unavailable. Deletion bypasses the Recycle Bin.

The catalog records the latest original deletion and whether it happened during
ingestion or Originals cleanup. View this entry in **Originals** or in the item's
File details. A missing file without a recorded deletion may have been moved or
deleted outside the app or before tracking was available. An interrupted deletion
is shown as unconfirmed when its outcome cannot be verified.

### Import options

The size change is an estimate, not a guarantee. A separate, more conservative
free-space check runs before import and does not count future original deletion
as available space. Successful earlier batches remain imported if a later batch
fails.

Under **Advanced**, select HDD, SSD, or Custom performance settings and save them
per gallery. Custom supports 1-32 workers and batches of 1-64 files. Changes are
marked unsaved and must be saved before ingestion. More workers use more memory. Optional performance information reports timings without file
or folder names.

## Browsing and organizing

Action successes and failures appear as toasts across workflows. Dialog validation
and ongoing job status stay beside their controls. Collection organization changes
offer **Undo organization change** above the current workspace, including changes made by dragging
sets. The latest organization change can also be undone in full-screen viewing and stays
available when changing screens or closing the viewer. Locking or switching galleries clears
it. Creating a collection or set clears the previous undo action. **Refresh** reloads data without repeating a failed mutation.

Collections and Unorganized hide media in Trash by default, matching Gallery. Use
**Include Trash** to show them; **Clear filters** returns to active media only. Collection
navigation, filters, sorting, selection and paging pause while a change is being saved.

Unsaved LLM, backup destination, and ingestion settings offer **Save changes**,
**Discard changes**, or **Keep editing** before changing sections. Escape keeps the
draft open; a failed save preserves the draft and pending navigation.

The sidebar includes **Gallery**, **Change view**, **Filters**, **Organize**, **Review**,
**AI analysis**, **Collections**, **Tags**, **Duplicates**, **Import media**, and **Trash**.
Collapse it to an icon rail when you need more space.

**Change view**, between Gallery and Filters, opens a drawer with thumbnail size,
grouping, sorting, full-screen view, and **Compare**.

Select exactly two still images with the same aspect ratio to enable **Compare**.
Their resolutions can differ. Drag the vertical divider right to reveal more of
the second image or left to reveal more of the first. You can also focus the
slider and use the arrow keys. Press `Esc` to close and keep your selection.

**Organize**, directly below Filters, opens a right-side drawer for moving selected
media into collection sets and adding or removing tags.

### Trash

Open **Trash** below Import media in the sidebar to review marked items. Select
items with the check mark or `X`, then restore them or permanently delete them.

### Compact and Detail cards

Choose **Thumbnail size** in Change view:

- **Compact:** 49 cards per page, no filenames or metadata; rating stars sit above
  the favorite and trash-can icons.
- **Detail:** 12 cards per page, with uncropped previews, filename and status icons
  on the first line, then dimensions, approximate megapixels or video duration,
  and original size in MiB. Model names and a two-line positive prompt appear when
  ComfyUI metadata provides them. Stars, heart, and trash-can icons share the
  bottom footer row.

Detail is the default. Existing Comfortable/Large preferences load as Detail.
Megapixels round to the nearest whole MP, with a minimum of 1MP. Video duration
uses `hh:mm:ss`.

Detail-card indicators have tooltips on hover or keyboard focus:

| Indicator | Meaning |
|---|---|
| `image` / `video` | Media type; always shown in muted green. |
| `eye` | Saved vision analysis; muted green. |
| `eye-dashed` | An AI suggestion awaits acceptance, including when older saved analysis exists. |
| `eye-off` | No saved vision analysis or pending suggestion. |
| `circle-check` | Reviewed; muted green. |
| `circle-dashed-check` | Not reviewed. |
| `sparkles` | ComfyUI generation metadata detected; muted green. Absent metadata does not prove the item was not generated. |

**Vision status is currently inferred:** saved vision notes or an analysis model
produce the `eye` icon. It is not a persisted record of clicking **Approve & save**.
General review status is separate from vision status.

Click a star to set a rating; click the current rating to clear it. Setting a
nonzero rating or marking an item for deletion also marks it reviewed. Clearing a
rating or unmarking deletion does not reset review status. Trashing only marks
media; it does not delete files.

### Selection, filters, and organization

Use the select button on a card, including in Trash. Shift+click selects a range
across pages in the current sort order; Escape clears selection. Changing search,
filters, grouping, or sorting clears selection in Gallery and Collections. Paging
keeps selection.

Collections are virtual and never move files. In **Organize**, you can request AI
tag suggestions for up to 24 selected items and choose **Apply** for each suggestion.

Filters include collections, tags, ratings, review status, favorite/deletion state,
source/current folders, text/metadata, vision and diffusion models, media type,
dimensions, orientation, analysis status, and import dates. Text search includes
user descriptions. **Group by same prompt** groups exact positive-prompt matches;
**Group by diffusion model** groups embedded model names. Prompt groups can be
filtered with **Show only these**. Model-name filtering is partial and
case-insensitive. Collections and Unorganized use the same media search matching
within the displayed scope, including original names, metadata, tags, and both kinds
of notes. Text fields wait 300 ms after typing stops before filtering;
Enter or leaving the field applies the pending value immediately. While a filter
is processing, newer text stays visible and only its latest value is queued.
**Reset filters** cancels pending text updates. In the **Tags** screen, each tag’s
**View** button opens Gallery, clears the current filters, and filters by that exact tag.

**Settings → Tag import/export** supports **Import CSV** and **Export CSV** for the tag
catalog. Files use UTF-8, a single `tag` header, and one tag per row. Export includes
unused definitions and quotes names correctly. Import accepts quoted fields, UTF-8
BOMs, and blank lines; duplicate names are skipped case-insensitively while existing
spelling is preserved. Imports add definitions without changing media assignments
or saved filters. The whole file is validated before saving; invalid CSV or tag
names leave the catalog unchanged. Files may be up to 10 MiB. Existing tag rules
still apply: 1–100 characters, without commas or control characters.

```csv
tag
landscape
"soft ""window"" light"
```

### Media details

Click a thumbnail in Gallery, Collections, or Unorganized to open the same details
dialog. Full-screen viewing is an explicit action and keeps the originating page’s
media sequence. The preview has a download icon at the top
right and a full-screen icon at the bottom right. Rating, favorite, and trash
controls sit below it.

Desktop uses **File**, **Generation** (when detected), and **Notes** tabs; mobile
stacks the sections. The preview scales proportionally within the desktop dialog.

- **File:** original filename, dimensions, size, video duration, source creation
  date, import date, and original source path. Missing source creation dates show
  **Unknown (not captured)**, not the import date. Filesystem creation dates are
  not necessarily generation dates.
- **Generation:** ComfyUI model filename without `.safetensors`, steps, CFG,
  sampler/scheduler, positive prompt, and negative prompt when present.
  **Download workflow** exports the workflow or API prompt. UI-only workflows may
  be detected without providing parsed fields. Other tools' metadata and raw JSON
  are not displayed.
- **Notes:** separate **Description** (your notes) and **Vision notes** textboxes.
  **Save notes** saves both. **Analyze locally** stages a suggestion without saving.
  **Approve & save**
  replaces vision notes, adds suggested tags to existing tags, and records the model.
  Your description is saved separately. Save or discard edited notes before approving.
  Unsaved notes show a status; leaving details offers **Save changes**, **Discard changes**,
  or **Keep editing**. Escape keeps editing when that choice is open.

Manage collections/tags through Organize, not this dialog. Current encrypted paths
and move/rename controls are not exposed here.

### Keyboard shortcuts and full-screen viewing

Open **Keyboard shortcuts** directly above **Settings** in the sidebar for an
in-app reference covering gallery cards, fullscreen, review modes, and panic lock.

Curation shortcuts target the card under the pointer, falling back to the focused
card when no card is hovered. Arrow keys continue from keyboard focus:

| Key | Action |
|---|---|
| 1-5 / 0 | Set / clear rating. |
| F | Toggle favorite. |
| D | Toggle deletion mark. |
| X / Shift+X | Toggle selection / select a range. |
| Escape | Clear selection. |
| Arrow keys | Move card focus. |

The same shortcuts work in Collections and Unorganized. They are ignored while
typing or while a dialog/viewer is open.

In Gallery, press **E** to download the selected item, or a ZIP containing all
selected items if more than one is selected. With nothing selected, **E** does
nothing. Downloads are decrypted copies and are not protected by the gallery.

**Full screen view** in Change view opens the current page; the details preview
also provides access. Left/Right navigate within that page, D toggles deletion,
F toggles favorite, O shows original size, P fits to the window, and Escape closes.
In ordinary fullscreen browsing, clicking the current star clears the rating;
0 clears it by keyboard, and 1–5 sets a rating. Guided review retains explicit
rating decisions and advances after each decision. Rating, favorite, and deletion
mark changes save immediately; the viewing sequence stays fixed until closing.

In Gallery, select media and press **T** to edit tags in a dialog, or use the same
editor in the **Organize** drawer. The dialog edits the selection captured when it
opened. The drawer follows the current selection; changing the selection discards
its unsaved draft. Both stage edits until **Save changes**. Cancel the dialog or
choose **Discard changes** in the drawer to leave the media untouched.

The editor shows how many selected items have each tag (for example, **2 of 5 selected**).
New tags apply to all selected items; removing a tag removes it from all of them.
Unchanged tags retain their original assignments. Collections and fullscreen use
the same editor.
The move dialog stages new collections and sets until **Move**. Cancel discards
the destination draft. Creation and placement commit together; a failed move leaves
no new destinations. Undo restores both the placement and destination catalog.

Media details and removal confirmation use modal dialogs: focus stays inside,
Escape closes when idle, and closing returns focus to the opener.

Fit mode uses viewing previews; original-size mode loads the stored original.
Video playback depends on the browser's codec support.

### Guided review

Choose **Review** in the sidebar to open the right-side drawer with random order,
review goal, and **Start Review** controls.

In the Review tool, choose a **Goal** (default 10) and **Start Review**. It selects
pending, unmarked items from the current filtered results across all pages,
limited to the number available. **Random order** samples without duplicates;
otherwise the current sort order applies. The sequence stays fixed for the session.

| Key | Review decision |
|---|---|
| K | Mark reviewed and clear deletion; preserve rating/favorite. |
| F | Mark reviewed, favorite, and clear deletion. |
| D | Mark reviewed and mark for deletion. |
| 1-5 | Rate, mark reviewed, and clear deletion. |
| S / Skip | Advance without changing the item. |
| Arrows | Browse without a decision. |

Decisions save immediately and advance. **Undo** restores the previous review
state, rating, favorite, and deletion mark; skips are not undo entries.
Completion requires a decision or skip for every session item. Skipped items
remain pending in the library; browsing past an item does not count as reviewing
it. Closing early retains saved decisions.

### Duplicate finder

Scan for likely duplicates, including resized/re-encoded media. Results are
recommendations, not proof that files are interchangeable. A keeper is recommended
using review-related preferences such as rating, favorite, resolution, and size.
Marking extra copies is reversible; remove them permanently through Trash.

**Review in full screen** or **Review & choose keepers** lets you keep one or more
copies. **Apply** unmarks kept copies and marks the rest, then advances. **Skip
group** changes nothing. Shortcuts: Left/Right copies, Up/Down groups, K toggle
keep, A apply, S skip, O original size, P fit, Escape close.

## AI analysis

Under **Settings > LLM endpoints**, configure one or more OpenAI-compatible
endpoints. Each has a name, optional bearer API key, vision model, and timeout
(10–3600 seconds, default 180). Each enabled endpoint takes the next available
images from a shared queue up to its **Concurrent vision requests** limit,
which defaults to 1. Vision prompts,
output format, and tag policy are shared. The first endpoint also handles
text-only set suggestions.

**Fetch models** checks the selected connection without saving settings. Use a
sample image to verify vision support and the chosen output format. Save the
settings before analysis.
**Model generation settings** exposes response token limits for vision analysis
(default 800) and text-only set destination requests (500), plus vision temperature (0.2) and text temperature (0.1). Token limits must
be positive whole numbers; temperatures must be between 0 and 2. Existing saved
settings retain these defaults until changed. These settings are encrypted with
the rest of the LLM configuration and apply to subsequent requests after saving.
Thinking models may count reasoning against the response budget. If analysis
reports that the model reached the response token limit, increase the relevant
limit and, if needed, the request timeout. Your server's context and model limits
still apply. **Restore default generation settings** resets these fields;
save to apply the defaults.
LLM and backup destination edits show an unsaved
status until saved. The auto-lock timer is labeled **Saves automatically** and applies
when selected.

Examples: LM Studio `http://127.0.0.1:1234/v1/`, Ollama
`http://127.0.0.1:11434/v1/`. Use a literal loopback or private LAN IP:
`127.0.0.1`, `::1`, `10.x.x.x`, `172.16.x.x` through `172.31.x.x`, or
`192.168.x.x`. Hostnames (including `localhost`), public addresses, other IPv6
addresses, redirects, and proxies are not supported.

**Privacy:** analysis sends decrypted, metadata-free previews and relevant catalog
text to that server. A private LAN endpoint is still another machine: trust its
operator and use HTTPS when available. The gallery itself remains loopback-only.

Choose **AI analysis** in the sidebar to open its right-side drawer.
In the drawer:

- **Play** reads the current gallery and analyzes media without saved analysis,
  vision descriptions, or pending vision suggestions. Whole-library runs do not
  create a saved queue. Start again after stopping to pick up what remains.
- **Analyze selected** analyzes up to 24 selected media items.
- The eye-dashed badge opens a pending suggestion in the full-screen viewer.
  **Approve & save** replaces vision notes and merges tags. **Dismiss** discards the encrypted draft.
- **Accept all** applies all pending vision suggestions, including drafts outside the
  current page. Failed or stale suggestions remain pending; other suggestions continue.
  **Discard all** removes pending vision suggestions without changing saved analysis,
  tag-only suggestions, or unfinished queue items.
- Set **Auto-accept new vision results** independently for each endpoint in
  **LLM endpoints**. New endpoints default off. The first endpoint inherits the
  prior gallery preference when upgrading. Full results are saved as drafts
  before automatic acceptance, so a failed acceptance retains a draft.
  Existing drafts and tag-only suggestions still require a decision.
- Completed suggestions are checkpointed in the encrypted catalog after each result.
  Locking cancels all active requests and clears the UI; completed drafts survive
  lock/unlock, page reloads, and application restarts.
- Explicitly selected media use a saved queue. **Resume selected media** retries
  unfinished and failed selection items with the current LLM settings.
  **Discard selected queue** keeps completed drafts. Whole-library runs simply
  use **Play** again; completed results are skipped and failures remain eligible.
- **Stop** waits for active requests to finish and starts no further images.
  Request timeouts still apply. An unreachable endpoint or one that rejects
  authorization stops taking work for that run. Healthy endpoints can pick
  up its image. Per-item failures are reported.

Analysis runs only when requested and does not change rating, review state,
deletion marks, or media files. Auto-accept saves successful vision notes, tags,
and structured analysis immediately when enabled. The details dialog's **Analyze locally** action
uses the same encrypted draft and approval workflow. Drafts are separate from saved
vision notes; creating a draft does not mark the image as analyzed.
Choose **Vision analysis → Analysis status → Awaiting approval** in the gallery
filters to show media with completed analysis drafts, including new drafts for
previously analyzed media. Approving or dismissing a draft removes it from this
view. Other filters still apply.

The navigation job indicator remains visible across workflows. While an LLM job
runs, browsing/review remain available, but file operations and gallery
configuration changes are blocked. Stop and wait for it to finish first.

## Trash and permanent removal

The trash-can button sets a reversible deletion mark. In Trash, **Restore** clears
that mark and returns the item to the gallery.

To delete permanently, select marked cards and choose **Delete Forever**, or
choose **Remove this media item** in a marked item's File details. Review the
selection and choose **Delete Forever** in the confirmation dialog.

Permanent removal deletes the gallery records and thumbnails and queues deletion
of the encrypted media files. Original source files and backups are kept. Bulk
removal reports individual failures and continues. Background file deletion may
finish later, and canceling the queue can leave encrypted files on disk. Removal
bypasses the Recycle Bin and is not secure erasure.

## Settings, storage, and backups

### Overview and background work

**Settings > Overview** shows cached database/file sizes and counts, the last
measurement time, and duplicate-scan information. Select **Refresh** to measure;
changes can mark cached totals **Stale data**. Missing files are reported and
excluded from totals. **Rebuild file index** detects media-folder changes made
outside the application.

The sidebar shows background file work with **Pause**, **Resume**, **Retry
failed**, and **Cancel**. Closing or pausing does not discard the queue. Cancel
discards queued work and leaves affected files on disk. Locking can leave active
file work running; checkout is released after operations drain.

### Manage gallery

Under **Settings > Manage gallery**:

- Select **Rename** next to the gallery name and catalog location to change the
  display name.
- **Relocate catalog only** moves the database/header to a new/empty local
  directory, preserving existing encrypted media paths and the future-import
  location. Sign in at the new catalog location afterward.
- A whole-gallery move consolidates catalogued media into a new/empty local
  directory. Restore also consolidates media. Both reset the future-import
  location and require signing in afterward.
- Select **Permanently delete gallery** and type **PURGE** in the confirmation
  dialog. This permanently removes gallery data and catalogued encrypted media.
  Original sources, backups, and unrelated files are kept.

Use these workflows rather than moving a database manually: stored media paths
are absolute. A copied database can still reference the original gallery's files.
Use a complete separate backup for testing.

### Back up

**Settings > Backups** supports a local/SMB destination or an existing Azure Blob
container. SMB uses the application's Windows account; Azure uses a saved,
encrypted Storage Account connection string. Use a dedicated account.

- A **full backup** contains the header, consistent catalog snapshot, thumbnails,
  and all catalogued encrypted media, including media outside the catalog folder.
- An **incremental backup** contains a fresh catalog/header snapshot and only new
  or changed encrypted media. If nothing changed, no archive is created.
- Keep the full archive, every required increment, and their `.manifest`
  companions together. A new full backup starts a separate chain.

Backups are manual, are not automatically pruned, and cannot be placed inside the
gallery. Move/restore resets backup-chain tracking; create a new full backup
before another incremental.

### Restore a backup

Use **Switch gallery > Restore** with a local/SMB backup folder or an Azure
container SAS URL with read/list permissions. **Cloud options** contains the optional
**Backup prefix** (for example, `nightly/gallery`); leave it empty for container-root
backups. Select **Find backups**, then choose a full archive or the last desired
incremental. Changing the source clears previous results and credentials.

After selecting an archive, **New gallery** and **Unlock backup** appear. Leave
the gallery name blank to keep its original name. **Storage options** lets you
choose a new/empty local SSD folder; leaving it blank uses the displayed default.
Enter the backup’s passphrase or select **Use recovery words**, then restore.

Every archive back to the full backup is required. Companion manifests are not
required for restoration because the archives include them. Restore verifies
content before publication, rewrites media paths, and does not overwrite the
existing gallery or backups. Sign in normally afterward.

## Privacy and recovery

- **Interrupted creation:** retrying creation in the same folder rolls back a
  partially published catalog only when its durable creation receipt and staged
  header identify it. Existing unrelated or changed files are preserved; an
  ownership conflict is reported instead of deleting them.
- **Encryption at rest (default SQLite adapter):** media, catalog record/thumbnail blobs, settings, and
  saved credentials are encrypted with authenticated AES-256-GCM. The header
  stores wrapped keys, not the passphrase or plaintext master key. SQLite and
  the filesystem still reveal information such as opaque IDs, sizes, timestamps,
  and encrypted-file locations. Gallery names and the last-used catalog location
  are not secret.
- **Experimental Turso adapter:** database contents, including typed catalog
  values and indexes, use native encrypted pages. See the adapter section above
  for its format, privacy boundaries, and evaluation limits.
- **Recovery:** the 32 words are application-specific, not a BIP39 wallet seed.
  Use them to unlock, then change the passphrase in **Gallery security**. They
  remain valid and cannot be displayed again. There is no password reset or
  bypass. Losing both credentials, or losing/damaging the header without a
  backup, can make content unrecoverable.
- **Backups:** passphrase changes affect the current header, not older backups.
  Old backups can still use their old passphrase.
- **Locking:** configure inactivity locking under **Gallery security** (default
  15 minutes). Use **Panic** in the sidebar or press Ctrl+Shift+L, Alt+Shift+L,
  or Shift+Escape.
  Lock clears the active viewing session and decrypted media URLs. In-flight
  operations can retain keys until they finish; checkout releases afterward.
  Locking is not a guarantee that all operating-system/browser memory is erased.
- **Plaintext exposure:** viewing/analysis uses server, browser, and model-server
  memory. Malware, extensions, screenshots, swap, and process dumps are outside
  the at-rest guarantee. Originals remain plaintext unless separately deleted.
  Video import briefly writes `%TEMP%\gallery-<guid>.mp4` and deletes it afterward,
  without secure erasure.
- **Exports:** download icons create plaintext copies. Export cleaning preserves
  standard metadata, including
  supported EXIF/XMP and ComfyUI information; it is not metadata anonymization.
  It does not re-encode pixels or transcode videos. Protect exported files and
  workflows accordingly.
- **Deletion:** source deletion, permanent removal, and purge are not secure
  shredding. They do not remove backups, snapshots, synced copies, or old SSD
  flash pages. Use full-volume encryption before writing sensitive plaintext.
- **Network:** keep the gallery loopback-only. Only the optional configured
  model endpoint and storage/backup services should involve another machine.

## Developer notes

There are three production projects: `Gallery.Web` references `Gallery.Core`,
which references `Gallery.Migrations`.
Core currently contains models, domain rules, application services, SQLite,
encryption, filesystem/media processing, and external gateways. Web contains
Blazor components, host/request policies, and dependency-injection composition.
UI components use Core models directly. Test projects are under `src/tests`.

`WorkspacePage` handles routes and `Home` owns access and lock/unlock lifetime.
Within the unlocked workspace, `WorkspaceCatalog` owns record snapshots, catalog
metadata, and cancellable background loading. `GalleryBrowser` and its
`GalleryBrowserState` own the grid, filters, selection, pagination, thumbnails,
and tools; the state survives workflow switches and is disposed on lock.
`SettingsWorkspace` owns settings loading and drafts and exposes save/discard
and dirty/busy status to the workspace navigation guard. Catalog refreshes do
not reload feature settings or overwrite settings drafts.
`MediaPresentationHost` and its state own details/fullscreen sessions, preview
handoff, and video URL cleanup. `RemovalWorkflow` owns removal planning,
confirmation, and per-item results. `MediaCurationCommands` returns committed
records and reloads the catalog after partial bulk failures without replaying
edits. Notes, settings, and ingestion expose draft actions to a shared
`UnsavedChangesGuard`, which owns the confirmation dialog and pending navigation.

`Gallery.Migrations` owns schema definitions and DbUp upgrade execution for both
catalog adapters. The adapters open/configure their connections, then invoke the
matching migration runner. Script selection and journals are isolated by provider;
opening one format never executes the other format's migrations.

`GalleryDatabase.Upgrade` runs the SQLite scripts in `Gallery.Migrations.Scripts`
and records their existing names in `SchemaVersions`. The idempotent baseline
also supports pre-DbUp catalogs, including catalogs without the image fingerprint
column. All pending migrations and journal entries commit in one immediate SQLite
transaction; failures roll back the entire upgrade and independent connections
wait before reading the journal.

`TursoGalleryDatabase.Upgrade` uses the already-open encrypted Turso connection
and records scripts from `Gallery.Migrations.Turso.Scripts` in
`turso_schema_versions`. The baseline DDL is embedded from
`Gallery.Migrations/Turso/Schema/M0001_Catalog.sql`; the baseline code migration
creates a fresh catalog or adopts an existing version-1 catalog without replaying
its DDL. Later changes belong in `Gallery.Migrations/Turso/Scripts` using ordered
`M0002_Description.sql` names or public parameterless `IScript` classes. Separate statements
with a standalone `-- next` line: the native driver prepares one statement per
command, and trigger bodies must remain intact. Code scripts must use their
supplied command factory and include SQL prefixes in parameter names.

Turso schema changes and journal writes share one transaction. New catalog
creation must be explicitly allowed; an uninitialized/foreign schema or unknown
`catalog_format` version is rejected. The format marker describes the storage
contract, while the DbUp journal tracks individual schema changes. SQLite-to-Turso
conversion remains a separate, explicit operation and is not implemented here.

Backup fingerprints validate Turso archives in their original schema before
upgrading them. Journal metadata is excluded from logical fingerprints so
adopting existing version-1 catalogs preserves their backup fingerprints.

Add new SQLite SQL migrations to `src\Gallery.Migrations\Scripts` using the next
zero-padded name, such as `M0003_Description.sql`. They are embedded automatically.
For conditional changes SQLite cannot express in SQL, add a public parameterless
`IScript` class in `Gallery.Migrations.Scripts` with the same naming scheme.
Use its supplied command factory so reads and writes participate in the upgrade
transaction. SQL and code scripts run together in name order. Never rename or
edit an applied migration; add a new one instead. Scripts must not manage their
own transactions or change journal mode.

Run `dotnet test src\Gallery.slnx` from the repository root after adding a migration.

`GalleryServiceRegistration` captures runtime settings once at the host
composition boundary. `Gallery:StateDirectory` selects the last-opened-gallery
history directory. Tool search paths retain their order:
configured `PATH` (or process `PATH` when absent), followed by user and machine
`PATH` on Windows. The snapshot keeps raw tool paths. `GalleryScope.Create` normalizes them
once when constructing each scope. Restart the host to apply
runtime-setting changes.

Web components inject feature contracts such as `IGalleryCatalog`, `IGalleryMedia`,
and `IGalleryVault`. The host resolves each contract from the same scoped
`GalleryScope`, which owns the vault session and checkout, the drive queue, and
the HTTP client. Standalone tools can create and dispose a `GalleryScope`
directly.

### Source organization

Core feature code lives in `Gallery.Core/Features`. Web uses the same feature
names under `Gallery.Web/Components/Features`. Put Core contracts, workflows,
rules, and feature DTOs together. Keep Razor components, their partial classes,
and feature state together on the Web side.

The feature folders are Backups, Browsing, Collections, Curation, Duplicates,
Ingestion, Media, Settings, Storage, Tags, Vaults, and Vision. Restore belongs
to Backups, removal and moves belong to Media, and the drive queue belongs to
Storage. The Settings UI hosts tabs whose content is owned by the corresponding
feature.

Core `Composition` owns gallery setup. `Infrastructure/Persistence` owns the catalog port
and both database adapters. Web `Components/Workspace` coordinates features,
`Components/Pages` owns routes, and `Components/Shared` holds reusable controls.
Internal namespaces follow their folders. Public Core types retain their
published namespaces when they move.

Browsing projections require immutable media and index collections. Invalid
saved-view names throw `InvalidSavedViewNameException` before vault access,
with the normalized name and permitted length range in diagnostic context.
The workbench preserves the existing caller-facing validation message.

The UI uses ShadCn.Blazor, Lucide, and Tailwind. Select controls must use either
ShadCn `Select` for browser-native fixed choices or `AdvancedSelect` for an
in-page dropdown, searchable choices, creation, or multiple choices. The gallery
switcher uses `AdvancedSelect` with creation and clearing disabled. Do not add raw HTML `<select>` controls. Generated CSS is checked in, so
Node is not needed just to run the app. After changing Razor utility classes,
run from `src/Gallery.Web`:

```powershell
npm ci
npm run build:css
```

`npm run watch:css` supports active styling work. Theme and gallery-specific
rules live in `wwwroot/app.css`.

`AdvancedSelect` keeps one chevron image mounted and rotates it with CSS when
open, avoiding repeat icon downloads under the app's `no-store` cache policy.

ImageSharp 4 requires a valid Six Labors license for Release builds. Obtain a
license from [Six Labors](https://sixlabors.com/pricing/) and place it in
`sixlabors.lic` at the repository root, or pass
`-p:SixLaborsLicenseFile=<absolute-path>`. The Core project uses that path for
Debug and Release. The root license file is not excluded by `.gitignore`;
do not commit private license material.

The JavaScript tests use Node.js 24.15+ LTS (or 22.22.2+ LTS) for their test-only DOM dependency.

```powershell
dotnet run --project .\src\Gallery.Web\Gallery.Web.csproj --configuration Release
dotnet test .\src\Gallery.slnx
npm ci --prefix .\src\tests
node --test .\src\tests\viewer-drag.test.cjs .\src\tests\viewer-keys.test.cjs
```

## Experimental structured vision analysis

See [the structured vision guide](../../docs/features/structured-vision-analysis.md) for the commented TypeScript prompt, independent tag controls, review workflow, and entity-bound filters. The existing description/tags format remains the default until explicitly changed in settings.

### Gallery entry and remembered galleries

The welcome screen’s **Gallery switcher** lists galleries created, opened, or
restored on this host. Selecting one returns to its locked sign-in form and clears
the credential input. Gallery locations persist in `galleries.json` under
`Gallery:StateDirectory`, alongside the compatible `last-vault.json` selection.
Existing single-gallery history is included automatically. Locations are unique;
names are read from the current headers so renames appear without duplicate
entries. Missing or unreadable galleries are omitted; use **Switch gallery > Open**
to select a relocated or reconnected folder. Gallery paths and names are not secret;
credentials are never saved in this list.

**Create** keeps the **Gallery folder** and optional separate **Media folder** under
**Storage options**. The gallery-folder field starts empty and displays its default
location as a placeholder; leaving it blank uses that location. Enable **Split catalog
and media folder** to reveal the media-folder field. Disabling it clears the alternate
media location. The name field starts empty with “Personal Gallery” as a placeholder.
The default storage location is a new local catalog directory identified by a GUID;
subsequent creations receive a fresh default directory.

### Filter drawer and quick filters

The drawer header contains Close, **Reset filters**, and **Save quick filter**.
Active criteria appear as removable chips below the header; the chip section is
hidden when filters match their defaults. Each tag has its own chip. Removing one
criterion preserves the others and updates its corresponding input.

**Save quick filter** names a snapshot of the current criteria (1–80 characters).
Saving with an existing name replaces that quick filter, as indicated in the dialog.
Quick filters are stored in the gallery’s encrypted saved-view settings and can be
reapplied through the **Quick filters** picker in the drawer. Reset clears the
current criteria without deleting saved quick filters.

### Sidebar navigation

The main sidebar is ordered as Gallery, Change view, Filters, Organize, Review,
and AI analysis; Collections, Tags, and Duplicates; Import media and Trash.
Horizontal separators divide these groups. Settings stays anchored above Panic
lock at the bottom. Unorganized remains available within collection navigation.
Filters and AI analysis open their respective drawers.
