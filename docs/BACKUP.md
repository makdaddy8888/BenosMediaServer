# Backup, migration, and recovery

## Database

- SQLite is the first database.
- Schema changes use migrations from the first persisted version.
- Scans must not delete user match overrides, selected artwork, or watch history.

## Backup set

Copy these while the service is stopped, or use SQLite's backup API:

- `library.db`
- configuration files
- artwork cache
- optional conversion job state

Original media is backed up separately by the household. The server does not replace a media backup.

## Recovery

1. Reinstall or repair the service.
2. Restore configuration and the database.
3. Confirm library paths are visible to the service identity.
4. Rescan. Existing identities and user edits remain.

If the database is corrupt and no backup exists, a rescan can rebuild the file inventory. User edits and watch history from that database would be lost.
