# RemoteIdd — isolated native Windows displays (qualification only)

RemoteIdd is a remote-session IddCx driver and RDS protocol provider. The configured
one- or two-monitor topology is separate from capture admission. Both monitors use
Windows display surfaces and independent swapchain workers. Only connector 0
publishes an authenticated named GPU texture to Apollo. Connector 1 is an ordinary
extended display; applications in the same logon use standard Windows display and
capture APIs. No application-specific recording component is required.

The provider is under `Provider/`; `RemoteIddIoctl.h` defines the provider session
binding. `CaptureAdmission.h`, `NamedCaptureWorker.*`, `NamedFramePublisher.*` and
`NamedTextureShare.*` implement the primary capture contract. The corresponding
consumer and shared contract files are maintained in Apollo. `MonitorLayout.h`
and `CommittedCaptureMode.h` cover native topology and mode generations.

The driver retains IddCx 1.4, UMDF 2.31, remote-session adapter flags and per-device
process isolation. The remote protocol stack must create the device in the intended
session; loading the driver independently is not sufficient. Ordinary publication
and installation remain blocked pending Windows qualification and trusted signing.
Do not modify TermService, driver-signature enforcement, Secure Boot or HVCI.

See [build.md](build.md), [legacy removal](LEGACY-REMOVAL.md),
[device recovery](../../docs/remoteidd-device-recovery.md) and
[native display qualification](../../docs/native-display-qualification.md).

References: [Remote IddCx 1.4](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.4-updates-for-remote-idds)
 and the [IndirectDisplay sample](https://github.com/microsoft/Windows-driver-samples/tree/main/video/IndirectDisplay).
