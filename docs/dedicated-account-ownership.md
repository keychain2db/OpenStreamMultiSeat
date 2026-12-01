# Dedicated Windows accounts: ownership and recovery

A name beginning with `osms-` is a naming convention, not ownership evidence.
New dedicated accounts are created with a random password, authenticated using
that password, and bound to their actual local account SID in a local LSA record.
The versioned record contains the SID and password together. Provisioning stops
if authentication or storage fails. Existing accounts must match the stored SID
and authenticate successfully; the service never resets a password after a
failed authentication, including policy-related errors. The LSA access boundary
is privileged local administrators/SYSTEM, not protection against an administrator.

Previous name-only LSA secrets are not imported. Existing legacy dedicated
accounts and their profiles are retained, but are not offered for automatic
reuse or deletion. Do not delete/recreate an account or reset its password just
to make it eligible: that may destroy access to DPAPI-protected data. Use an
independent administrative inventory and backups; accounts with unverified
ownership can still be reviewed as ordinary Windows accounts outside the
product. An explicit reviewed adoption/migration tool is not implemented.
An interrupted creation can leave an unbound account; do not retry by resetting
it. A missing account with a retained ownership record also requires review.

Orphan cleanup is restricted to accounts with matching durable ownership;
profile paths and loose directories are no longer treated as evidence of
ownership. Account removal requires successful logoff, profile deletion and
identity revalidation; if the profile remains loaded, the account is retained.
Ephemeral cleanup is attempted synchronously after logoff and retried before
next launch; a failed deletion blocks ephemeral startup rather than risking a
late background deletion of a new session's profile. The service serializes
its own account operations, but an external privileged administrator can still
change accounts between OS calls. Avoid concurrent manual account maintenance.

Windows qualification must cover creation under applicable network logon
policy, SID/name collision, password failure without reset, LSA storage failure,
account deletion and recreation, loaded profile, legacy account handling,
repeated ephemeral startup, and purge from a supported administrative context.
These paths have not been executed in the Linux review environment.

## Privileged purge boundary

The direct purge checks for unresolved RemoteIdd and dedicated-account evidence
before cleanup. ProgramData deletion requires a complete administrator-controlled
non-reparse tree, checked before account cleanup and again before deletion.
Untrusted owners, writable ACLs and unavailable metadata block the operation;
no ACL repair or file-attribute mutation is performed. Unbound profiles and
shared temporary files are retained. The ordinary installer does not recursively
delete the application root and reports failed external purge; it removes its own
installed files through Inno's inventory. Generated files may remain after
uninstallation and require reviewed manual cleanup. This is deliberately more
conservative than the previous all-data purge and is not a transactional rollback.

Before destructive cleanup the CLI confirms that the service is stopped, or that
it does not exist, using the service controller; it does not treat an issued
stop command or a timeout as success. This is not a cross-process exclusion
lock: administrators must not restart the service during maintenance. The
installer confirmation now states the partial nature of cleanup and is English
only pending reviewed localization. A failed purge is reported but ordinary
uninstallation may continue.

The directory trust check also rejects absent/null discretionary ACLs and ACE
forms that cannot be safely assessed using the conventional access-rule API.
The same guard applies to existing private-backup parent checks. Unusual but
legitimate ACLs can therefore require manual review instead of automatic purge.
