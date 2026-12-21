<img src="assets/logo.png" alt="First Added logo: a calendar marked 1 with a play badge" width="160" height="160">

# First Added for Jellyfin

Preserve the original date a movie or episode entered your library when a quality upgrade replaces its file. A genuinely new title keeps its current date. No Sonarr or Radarr connection or credentials are needed for ordinary date preservation.

This is a community fork of [First Added by idontwantfame](https://github.com/idontwantfame/jellyfin-plugin-first-added), combining upstream PRs [#1](https://github.com/idontwantfame/jellyfin-plugin-first-added/pull/1), [#2](https://github.com/idontwantfame/jellyfin-plugin-first-added/pull/2) and [#3](https://github.com/idontwantfame/jellyfin-plugin-first-added/pull/3). It retains the original plugin GUID and license.

Version **0.1.1.3**, targeting **Jellyfin 12 / .NET 10**. Built against Jellyfin 12.0.0 APIs. Automated tests cover matching, ranges, Preview, manual edits, locks, durable journals, rollback and events. An isolated Jellyfin 12.4.0 test verified upgrading from 0.1.1.0 with the existing ledger and settings, distinct shared-IMDb episodes, exact combined ranges, repository writes and rollback.

Install published fork releases from [Releases](https://github.com/elmakus/jellyfin-plugin-first-added/releases) or add the catalogue URL `https://raw.githubusercontent.com/elmakus/jellyfin-plugin-first-added/main/manifest.json` in Dashboard → Plugins → Repositories. Back up the ledger and settings before replacing the installed plugin. Do not initialize again just to upgrade.

## Setup

1. Build a package using the commands below. Extract its DLL into a dedicated folder beneath Jellyfin's plugin directory and restart Jellyfin.
2. Open Dashboard → Plugins → First Added. Leave preservation disabled initially.
3. Select libraries and item types, then save settings.
4. Initialize selected libraries. This records their **current Jellyfin dates** without changing media metadata.
5. Enable preservation and save. Preview shows the current comparison for the saved libraries and item types, including skipped items with their reason; Preserve dates now runs a reconciliation immediately.

Library events handle subsequent imports and updates. An hourly scheduled task catches missed updates. Newly selected libraries or item types require initialization. Settings changes take effect after saving; action buttons use the saved selection.

## Matching and dates

Movies use TMDb, TVDb or IMDb IDs. Single episodes use their own provider IDs and/or their series provider IDs plus season and episode numbers, including season zero specials. Combined multi-episode files use a series provider identity plus the season and start/end range: they preserve a date only when that exact range returns. Their first-episode provider IDs are not reused as single-episode aliases, and changed ranges, splits and merges stay unmatched unless that exact identity was already recorded. Episode IMDb IDs can be shared by different segments, so they are weak aliases: stronger episode or numbering keys decide. An episode with only a raw IMDb ID is skipped unless an existing observation or pending recovery journal establishes its identity. Even a unique raw alias cannot distinguish segments. This means a replacement with a new Jellyfin item ID needs stronger metadata before dates can be restored. Existing observed records and recoverable pending writes are preserved; an observed raw-only record can learn strong aliases when they do not conflict. Matching works across changes to filenames, paths and Jellyfin item IDs. Conflicting provider IDs, reidentified items, virtual items, unidentified titles and combined episodes without a reliable series identity or valid range are skipped conservatively.

Preview reports skipped items in the saved library and item-type selection with the reason, such as a missing path, missing or invalid episode numbering, an invalid episode range, a combined range without a series identity, missing provider identity, an insufficient episode IMDb identity or a conflicting identity. Virtual placeholders are excluded by the item query and are not enumerated.

The ledger groups the same identity across selected libraries and versions. Initializing multiple existing versions of a confirmed identity records their earliest current date. Later initialization preserves existing recorded baselines. Records survive deletions, so reacquiring a title with a confirmed identity still uses its recorded date unless an explicitly confirmed whole-entry deletion qualifies for the optional Arr workflow below. Different cuts sharing the same provider identity share a baseline.

Live manual edits to Date added become the baseline by default. Other metadata edits that leave the date unchanged do not change the baseline. Disable that setting to enforce stored dates instead. Locked movies and episodes keep their dates. Offline edits made while the plugin is stopped cannot be distinguished from refreshes.

First Added updates movie and episode `DateCreated` through Jellyfin's repository API. After an episode correction it recalculates the series’ `DateLastMediaAdded` from the newest non-virtual child file, including for locked series. Reconciliation checks previously corrected episodes again in case a later series refresh overwrote that date. Titles, watched state, source files and filesystem timestamps are untouched. Jellyfin's standard latest-items query sorts movies/episodes by this field before grouping them ([Jellyfin source](https://github.com/jellyfin/jellyfin/blob/master/Emby.Server.Implementations/Library/UserViewManager.cs)). Clients using other sort fields or caching may behave differently; event-based repair can briefly expose a replacement before it is processed. Series/season creation dates are not rewritten.

**Already lost dates cannot be inferred from a replacement file.** Initialize before future upgrades; this version does not import historic Sonarr/Radarr acquisition dates.

## Optional Arr whole-entry deletion workflow

Without an Arr notification, date preservation is unchanged. A dedicated HTTP Basic authenticated POST to `/FirstAdded/ArrDelete` accepts the native Radarr `MovieDelete` or Sonarr `SeriesDelete` JSON webhook with `deletedFiles: true`, a positive Arr entry ID, a matching movie TMDb ID or series TVDb ID, and a title folder directly under a selected library root. Other supplied provider IDs must not conflict. Secondary-only records continue to use ordinary date preservation. `Test` and unrelated events make no changes. Configure a random 32-byte token encoded as 64 hexadecimal characters. Store only its SHA-256 hex digest (of the 64-character token string) in the administrator-managed plugin configuration field `ArrWebhookTokenHash`. The callback is disabled when the hash is empty. In the Arr Webhook, set Username to `first-added` and Password to the token, not a Jellyfin API key. Use HTTPS or a trusted isolated local network; Basic credentials are not encrypted by HTTP itself. The credential is accepted only on the callback; administrative endpoints still require Jellyfin elevation. Clear the hash to revoke the credential. Never log or publish the token. Configure only whole-entry deletion notifications, not upgrade/file-delete notifications.

The notification records intent, not proof that files have been deleted. The plugin waits until the affected title folders are absent, all known copies across selected libraries have been explicitly accounted for and none remain indexed, and all selected library roots are readable and nonempty. A whole movie/series removal event or hourly reconciliation confirms absence. The request itself is accepted only while all selected library roots are readable and nonempty. An unconfirmed request expires two hours after receipt, independently of the two-hour reacquisition grace that starts at confirmed absence. This intentionally preserves old dates if removal cannot be verified in time. Repeated or older Arr entry IDs for a folder cannot re-arm a previous request, even after expiry or cancellation: whole-entry deletion events refer to an already deleted Arr database entry. If metadata, folders, storage or identity are ambiguous, the original date is kept. This includes a returning title while another selected library root is unavailable; recovery does not retroactively reset that date. The first two hours from confirmed absence preserve the old date; after that, a returning item with a new native Jellyfin date can establish a new acquisition. This uses the observed disappearance time, not an unverified webhook timestamp. It cannot recover an absence never observed by Jellyfin. A locked returning copy cancels the marker without changing its metadata; an earlier indexed copy or reused old date preserves the recorded date conservatively. Unknown or direct filesystem removals do not start this timer.

Episodes and exact combined ranges have independent records even when an entire series is removed. Older journals are retained but no longer apply to a new acquisition; pending writes or rollback block the reset. Initialization and global rollback cancel outstanding deletion intents. This is intended for local libraries using individual title folders and stable Arr entry IDs; an unavailable or empty library root blocks confirmation. No file deletion or additional Arr API access is performed by the plugin.

## Recovery and storage

The private `first-added` folder under Jellyfin's data directory contains `ledger.json` and a previous-state backup. It stores provider identities, Jellyfin item IDs, timestamps, initialized scopes and a recovery journal; no external credentials. Ordinary preservation stores no titles or paths. When the optional Arr deletion workflow is used, affected title-folder paths (which may contain media names) and Arr entry IDs are retained for confirmation and duplicate detection. Include this folder in your server backups. Runtime state is never part of a release archive.

Each metadata change is journaled and flushed to disk before writing to Jellyfin. Failed writes remain retryable after restart. Preview labels outstanding writes as Write pending. A missing primary ledger with a previous backup is treated as invalid state. Invalid state fails closed; inspect the server log, stop Jellyfin and restore a known-good ledger backup before restarting. The previous-state file is a convenience, not a substitute for independent backups.

Rollback revokes **all** initialized scopes before restoring dates still owned by the plugin. It skips locks, changed identities and later manual edits, and retains incomplete journal entries for retry. It only restores items still present under their recorded Jellyfin IDs. Repeated preservation writes retain the first pre-preservation date for that item, until a manual override or rollback ends that journal. Preservation stays inactive until you explicitly initialize scopes again, even if Enable preservation remains checked. Reinitializing retains stored baselines; it is not a history reset. Stop Jellyfin and back up the ledger before manually removing the plugin's state to start over.

Downgrading to a build that predates shared episode IMDb aliases is not supported in place: the older ledger validator requires every identity key to be unique, so it rejects a ledger where two records share an `episode:imdb=` alias and fails closed without writing dates. Run Rollback first to restore dates and revoke scopes, then restore a ledger backup taken before the upgrade. Rollback preserves records and aliases, so it cannot make that ledger readable by an older build by itself.

All plugin HTTP endpoints require an elevated Jellyfin administrator. No direct database edits, NFO writes or remote lookups are used.

## Build and test

Prerequisite: .NET 10 SDK. No additional testing framework is required.

```sh
dotnet build Jellyfin.Plugin.FirstAdded.Tests -c Release --warnaserror
dotnet run --project Jellyfin.Plugin.FirstAdded.Tests -c Release --no-build
python3 -m unittest discover -s tests
python3 scripts/package.py --repository elmakus/jellyfin-plugin-first-added
```

The ZIP, SHA-256/MD5 checksums, release metadata and catalogue entry are written to `dist/`. Only the plugin DLL and license are included in the ZIP; debug symbols and machine-specific build outputs are excluded. Source paths are mapped to a neutral path when compiling. The build workflow runs safety tests and uploads the package as an artifact. Pushing a four-part version tag such as `v0.1.1.0` runs the release workflow, which repeats those checks and publishes the ZIP, checksums and catalogue metadata to GitHub Releases using the annotated tag as release notes.

For a fork, pass `--repository owner/repository` when packaging. Publish the ZIP and checksums under the matching four-part version tag, then copy `dist/manifest.json` into the repository root only after the download exists and its checksum has been verified. Do not replace the assets of an existing version with different bytes.

## License

MIT; see [LICENSE](LICENSE). This is an independent plugin, not an official Jellyfin component.
