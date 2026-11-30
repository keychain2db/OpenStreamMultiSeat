# RemoteIdd qualification: fresh-device recovery

The capture management query (`0x902`) returns a version 5, 24-byte status
record: six little-endian `uint32` values (version, PnP session, connector count,
primary-ready mask, retired mask, admission phase). Phases are 1 unused, 2 live and 3
terminal. Only bit 0 can be set in the ready mask. The retirement mask includes native
display departures and primary capture retirement. A live admission with no
frames, or even all connectors retired, is
still live. Terminal means the common bound grant is revoked or expired under
the Windows monotonic clock. It is not a request to recreate a PnP device.
An unused device with any retired connector is ineligible for initial admission.

Match the qualification service and native driver builds. The service rejects
older status versions. Admission v2 is 64 bytes, with the configured display
count and one primary channel. Exact-grant revocation uses that same record;
channel replacement v2 is 104 bytes, with an exact expected grant and a new
primary channel. The monitor-target request has no input selector and returns
the existing 48-byte v3 primary target identity. The named frame ABI is unchanged.
No downgrade or alternate capture provider is attempted.

Only an explicit retry of a retained, terminal admission may ignore a confirmed
terminal device in the same PnP session and with the retained monitor count.
All live, incompatible, unqueryable and ambiguous matching candidates fail
closed; more than one eligible unused device is still rejected. The driver's
initial grant operation independently rejects a connector retired between
query and admission. The original logon, generation and shutdown fences
remain mandatory. Device discovery checks a nominal 10-second monotonic budget
and cancellation at enumeration and I/O boundaries, including immediately
before the grant request and after its acknowledgement. Native enumeration,
CreateFile and cancellation may themselves exceed this budget; this is not a
hard end-to-end Windows deadline. First-frame readiness has its separate
existing budget. No PnP restart, logoff or grant revival is performed.

Qualification must cover old/new query mismatch, a terminal and unused device
coexisting, live idle and all-retired devices, competing candidates, removal
between query and admission, cancellation during discovery, deadline crossings,
and independent native display continuity. Do not deploy
or weaken driver signature enforcement, Secure Boot or HVCI. Windows driver,
managed service and native display-capture behavior are not established by portable tests.
