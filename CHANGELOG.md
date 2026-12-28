# Changelog

## 0.3.0.0

- Correct series recency, retry interrupted writes, respect manual date changes and restore upstream duplicate handling, optional Arr webhooks and the default hourly task.

## 0.1.1.3 (fork)

- Seed newly encountered duplicate identities from their oldest eligible copy during reconciliation.
- Optionally accept whole-entry Radarr and Sonarr deletion notifications using a dedicated scoped webhook credential.
- Preserve dates for returns within two hours of confirmed last-copy absence, and record a new acquisition after the grace period when storage and identity are unambiguous.
- Keep prior dates on unknown or late unconfirmed removals, and retain recovery journals.

## 0.1.1.2 (fork)

- Consume completed manual edit captures without losing concurrent edits or failed-save retries.
- Reject a missing primary ledger when a previous-state backup exists.
- Show pending repository writes in Preview.
- Clarify global rollback behavior for repeated writes.

## 0.1.1.1 (fork)

- Preserve exact combined episode ranges without inheriting dates across split or merged identities.
- Keep distinct episodes with shared IMDb aliases separate; skip unobserved IMDb-only episodes until stronger metadata is available.
- Explain skipped items and identity conflicts in Preview.
- Keep the original plugin GUID and existing ledger; back up the ledger before upgrading.

## 0.1.1.0

- Add the First Added calendar and play logo to the README and plugin catalogue.
- Keep catalogue image URLs correct when packaging forked repositories.
- Publish tested release packages automatically from annotated version tags.

## 0.1.0.0

- Record and preserve movie/episode first-added dates across file replacements.
- Match stable provider identities, including numbered episodes and specials.
- Select libraries and item types, initialize baselines, preview and reconcile.
- Process library events and run an hourly recovery sweep.
- Respect metadata locks and live manual date edits.
- Journal changes before writing, retain private recovery state and provide rollback.
- Build with anonymous source paths and package without private server state.
