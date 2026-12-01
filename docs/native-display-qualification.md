# Native extended display qualification

The target is two native extended displays in a single isolated Windows logon,
not a mirrored desktop. Apollo streams connector 0. Connector 1 remains a native
Windows display without a frame-export pipeline. An unmodified recording application
such as OBS Studio should select it using standard Display Capture or Window Capture.
No recording application is required for display creation or persistence.

## Required Windows acceptance tests (not yet executed)

Use matching service, signed RemoteIdd and Apollo qualification builds. Keep normal
publication blocked, keep Secure Boot/HVCI/signature enforcement enabled, and use an
independent console recovery path. Do not substitute a VM for physical-GPU qualification.

- Verify two distinct active display source paths in the original logon using
  Windows Display Settings and QueryDisplayConfig; require extended topology and
  independent positions, dimensions and refresh rates. Reject clone paths.
- Move distinct test applications between displays using standard Windows controls.
  Verify Apollo streams only connector 0 and standard OBS captures only connector 1.
- Record and interact simultaneously; disconnect/reconnect the streaming client and
  restart Apollo without logging off or changing native topology. Verify recording
  continuity, stable display identities and retained applications.
- Move the native displays to non-default positions; repeat identical provider
  notifications and verify that Windows retains the user placement. Also retry
  after a failed topology submission and verify that a changed request is applied.
- Change primary and secondary modes independently. Verify the untouched display,
  session and application remain usable. Test GPU removal/recovery and display loss.
- Test standard Display Capture (Windows Graphics Capture and Desktop Duplication
  where supported) and Window Capture in the isolated logon. Document unsupported
  methods and actual OS/driver versions.
- Verify distinct console/other-session content cannot be captured or controlled;
  validate logon retirement, protected content, input and native peripheral redirection.
- Measure concurrent GPU/encoder use, memory, frame pacing, capture stalls, dropped
  recording frames and sustained stability with hardware encoding where supported.

Collect evidence per display, session, adapter and capture method. Synthetic GPU
fixtures and source contracts do not establish real Windows capture compatibility,
recording continuity, independent native display availability or performance.
