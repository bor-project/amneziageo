# Client state database

The client owns one SQLite schema across platforms. On Windows the service opens `machine.db` and each user's `state.db` independently. On Linux the agent opens `state.db`. Android phones, tablets and TVs use the same Android store. The log database has its own lifecycle. The UI and installer can create `local_prefs` before the agent starts.

## Compatibility

| Database at first open | Client action |
| --- | --- |
| New file or only known `local_prefs`, SQLite `user_version = 0` | Create the current tables, indexes, triggers and settings directly. Keep preferences. |
| Recognized `user_version = 1` without `state_schema` | Save and check a snapshot, then run `AmneziaGeo.Dal.Legacy` once under a SQLite write transaction. |
| `user_version = 1`, `state_schema` row 1 at version 1 | Verify the schema and open it without replaying migrations. |
| Future version, unsupported layout or missing required data | Stop the upgrade. Preserve the original file and its key for recovery. |

Existing clients can erase their tables when the SQLite header version changes. Keep `user_version` at 1. The application version and the integer revision in `state_schema` advance independently. A compatible header alone cannot guarantee that an older binary understands newer data.

Plan to ship the compatibility library with the 2.3 and 2.4 client series. Review retirement no earlier than 2.5. Removal needs separate owner approval, passing upgrade and recovery tests, and published instructions for users who skipped both series. There is no automatic cutoff. While the library ships, those users can upgrade a recognized old database directly. If a later client rejects an archive, first upgrade a copy with a documented compatible release, verify it, and export a new backup before continuing.

## Verified inputs

The 2.3.1.5 development check covered synthetic databases built from the table definitions in client tags `v1.10.4.0`, `v2.0.2.0`, `v2.1.0.0` and `v2.2.2.2`. It also exercised a database opened by the 2.3.1.4 and 2.3.1.5 storage libraries in both directions. These checks cover the storage layer. They do not establish that every older installer can run against a newer profile.

## Recovery

On normal startup, SQLite corruption and invalid database file errors can trigger quarantine. Keep any files with a `.corrupt-` suffix for diagnosis. An unsupported schema or a failed migration does not trigger this recovery path.

1. Stop all writers before copying files. Preserve the database, its matching `.secrets` file if present, any WAL sidecars and the profile's configuration files. Keep each Windows user's files separate from the machine database.
2. Keep the original and the pre-upgrade snapshot. A snapshot ends in `.pre-state-schema.bak`, `.pre-profiles.bak` or `.pre-list-ids.bak`. Its key has the snapshot name plus `.secrets`. Older named profiles carry the selected or most recent pairing into the client. The snapshot retains all original pairings.
3. For a Windows profile archive, use the normal restore operation. It checks and upgrades a temporary copy before replacement. For a failed live upgrade, fix the reported cause and restart with the original files. If recovery from a snapshot is necessary, work on a copy, restore its corresponding key under the database name plus `.secrets`, and keep unrelated WAL files away.
4. Verify the configuration names, subscription associations, counters, routing choices and access to protected values. If the matching key is missing, recover it from the same backup before retrying.

## Evolving the schema

Keep the released revision definitions stable. For each new revision add an explicit transactional step from the previous revision, update the direct schema and initial settings, and route both older revisions and the legacy conversion through the remaining steps. Keep the legacy conversion target fixed at revision 1. Validate foreign keys and the resulting schema before committing the new revision. Record the revision last.

Compare clean creation and upgrades in `StateSchemaTests` and `SchemaProbe`. Cover real prior databases, repeated and concurrent opens, saved identifiers and links, a failed migration followed by a retry, unknown versions and a missing storage key. Exercise Windows archive restore in `ProfileBackupTests`. Check the Linux IPv6 policy and the Android/TV build when changing shared storage.
