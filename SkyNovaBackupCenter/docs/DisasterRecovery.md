# Disaster Recovery Guide

## 1. What to keep offline (do this on day one)

1. **Encryption recovery kit**: *Security → Encryption keys → Export recovery kit*. It is passphrase-protected. Store it on offline media (and print the passphrase into your password vault). Without it, encrypted backups cannot be restored if the Backup Center machine is lost.
2. **Configuration export**: *Settings → Export configuration*. It contains servers, plans, destinations, cloud accounts, notification channels, users and their secrets, all encrypted with your passphrase. Archive keys are **not** included; they travel only in the recovery kit.
3. Make sure at least one destination is **off-site** (cloud) and one is **offline or immutable** (rotated USB, immutable storage). The DR page shows the 3-2-1-1-0 score per database:
   - **3** copies of the newest full backup;
   - **2** media types;
   - **1** off-site copy;
   - **1** offline or immutable copy;
   - **0** errors: a verified chain and a passed restore test.

## 2. Scenario: a database must be restored

1. Open **Restore Center**, then choose the server, the database and a point in time (or a specific backup).
2. **Analyze**. SkyNova builds the restore chain (full → differential → logs with `STOPAT`) and checks:
   - the chain's continuity;
   - staging and data space;
   - where each file is available (fastest location first).
3. Restore to a **new database name** (the default). Validate the data, then switch applications over.
4. Overwriting the existing database is possible only with all three of:
   - the typed target name;
   - an Administrator approval token;
   - a reason, which is written to the audit log.

## 3. Scenario: the Backup Center machine is lost

1. Install SkyNova Backup Center on a new Windows machine.
2. **Security → Encryption keys → Import recovery kit**: this restores the archive keys.
3. **Settings → Import configuration**: this restores servers, plans and destinations. All imported plans are **disabled** and their retention approval is cleared, so nothing runs until you review them.
4. Re-grant share permissions to the new machine's service account (computer account) if needed.
5. **Catalog → Rebuild from destinations**: scans the destinations for `*.skynova.json` manifests and recreates the catalog entries.
6. Verify a few backups (**Catalog → Verify**), run a restore test, then re-enable the plans.

If no configuration export exists, register the servers and destinations manually, then run step 5. The manifests are self-describing.

## 4. Scenario: the catalog database is corrupted

1. Stop the service.
2. Copy the newest `%ProgramData%\SkyNova\db-backups\skynova-*.db` over `%ProgramData%\SkyNova\skynova.db`.
3. Start the service and run **Catalog → Rebuild from destinations** to pick up backups taken after that copy.

## 5. Scenario: ransomware on the network

1. Isolate the hosts.
2. Do **not** reconnect rotated USB disks or offline media to infected machines.
3. Build a clean Backup Center (§3) from the offline recovery kit and configuration export.
4. Restore from the offline or immutable copy to clean SQL Servers, to new database names, then validate. Every artifact carries a SHA-256 hash in its manifest and catalog entry, and the restore verifies it.

## 6. Regular drills

- Enable **automated restore testing** on a dedicated test server. Each test restores the backup, runs DBCC CHECKDB and drops the test database; only databases created and marked by SkyNova are ever dropped.
- Review the **Disaster Recovery** report monthly: RPO met, chain valid, copies, last actual restore time against the RTO.
