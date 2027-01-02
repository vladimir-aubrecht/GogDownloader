# GOG API — verified reference

GOG has no public API documentation. This document is a **cache of verified facts** so the
endpoints do not have to be looked up again. Verified 2026-07-09 against [heroic-gogdl][gogdl]
(commit `4928e46` on `main`), the downloader that powers Heroic Games Launcher.

Refresh: `scripts/refresh-gog-api-ref.sh` (clones the sources and prints the current endpoints).

[gogdl]: https://github.com/Heroic-Games-Launcher/heroic-gogdl

## Hosts

| Constant | Value |
|---|---|
| `GOG_AUTH` | `https://auth.gog.com` |
| `GOG_EMBED` | `https://embed.gog.com` |
| `GOG_API` | `https://api.gog.com` |
| `GOG_CONTENT_SYSTEM` | `https://content-system.gog.com` |
| `GOG_CDN` | `https://gog-cdn-fastly.gog.com` |
| `GOG_CLOUDSTORAGE` | `https://cloudstorage.gog.com` |

> Careful: the CDN host is `gog-cdn-fastly.gog.com`, **not** `cdn.gog.com`.

## Authentication (OAuth2)

Public credentials of the Galaxy client (they live in gogdl's open source):

- `client_id` = `46899977096215655`
- `client_secret` = `9d85c43b1482497dbbce61f6e4aa173a433796eeae2ca8c5f6129f2dc4de46d9`
- `redirect_uri` = `https://embed.gog.com/on_login_success?origin=client`

Exchanging a code for a token:

```
GET {GOG_AUTH}/token?client_id=…&client_secret=…&grant_type=authorization_code
    &redirect_uri=…&code={code}
```

Refreshing a token:

```
GET {GOG_AUTH}/token?client_id=…&client_secret=…&grant_type=refresh_token
    &refresh_token={refresh_token}
```

The access token is short-lived (roughly an hour), the refresh token is long-lived.

## Library and metadata

| Purpose | Endpoint |
|---|---|
| List of owned `gameId`s | `GET {GOG_EMBED}/user/data/games` |
| Game details + offline installers | `GET {GOG_EMBED}/account/gameDetails/{id}.json` |
| Product data | `GET {GOG_API}/products/{id}` (`?expand=…`) |
| Games a pack contains | `GET {GOG_API}/v2/games/{id}?locale=en` → `_links.includesGames[].href` |

`/user/data/games` returns `{"owned":[productId,...]}` without titles. The list includes
owned DLC and pack products, so its size is not a playable-game count. The client requires
the `owned` array and unique positive IDs; an explicitly empty array is valid, but missing,
null or malformed ownership data must fail rather than look like an empty account.
`GogClient.GetOwnedGameIdsAsync` and `library compare --source gog` read this list without
loading content or writing library snapshots. Comparison uses saved names and retains all
saved sync failures; ownership alone does not prove build or installer access.

### Packs are containers, not games

`GET {GOG_API}/products/{id}` returns `game_type: "pack"` (and `is_installable: false`) for a
compilation sold as its own product. Verified 2026-07-27 on Prehistorik 1+2 (`1430913339`),
Quake (`1440166133`) and Heroes of Might and Magic 5: Bundle (`1207659022`):

- A pack **never has a build**: `/os/windows/builds?generation=2` and `generation=1` both answer
  `total_count: 0`. Galaxy installs the games it contains, which the account owns as separate
  products — `1430912792` + `1430913246` for Prehistorik, `1435828198` + `1739637082` for Quake.
- A pack still lists offline installers in `downloads.installers`, but its own
  `downlink/installer/…` may refuse them: Prehistorik 1+2 answers **403**, Quake **404**, while
  HoMM5: Bundle serves its four parts fine. So the installers cannot be relied on either.
- Only the **v2** endpoint knows the contents. `_links.includesGames[]` holds URLs, so the ids
  have to be taken from the last path segment (`…/v2/games/1435828198?locale=en-US`). v1
  `expand=expanded_dlcs` does not list them, and the catalog only surfaces the pack itself.

## Launch metadata

Every Galaxy depot ships a `goggame-{id}.info` file (JSON) that says how to start the game.
On Windows it sits at the install root; on macOS under `Contents/Resources/`. It is a normal
depot file, so it is already inside a downloaded backup — no extra request.

It carries `playTasks[]`. The launcher is the one with `isPrimary: true` (gogdl takes the first
such). A play task has:

| Field | Meaning |
|---|---|
| `path` | executable, relative to the install root (or to `game/` if not found there) |
| `arguments` | optional command-line arguments |
| `workingDir` | optional directory to run from, relative to the root |
| `category` | `game`, `launcher`, `tool`… |
| `isPrimary` | the one to launch by default |

Linux installers instead ship a ready `start.sh` at `data/noarch/start.sh`, which lands at the
archive root once the `data/noarch/` prefix is stripped.

## Content system (Galaxy depots) — Path A

Builds for a platform. `build_platform` is one of `windows`, `osx`, `linux`:

```
GET {GOG_CONTENT_SYSTEM}/products/{gameId}/os/{build_platform}/builds?&generation={1|2}
```

> This endpoint was originally documented here without the `/os/{platform}/` segment —
> **that was wrong.**

The response has `items[]`; each entry carries `branch` and `repository_manifest` (a direct
URL). When `items` is empty the game has no content system support, so the depot path is
impossible.

Build discovery tries generation 2, then generation 1 only for an empty public build list
or HTTP 404. Other HTTP errors (including 401/403, 429 and 5xx) must propagate after the HTTP
handler's retries; they do not prove the game has no depot. Sync records a persistent failure
instead of silently reclassifying the game as installer-only.

Manifests are **zlib-compressed JSON** (`zlib.decompress(data, 15)`).

### galaxy_path

A manifest hash maps onto a CDN path by inserting two directory levels:
`abcdef…` becomes `ab/cd/abcdef…` (unless the hash already contains a slash).

| Purpose | URL |
|---|---|
| Depot manifest (v2) | `{GOG_CDN}/content-system/v2/meta/{galaxy_path(manifest)}` |
| Patch manifest (v2) | `{GOG_CDN}/content-system/v2/patches/meta/{galaxy_path(manifest)}` |
| Depot manifest (v1) | `{GOG_CDN}/content-system/v1/manifests/{gameId}/{platform}/{timestamp}/{manifest}` |

Generation 1 is the older format — its manifest is **uncompressed JSON** and the path contains
a `timestamp` from the product data. A non-trivial difference from v2; expect both.

### Schema of v1 manifests

The repository manifest is `build.link` (zlib, sometimes plain). Everything hangs off `product`:

| Field | Meaning |
|---|---|
| `product.rootGameID` | id of the base game |
| `product.timestamp` | part of every v1 URL below |
| `product.installDirectory` | install directory name (unused here) |
| `product.depots[]` | see below |

A v1 depot has `manifest` (hash), `gameIDs[]`, `languages[]` and `size` (**a string**). A depot
carrying a `redist` key is a redistributable, not game content, and is skipped. Language-neutral
depots are tagged `Neutral`, **not** `*`. There is no `compressedSize`, so v1 downloads can only
be sized by their unpacked size.

```
depot manifest (v1):  {GOG_CDN}/content-system/v1/manifests/{gameID}/{platform}/{timestamp}/{manifest}
```

Plain JSON, with `depot.files[]`. A record is a directory when it has `directory`; otherwise it
is a file with `path`, `size`, `offset`, `hash` (md5) and optional `support` / `executable`.
Files of size 0 are skipped.

### Fetching v1 files

There are no chunks. All of a depot's files live inside one blob, and each file is a byte range:

```
GET {GOG_CONTENT_SYSTEM}/products/{gameId}/secure_link?_version=2&type=depot&path=/{platform}/{timestamp}/
```

Append `/main.bin` to `parameters["path"]`, substitute as for v2, then request
`Range: bytes={offset}-{offset+size-1}`. The bytes are **not compressed**; verify them against
the file's `hash`.

### Schema of v2 manifests

The repository manifest (the URL in `build.repository_manifest`) after zlib decompression:

| Field | Meaning |
|---|---|
| `baseProductId` | id of the base game |
| `buildId` | needed by the patch endpoint |
| `installDirectory` | name of the install directory (**do not use it for our zip**) |
| `dependencies[]` | ids of redistributables |
| `products[]` | `productId` + `name` of the base game **and all its DLC** |
| `depots[]` | see below |

The DLC list therefore never has to be fetched separately: take `products[]` from the
manifest, drop `baseProductId`, and intersect the rest with the owned ids from
`{GOG_EMBED}/user/data/games`.

### DLC products must be backed up with their base game

Verified 2026-10-11 using the public Windows repository manifests:

| Base game | Base product id | Included DLC product id |
|---|---|---|
| Baldur's Gate 3 | `1456460669` | Digital Deluxe Edition content: `1157299235` |
| Factorio | `1238653230` | Space Age: `1831417704` |
| Titan Quest Anniversary Edition | `1196955511` | Atlantis: `1486258753` |

The BG3 Deluxe entry is bonus content classified as DLC by GOG, not a substitute for the base
game. The base Windows build `60063145568665078` lists 155,452,104,297 installed bytes and
136,617,252,392 compressed bytes for English, excluding bonus products. The downloader's
initial staging estimate for that base game alone is 292,069,356,689 bytes (about 272 GiB).
An empty base-game backup directory is not explained by the separate Deluxe product; the
original failure requires its download log or a confirmed free-space shortfall.

Space Age's own product reports `game_type: "dlc"` and offline installers, but no Windows
build in either depot generation. Its data is in the base Factorio repository. Treating every
owned product as a standalone game therefore sends this expansion through Inno Setup even
though the base game's depot already supplies it.

Reported standalone Windows backups of BG3 Digital Deluxe and Titan Quest Atlantis had
`installer-...` build ids and ZIP sizes of 435,278 and 418,808 bytes respectively. Neither
manifest recorded DLC or a launch executable. This establishes the installer path, not the
precise reason extraction omitted data; the original extraction output is unavailable. The
old `InstalledSize` was three times the installer size, merely a disk-space estimate, and
cannot be used as evidence that extraction succeeded.

Resolve known DLC products to the depot-backed base game for the requested platform, including
when a search selects only the expansion. Schema 8 records owned DLC for each platform;
older snapshots fall back to their shared list and must be refreshed for accurate routing.
Installer-only and Linux backups do not merge DLC and must not claim to cover it. A matching
build id alone is insufficient for a completed backup: the archive must still exist at its
recorded size and include the expected DLC and requested language.

A depot has `manifest` (hash), `productId`, `languages[]`, `osBitness`, `size` and
`compressedSize`. A depot belongs in the download when `productId` is the base game or an
owned DLC, **and** `languages` contains `*` or the target language.

### Overlapping base and DLC files

Verified 2026-10-19 against Factorio Windows build `60131509574317522` (2.1.22): the base
product `1238653230` and Space Age `1831417704` contain different bytes at
`bin/x64/factorio.exe` (49,352,656 vs 49,344,464 bytes) and `bin/x64/factorio.pdb`.
Keeping the first file silently retains the base executable while recording the DLC as installed.
Apply base depots first, then owned DLC in repository order, replacing colliding files. Preserve
the base path spelling, and reconcile resumed staging with the exact paths in the current plan:
an older DLC-first download may have left a different spelling on a case-sensitive disk.
Generation 1 follows the same base-before-DLC rule using `gameIDs`.

Size alone cannot validate a staged file against an overlay. A file without a whole-file hash
must be downloaded again, even when its chunks have hashes. Only verified files may be reused;
unplanned files and directories must not enter the ZIP.

Platform backups with `ContentRevision: 1` apply this rule and validate installer-cache identity.
Older DLC and Windows installer backups are refreshed once; ZIP CRC checks cannot detect content selected
from the wrong source. Installer caches bind the installer id, version, OS, language, size and
file list (part ids, sizes and API downlinks), not the temporary signed download URLs. Only fully
received parts are renamed out of `.tmp`; a new source or `--clean` invalidates cached parts.

> **Language tags are full codes**, `en-US` and `de-DE`, never `en` or `de`. Comparing the
> raw string a user typed matches only the `*` depots, and the game downloads as a near-empty
> archive — this is exactly what happened to Agony, which listed as 44 B. gogdl resolves the
> request first and then matches on the code, the English name, or a deprecated alias
> (`en` → `en-US`, `cz` → `cs-CZ`). Beware that `en` must **not** match `en-GB`. The table
> lives in `GogLanguage`, generated from gogdl's `languages.py`.

The depot manifest (`{GOG_CDN}/content-system/v2/meta/{galaxy_path(depot.manifest)}`, zlib
again) has `depot.items[]`, each with a `type`:

- `DepotFile` — `path`, `chunks[]`, optionally `md5`, `sha256`, `flags[]`
- `DepotDirectory` — just a `path`, a directory to create
- `DepotLink` — `path` + `target`, a symlink whose target is relative to the install root

`flags` may contain `support` (the file belongs in `gog-support`, not in the game) and
`executable`. Paths in `path` use `\` as the separator and must be translated on Linux.
Galaxy still ships those support files beside the game; `goggame-{id}.script` then copies
`{app}`-targeted `supportData`, creates `{app}` `savePath` directories, and may run `setIni`
on files already under `{app}`. Portable backups apply those `{app}` actions and leave
`{userdocs}` / AppData targets in `gog-support/`.

A chunk has `compressedMd5`, `md5`, `size` and `compressedSize`. A file's identity is `md5`,
or `chunks[0].md5` when that is missing (which only holds for single-chunk files).

### Secure links (signed URLs for chunks)

```
generation 2:  GET {GOG_CONTENT_SYSTEM}/products/{gameId}/secure_link?_version=2&generation=2&path=/
generation 1:  GET {GOG_CONTENT_SYSTEM}/products/{gameId}/secure_link?_version=2&type=depot&path=/
```

Returns an array of `urls`. A secure link is obtained **separately for every owned DLC
product**, not just for the base game. (Optionally `&root=/patches/store` for patches.)

Every element of `urls[]` has `url_format` and `parameters`. A chunk URL is assembled like
this — the order of the steps matters:

1. `parameters["path"] += "/" + galaxy_path(chunk.compressedMd5)`
2. replace every `{key}` in `url_format` with `parameters[key]`

The chunk body is **zlib-compressed**. Its MD5 is checked against `compressedMd5`, i.e. over
the *downloaded* bytes before inflating, not after.

A `401` **or `403`** on a chunk means the secure link expired; it is not a download failure.

> Do **not** send `Accept-Encoding` (i.e. keep automatic decompression off). The chunk body is
> already compressed and is inflated by hand. Asking for transport compression made the CDN gzip
> the already-compressed chunk and return a mismatched Content-Length, so specific files
> truncated identically every run ("response ended prematurely, N bytes expected").

### Dependencies / redistributables

| Purpose | Endpoint |
|---|---|
| Dependency repository | `GET {GOG_CONTENT_SYSTEM}/dependencies/repository?generation=2` |
| Store link | `GET {GOG_CONTENT_SYSTEM}/open_link?generation=2&_version=2&path=/dependencies/store/` |

## Linux — a separate path

**Galaxy depots do not exist for Linux.** For `platform == "linux"` gogdl bypasses the content
system entirely and takes the offline MojoSetup installers from `gameDetails` (filtering
`installer["os"] == "linux"` and selecting by `installer["language"]`; English installers tend
to be multilanguage).

The essential trick gogdl uses: a MojoSetup installer is a shell script with a ZIP payload, and
a ZIP keeps its central directory at the end. **HTTP Range requests** therefore make it
possible to read the central directory and download only the entries that are needed — **the
installer is never downloaded in full.** (Source: a comment in `gogdl/dl/managers/linux.py`:
"new zip method based on Range headers".)

That satisfies the requirement of never storing installers.

### Reading a MojoSetup installer

1. `api.gog.com/products/{id}?expand=downloads` → `downloads.installers[]`, filter `os == "linux"`.
   Pick the installer whose `language` matches; otherwise `en`, which is multilanguage.
2. `GET installer.files[0].downlink` (authenticated) returns `{"downlink": "<real signed URL>"}`.
3. The real URL answers HTTP Range. Every offset below is relative to the **start of the ZIP**,
   which is the first `PK\x03\x04` inside the first 2 MiB of the shell script. Find it once.
4. The total size comes from the `Content-Range` header of any ranged request.
5. Read the last 100 bytes, find `PK\x05\x06` (end of central directory). When its central
   directory offset is `0xFFFFFFFF`, find `PK\x06\x07` (zip64 locator) in the same 100 bytes and
   read the zip64 end of central directory it points at.
6. Read the central directory in one range. Each record may carry a zip64 extra field (`0x0001`)
   supplying the real sizes and local-header offset.

A record's **data offset** is not in the record. gogdl derives it as the *next* record's local
header offset minus this record's compressed size, and for the last record as the central
directory offset minus its compressed size. That avoids a range request per file.

Only entries under `data/noarch/` are game content; everything else is installer scaffolding.
Directory entries end with `/`. A symlink is an entry whose external attributes say so
(`S_ISLNK` of `ext_attrs >> 16`), and its *content* is the link target.

Entries are stored (method 0) or deflated (method 8), and carry a CRC-32 to verify against.

Game file bodies are streamed from HTTP into staging. Keep offsets, compressed lengths and
installed lengths as 64-bit values throughout; buffering a complete v1 file or Linux entry in a
`byte[]` imposes a 2 GiB limit and makes concurrent large files exhaust RAM. V1 streams verify
MD5 incrementally, and Linux streams verify uncompressed length and CRC-32 incrementally while
reporting compressed bytes. An empty stored entry needs no HTTP range.

Installer transfers use the same rate limiter as Galaxy depot transfers. This includes Linux
metadata ranges, streamed entry bodies and whole Windows installer parts; throttling remains
cancellable and accounts for downloaded (compressed) bytes rather than inflated content.

Symlink targets are resolved against the entire planned install tree before downloading.
Directory aliases expand recursively, including nested links; chained links are independent of
manifest order. Dangling links and cycles fail rather than silently creating incomplete backups.
The free-space estimate includes bytes duplicated by dereferencing links.

Installer identity uses `installer-{normalized-language}-{version}-{total-size}` from the selected
installer, not the first entry in the product's installer list. Snapshot selection and live
selection use the same language aliases and English fallback. If the live version differs from
the snapshot, the build identity, version name, staging state and archive name follow the live
installer. `diff` compares against the installer selected for the saved backup's requested language.

Curiosity: `linux.py` requests `os/windows/builds` even for a Linux game. I did not investigate
why — probably to determine the version or whether the title exists. Do not copy this blindly.

## What gogdl cannot do

Games with no content system (an empty `builds.items`) are **unsupported** by gogdl on
Windows/macOS — it errors out. So even the reference implementation gives up on the Inno Setup
installer path. For such titles we are on our own (innoextract / Wine).

`library stats` over the real library reports **24** such Windows/macOS titles out of 256 games.

## Archive correctness and permissions

Content revision 2 records the complete Linux ZIP64 inventory (including counts beyond 65,535)
and Unix rwx modes. Linux installer central-directory external attributes provide modes; GOG
v2 `flags` contains `executable`, and v1 file records use the `executable` boolean (confirmed
in the cached gogdl `objects/v1.py`). These flags map to 0755 for executable files and 0644
for ordinary files. Explicit installer modes are retained, including directory modes and
permissions of dereferenced targets. Staging-host permissions do not determine the archive's modes.
Older Linux/macOS backups need one rebuild. Content revision 3 materializes GOG Windows
support files and fixes Inno Setup extraction layout; older affected Windows backups rebuild
once even when the build id is unchanged.
