# Client state database

The client owns one SQLite schema across platforms. On Windows the service opens `machine.db` and each user's `state.db` independently. On Linux the agent opens `state.db`. Android phones, tablets and TVs use the same Android store. The log database has its own lifecycle. The UI and installer can create `local_prefs` before the agent starts.

## Compatibility

| Database at first open | Client action |
| --- | --- |
| New file or only known `local_prefs`, SQLite `user_version = 0` | Create the current tables, indexes, triggers and settings directly. Keep preferences. |
| Recognized `user_version = 1` without `state_schema` | Save and check a snapshot, then run `AmneziaGeo.Dal.Legacy` once under a SQLite write transaction. |
| `user_version = 1`, `state_schema` row 1 at version 1 | Verify the tables, indexes and triggers, save a checked snapshot on live upgrades and add the three indexes in one transaction. |
| `user_version = 1`, `state_schema` row 1 at version 2 | Verify the schema and open it without replaying migrations. |
| Future version, unsupported layout or missing required data | Stop the upgrade. Preserve the original file and its key for recovery. |

Existing clients can erase their tables when the SQLite header version changes. Keep `user_version` at 1. The application version and the integer revision in `state_schema` advance independently. A compatible header alone cannot guarantee that an older binary understands newer data.

The unmarked transport table may still contain the retired `api_port` and `leak_guard` columns. The upgrade keeps them in the original snapshot only. It preserves the current `services_port` and `hold_traffic` settings or uses their defaults if absent. An unexpected column still stops the upgrade.

Plan to ship the compatibility library with the 2.3 and 2.4 client series. Review retirement no earlier than 2.5. Removal needs separate owner approval, passing upgrade and recovery tests, and published instructions for users who skipped both series. There is no automatic cutoff. While the library ships, those users can upgrade a recognized old database directly. If a later client rejects an archive, first upgrade a copy with a documented compatible release, verify it, and export a new backup before continuing.

## Revision 2

- `routing_list_rules_role (list_id, role)` covers rule counts in routing list summaries. The unique index on list and position still orders individual rules.
- `configs_catalog (sort_order, name)` reads configuration names in display order.
- `subscription_configs_member (config_name, present DESC)` finds a configuration's subscription profiles. Present entries come first. The row ID breaks ties in the same order as the earlier table scan.

New databases receive all three indexes immediately. Earlier unmarked databases retain the original legacy snapshot and continue from the revision 1 baseline in the same transaction. An upgrade from revision 1 reads protected values from the snapshot with its matching key before changing the live database. It also recognizes the two earlier summary triggers that omit Exclude entries and refreshes the counts for that layout. The transaction verifies foreign keys, records the new revision and checks the final definitions. Concurrent startup rechecks the revision under the SQLite write lock. Restore performs the upgrade on the staged copy.

Clients that support only revision 1 refuse to open revision 2. To return to revision 1, keep a separate copy of the newer data first, then use a copy of the matching `.pre-state-v2.bak` snapshot and its `.secrets` file if present. Follow the recovery steps below for each affected database. This restores data as of the upgrade. Changes made later are only in the newer files. A database created directly at revision 2 has no revision 1 snapshot.

## Verified inputs

The 2.3.1.5 development check covered synthetic databases built from the table definitions in client tags `v1.10.4.0`, `v2.0.2.0`, `v2.1.0.0` and `v2.2.2.2`. It also exercised a database opened by the 2.3.1.4 and 2.3.1.5 storage libraries in both directions. These checks cover the storage layer. They do not establish that every older installer can run against a newer profile.

The 2.3.1.6 development check upgraded synthetic `machine.db` and `state.db` files created by the revision 1 library and a database using the earlier Exclude triggers. The revision 1 library refused the updated files and left their bytes and matching keys unchanged. It opened copies of the original snapshots with their matching keys. The revision 2 library reopened the updated files without a second snapshot.

## Recovery

On normal startup, SQLite corruption and invalid database file errors can trigger quarantine. Keep any files with a `.corrupt-` suffix for diagnosis. An unsupported schema or a failed migration does not trigger this recovery path.

1. Stop all writers before copying files. Preserve the database, its matching `.secrets` file if present, any WAL sidecars and the profile's configuration files. Keep each Windows user's files separate from the machine database.
2. Keep the original and the pre-upgrade snapshot. A snapshot ends in `.pre-state-v2.bak`, `.pre-state-schema.bak`, `.pre-profiles.bak` or `.pre-list-ids.bak`. The key has the snapshot name plus `.secrets`. A retry compares a fresh SQLite snapshot, including committed WAL changes, with existing snapshots for that database and upgrade step. It reuses an identical snapshot only if the keys also match or both are absent. A different database or key gets a separate snapshot with a unique identifier before the suffix. A snapshot with journal files is never reused. Missing or incorrect keys still block access to protected data. Older named profiles carry the selected or most recent pairing into the client. The snapshot retains all original pairings.
3. For a Windows profile archive, use the normal restore operation. It checks and upgrades a temporary copy before replacement. For a failed live upgrade, fix the reported cause and restart with the original files. If recovery from a snapshot is necessary, work on a copy, restore its corresponding key under the database name plus `.secrets`, and keep unrelated WAL files away.
4. Verify the configuration names, subscription associations, counters, routing choices and access to protected values. If the matching key is missing, recover it from the same backup before retrying.

## Evolving the schema

Keep the released revision definitions stable. For each new revision add an explicit transactional step from the previous revision, update the direct schema and initial settings, and route both older revisions and the legacy conversion through the remaining steps. Keep the legacy conversion target fixed at revision 1. Validate foreign keys and the resulting schema before committing the new revision. Record the revision last.

Compare clean creation and upgrades in `StateSchemaTests` and `SchemaProbe`. Cover real prior databases, repeated and concurrent opens, saved identifiers and links, a failed migration followed by a retry, unknown versions and a missing storage key. Exercise Windows archive restore in `ProfileBackupTests`. Check the Linux IPv6 policy and the Android/TV build when changing shared storage.
