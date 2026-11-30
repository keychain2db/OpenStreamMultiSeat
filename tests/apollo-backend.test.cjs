const {test}=require('node:test');
const assert=require('node:assert/strict');
const fs=require('node:fs');
const path=require('node:path');
const root=path.join(__dirname,'..');
const read=p=>fs.readFileSync(path.join(root,p),'utf8');
test('no standalone Sunshine distribution and publish requires Apollo',()=>{
  assert.equal(fs.existsSync(path.join(root,'Sunshine')),false);
  assert.match(read('OpenStreamMS.csproj'),/RequireApolloPayload/);
  assert.match(read('Core/Helpers/ApolloPayload.cs'),/adc5c5a0bd80831ce495434bb16aee2cd4175fb8/);
});
test('Apollo build base agrees across staging, runtime, package and notices',()=>{
  assert.match(read('tests/verify-package.cjs'), /verifyApolloPackage\(path\.join\(publish, 'Apollo'\)\)/);
  const runtime=read('Core/Helpers/ApolloPayload.cs').match(/const string UpstreamCommit = "([0-9a-f]{40})";/);
  assert.ok(runtime, 'Missing full Apollo runtime base commit');
  const expected=runtime[1];
  const declarations=[
    ['staging', read('Core/Installer/Stage-Apollo.ps1').match(/\$baseCommit = '([0-9a-f]{40})'/)],
    ['package verifier', read('tests/verify-apollo-package.cjs').match(/assert\.equal\(manifest\.upstreamCommit, '([0-9a-f]{40})'\)/)],
    ['notice version', read('THIRD_PARTY_NOTICES.md').match(/based on upstream `([0-9a-f]{40})`/)],
    ['notice source URL', read('THIRD_PARTY_NOTICES.md').match(/https:\/\/github\.com\/ClassicOldSong\/Apollo\/tree\/([0-9a-f]{40})/)],
  ];
  for (const [label, match] of declarations) assert.equal(match?.[1], expected, label);
});
test('Apollo proxy uses cookie login and pinned TLS, never Basic authentication',()=>{
  const s=read('Core/Api/SunshineProxy.cs');
  assert.match(s,/api\/login/); assert.match(s,/CookieContainer/); assert.match(s,/SunshineTlsIdentity\.CreateHandler/);
  assert.doesNotMatch(s,/AuthenticationHeaderValue\("Basic"/);
});

test('Apollo staging verifies and uses one bounded manifest snapshot',()=>{
  const stage=read('Core/Installer/Stage-Apollo.ps1');
  assert.match(stage,/Assert-NoReparsePoint \$manifest[\s\S]*\[IO\.File\]::OpenRead\(\$manifest\)/);
  assert.match(stage,/\$length -gt 4MB[\s\S]*\$manifestBytes = \$reader\.ReadBytes\(\[int\]\$length\)/);
  assert.match(stage,/ComputeHash\(\$manifestBytes\)[\s\S]*\$manifestSha256 -ne \$ExpectedManifestSha256[\s\S]*\[IO\.MemoryStream\]::new\(\$manifestBytes\)/);
  const staging=stage.slice(stage.indexOf('$temp ='));
  assert.match(staging,/WriteAllBytes\(\(Join-Path \$temp 'apollo-payload\.json'\), \$manifestBytes\)/);
  assert.doesNotMatch(staging,/\$manifest\b/);
});

test('isolated seats retain privilege gate and external display ownership',()=>{
  assert.match(read('Core/Api/StreamSessionService.cs'),/PrivilegedCaptureUnavailable/);
  assert.match(read('Core/Api/StreamSessionService.cs'),/ExternalDisplay:\s*!s\.Local/);
  assert.match(read('Services/Sunshine/SunshineManager.cs'),/external_display=enabled/);
});

test('RemoteIdd selects the Windows 10 reflector and preserves Windows 11 package isolation',()=>{
  const inf=read('Native/RemoteIdd/RemoteIdd.inf');
  const section=name=>inf.split(/(?=^\[)/m).find(part=>part.startsWith('['+name+']'))
    ?.split(/\r?\n/).slice(1).filter(line=>line.trim()&&!line.startsWith(';')).join('\n') ?? '';
  assert.match(section('Standard.NT$ARCH$.10.0...19041'),/RemoteIdd_Win10_Install, OsmsRemoteIdd_IndirectDisplay/);
  assert.match(section('Standard.NT$ARCH$.10.0...22000'),/RemoteIdd_Install, OsmsRemoteIdd_IndirectDisplay/);
  const win10Services=section('RemoteIdd_Win10_Install.NT.Services');
  assert.match(win10Services,/AddService\s*=\s*WUDFRd,0x000001fa,WUDFRd_ServiceInstall/);
  assert.doesNotMatch(win10Services,/Include|Needs/);
  assert.match(section('WUDFRd_ServiceInstall'),/ServiceBinary\s*=\s*%12%\\WUDFRd\.sys/);
  assert.match(section('RemoteIdd_Install.NT.Services'),/Needs\s*=\s*WUDFRD\.NT\.Services/);
  assert.match(section('RemoteIdd_Win10_Install.NT.hw'),/AddReg\s*=\s*RemoteIdd_HardwareDeviceSettings/);
  assert.equal(section('RemoteIdd_Win10_Install.NT.Wdf').trim(),section('RemoteIdd_Install.NT.Wdf').trim());
  assert.match(read('Native/RemoteIdd/build.cmd'),/infverif\.exe" \/w \/wbuild 10\.0\.22000 /);
});

test('managed Apollo launch opts into restricted new-client permissions',()=>{
  assert.match(read('Services/Sunshine/SunshineManager.cs'),/restrict_new_clients=enabled/);
});
test('manager stop precedes removal and reset does not discard ownership',()=>{
  const source=read('Core/Api/StreamSessionService.cs');
  const stop=source.slice(source.indexOf('private void StopTrackedSunshine('),source.indexOf('private void RetainStreamingStopFailure('));
  assert.ok(stop.includes('mgr.Stop();'));
  assert.ok(stop.indexOf('mgr.Stop();') < stop.indexOf('_sunshine.TryRemove('));
  const reset=source.slice(source.indexOf('public void ResetSunshineCredentials('),source.indexOf('private static SunshineConfigurator.SunshineConfig BuildSunshineConfig('));
  assert.ok(reset.includes('StopTrackedSunshine(session)'));
  assert.ok(reset.indexOf('StopTrackedSunshine(session)') < reset.indexOf('session.SunshineAuthUser ='));
});

test('Apollo companion commit and tree agree across runtime, staging and notices',()=>{
  const runtime=read('Core/Helpers/ApolloPayload.cs');
  const stage=read('Core/Installer/Stage-Apollo.ps1');
  const verifier=read('tests/verify-apollo-package.cjs');
  const notices=read('THIRD_PARTY_NOTICES.md');
  const commit=runtime.match(/const string CompanionCommit = "([0-9a-f]{40})";/)?.[1];
  const tree=runtime.match(/const string CompanionTree = "([0-9a-f]{40})";/)?.[1];
  assert.ok(commit, 'Missing exact Apollo companion commit');
  assert.ok(tree, 'Missing exact Apollo companion tree');
  assert.ok(stage.includes("$companionCommit = '" + commit + "'"));
  assert.ok(stage.includes("$companionTree = '" + tree + "'"));
  assert.ok(verifier.includes("manifest.companionCommit, '" + commit + "'"));
  assert.ok(verifier.includes("manifest.companionTree, '" + tree + "'"));
  assert.ok(notices.includes('feature companion `' + commit + '` (tree `' + tree + '`)'));
});
test('staging and runtime require the same reviewed companion contract',()=>{
  for (const file of ['Core/Helpers/ApolloPayload.cs','Core/Installer/Stage-Apollo.ps1','tests/verify-apollo-package.cjs']) {
    assert.match(read(file),/remoteidd-v3-primary-admission-v2-display-binding-v3-freshness-v1-restricted-pairing/);
    assert.match(read(file),/integrationContract/);
  }
});


test('authenticated primary capture and normal startup stay gated',()=>{
  const driver=read('Native/RemoteIdd/Driver.cpp');
  assert.match(driver,/if \(connectorIndex == 0\)[\s\S]*m_named\.emplace/);
  assert.match(driver,/WdfRequestImpersonate\(request, SecurityIdentification/);
  assert.match(driver,/WinLocalSystemSid/);
  assert.match(driver,/state\.PnpSession\.load\(\)/);
  assert.match(driver,/HandleCaptureRequest\(state, request, inputLength, code\);/);
  const startup=read('Core/Api/StreamSessionService.cs');
  assert.match(startup,/if \(session\.IsComposite \|\| IsRemoteIddCapture\(session\) \|\| UsesRemoteIdd\(session\)\)/);
  const lab=read('Core/Api/StreamSessionService.Capture.cs');
  assert.match(lab,/#if OSMS_REMOTEIDD_LAB[\s\S]*#else\s+return false;\s+#endif/);
  assert.match(startup,/if \(!labCapture\) throw new InvalidOperationException\(SunshineManager\.PrivilegedCaptureUnavailable\)/);
});

test('capture identifiers are launch-scoped and gated on a ready channel',()=>{
  const manager=read('Services/Sunshine/SunshineManager.cs');
  assert.match(manager,/GetReadyCapture\(binding\)/);
  assert.doesNotMatch(manager,/Logger\.Log\([^\n]*\{argQuoted\}/);
  const config=read('Services/Sunshine/SunshineConfigurator.cs');
  assert.match(config,/key\.Equals\("remoteidd_channel"/);
  assert.match(read('Core/Helpers/RemoteIddAdmission.cs'),/Timeout\.InfiniteTimeSpan/);
});


test('qualification build owns a grant across process-only restarts and revokes on desktop cleanup',()=>{
  const project=read('OpenStreamMS.csproj');
  assert.match(project,/RemoteIddQualification[^\n]*== 'true'/);
  assert.match(project,/RejectRemoteIddQualificationPublish/);
  const service=read('Core/Api/StreamSessionService.cs');
  const lab=read('Core/Api/StreamSessionService.Capture.cs');
  const stop=service.slice(service.indexOf('private void StopTrackedSunshine('),service.indexOf('private void RetainStreamingStopFailure('));
  assert.doesNotMatch(stop,/RevokeCapture/);
  assert.match(service,/private void ForceStopLocked[\s\S]*?RevokeCapture\(session\)/);
  assert.match(service,/private void CleanUpAbandonedStart[\s\S]*?RevokeCapture\(session\)/);
  assert.match(service,/if \(labCapture\) PrepareLabCapture\(session, generation, startedBinding\)/);
  assert.match(service,/manager\.BindCaptureAdmission\(admission\)/);
  assert.match(lab,/WaitUntilMonitorReady\(binding,/);
  assert.match(lab,/Interlocked\.Exchange\(ref session\.CaptureAdmission, null\)/);
  assert.match(read('Services/OpenStream/OpenstreamService.cs'),/RevokeAllCaptureAdmissions\(\)/);
  assert.match(read('Services/Sunshine/SunshineManager.cs'),/!_captureAdmission\.IsLive/);
});


test('qualification launch delivers admitted target and render identity instead of a persistent output name',()=>{
  const manager=read('Services/Sunshine/SunshineManager.cs');
  assert.match(manager,/remoteidd_display_binding=\{target\.AdapterLuid:x16\}:\{target\.TargetId:x8\}:\{target\.RenderAdapterLuid:x16\}:\{Convert\.ToHexString\(target\.ContainerId\.ToByteArray\(\)\)\.ToLowerInvariant\(\)\}/);
  assert.match(manager,/RemoteIddLaunchArguments\(capture\.Channel, capture\.Target\)/);
  assert.match(read('Core/Helpers/RemoteIddAdmission.cs'),/GetReadyCapture[\s\S]*?QueryMonitorTarget\(binding\)/);
  assert.match(read('Core/Api/StreamSessionService.cs'),/AdapterName = _defaultConfig\.RemoteIddLabAdapterName, OutputName = null/);
  assert.match(read('Services/Sunshine/SunshineConfigurator.cs'),/key\.Equals\("remoteidd_display_binding"/);
});


test('render reassignment retires streaming capture while native monitor departure records topology loss',()=>{
  const driver=read('Native/RemoteIdd/Driver.cpp');
  const admission=read('Native/RemoteIdd/CaptureAdmission.h');
  assert.match(driver,/delete mc->Processor;[\s\S]*?if \(mc->ConnectorIndex == 0\)[\s\S]*?state.Admission.ObserveRenderAdapter\(0, renderBits\)/);
  assert.match(driver,/if \(arrived\)\s*\{\s*state\.Admission\.RetireMonitor\(mc->ConnectorIndex\)/);
  assert.match(driver,/BCryptGenRandom\(nullptr, reinterpret_cast<PUCHAR>\(&info\.MonitorContainerId\)/);
  assert.match(admission,/m_bound && m_renderAdapter && m_renderAdapter != adapter/);
  assert.match(read('Core/Helpers/RemoteIddAdmission.cs'),/response\.Length != 48/);
});

test('monitor retirement is separately reported and does not revoke a healthy desktop grant',()=>{
  const admission=read('Core/Helpers/RemoteIddAdmission.cs');
  assert.match(admission,/response\.Length != 24/);
  assert.match(admission,/\(ready & retired\) != 0/);
  assert.match(admission,/\(response\.RetiredMask & _retiredMask\) != _retiredMask/);
  const manager=read('Services/Sunshine/SunshineManager.cs');
  const retired=manager.slice(manager.indexOf('if (_captureAdmission is not null && _captureAdmission.IsMonitorRetired'),manager.indexOf('// Camino caliente'));
  assert.match(retired,/Stop\(\)/);
  assert.doesNotMatch(retired,/RevokeCapture|\.Dispose\(/);
});


test('replacement is qualification-only and stops the old Apollo process before rotating a single channel',()=>{
  const service=read('Core/Api/StreamSessionService.Capture.cs');
  const method=service.slice(service.indexOf('private bool RecoverRetiredLabPrimary'),service.indexOf('private void RecoverTerminalLabAdmission'));
  assert.match(method,/AllowsLabCapture\(session\)/);
  assert.match(method,/StopTrackedSunshine\(session\);[\s\S]*?TryRetry[\s\S]*?ReplaceRetiredMonitor\(binding\);[\s\S]*?WaitUntilMonitorReady\(binding,/);
  assert.doesNotMatch(method,/RevokeCapture\(|\.Dispose\(|Logoff\(|ForceStopInternal\(/);
  const monitor=read('Core/Api/StreamSessionService.cs');
  assert.match(monitor,/if \(RecoverRetiredLabPrimary\(session\)\) continue;/);
  assert.match(monitor,/if \(result.Status == SunshineRunStatus.LaunchFailed\)[\s\S]*?if \(RecoverRetiredLabPrimary\(session\)\) continue;/);
  const admission=read('Core/Helpers/RemoteIddAdmission.cs');
  assert.match(admission,/BoundedDeviceIo\.Invoke\(_device, ReplaceChannelCode, request, null\);[\s\S]*?CopyTo\(_grant\.AsSpan\(32, 32\)\);[\s\S]*?_retiredMask &= ~/);
  assert.match(admission,/response\.Length != 24 \|\| BinaryPrimitives\.ReadUInt32LittleEndian\(response\) != 5/);
  const worker=read('Native/RemoteIdd/NamedCaptureWorker.cpp');
  assert.match(worker,/WithChannel\(0, std::string_view\(grant\.Channel, 32\),[\s\S]*?CopyResource/);
});


test('capture recovery is queued once, waits outside the lifecycle lock and cannot change a superseded seat',()=>{
  const service=read('Core/Api/StreamSessionService.Capture.cs');
  assert.match(service,/CaptureRecoveryPending\) != 0\) return true;[\s\S]*?QueueLabPrimaryRecovery\(session, admission, explicitRetry: false\);[\s\S]*?Volatile.Write\(ref session.CaptureRecoveryPending, 1\);[\s\S]*?Task.Run\(\(\) => RecoverLabPrimaryWorker/);
  assert.match(service,/CaptureRecoveryStillWanted[\s\S]*?LifecycleGeneration\) == generation[\s\S]*?ReferenceEquals\(Volatile.Read\(ref session.CaptureAdmission\), admission\)/);
  assert.match(service,/admission.ReplaceRetiredMonitor\(binding\);\s*}[^]*?admission.WaitUntilMonitorReady\(binding,/);
  assert.match(service,/catch \(Exception ex\)[\s\S]*?if \(CaptureRecoveryStillWanted\(session, admission, generation\)\)[\s\S]*?FailIfStillRunning/);
  assert.match(service,/finally\s*{\s*Volatile.Write\(ref session.CaptureRecoveryPending, 0\);/);
  const monitor=read('Core/Api/StreamSessionService.cs');
  assert.match(monitor,/!Monitor.TryEnter\(session.LifecycleLock\)\) continue;/);
  assert.match(monitor,/finally\s*{\s*Monitor.Exit\(session.LifecycleLock\);/);
});


test('manual capture retry requires the retained admission and live original qualification logon and does not reset the automatic budget',()=>{
  const service=read('Core/Api/StreamSessionService.Capture.cs');
  const retry=service.slice(service.indexOf('public void RetryLabCapture'),service.indexOf('private void QueueLabPrimaryRecovery'));
  assert.match(retry,/SessionState.Error[\s\S]*?!AllowsLabCapture\(session\)[\s\S]*?admission is null/);
  assert.match(retry,/RequireBoundLogon[\s\S]*?EnsurePortsAvailable[\s\S]*?QueueLabPrimaryRecovery\(session, admission, explicitRetry: true\)/);
  assert.doesNotMatch(retry,/RevokeCapture|Logoff|ForceStop|SunshineRecovery.Reset/);
  assert.match(service,/if \(!explicitRetry && !session.SunshineRecovery.TryRetry/);
  assert.match(service,/if \(admission.IsLive && admission.IsMonitorRetired\(\)\) admission.ReplaceRetiredMonitor/);
  assert.match(read('Core/Api/SessionEndpoints.cs'),/MapPost\("\/{id:guid}\/capture\/retry", RetryLabCapture\)/);
});


test('qualification monitor exceptions stop the owned consumer and preserve occupied port claims',()=>{
  const source=read('Core/Api/StreamSessionService.cs');
  const monitor=source.slice(source.indexOf('public void MonitorAll()'),source.indexOf('private static bool FailIfStillRunning'));
  assert.match(monitor,/catch \(Exception ex\)[\s\S]*?if \(session.CaptureAdmission is not null \|\| AllowsLabCapture\(session\)\)[\s\S]*?StopTrackedSunshine\(session\)[\s\S]*?RetainStreamingStopFailure\(session, stopError\)/);
  assert.match(source,/public void Start\(Guid id\)[\s\S]*?EnsurePortsAvailable\(session, _sessions\.Values\)/);
});


test('qualification startup requires the configured topology but only primary frame readiness',()=>{
  const lab=read('Core/Api/StreamSessionService.Capture.cs');
  const startup=lab.slice(lab.indexOf('private void PrepareLabCapture('),lab.indexOf('private bool RecoverRetiredLabPrimary('));
  assert.match(startup,/RemoteIddAdmission.Create\(binding, _defaultConfig.RemoteIddLabMonitorCount,/);
  assert.match(startup,/WaitUntilMonitorReady\(binding,[\s\S]*?Volatile.Write\(ref session.CaptureAdmission, admission\)/);
  assert.doesNotMatch(startup,/WaitUntilReady\(|WaitUntilMonitorReady\(binding,\s*1,/);
  const admission=read('Core/Helpers/RemoteIddAdmission.cs');
  assert.match(admission,/response.MonitorCount != monitorCount/);
});


test('failed named-frame metadata publication invalidates the slot before producer mutex release',()=>{
  const publisher=read('Native/RemoteIdd/NamedFramePublisher.cpp');
  const publish=publisher.slice(publisher.indexOf('bool NamedFramePublisher::Publish('),publisher.indexOf('bool NamedFramePublisher::SignalReady'));
  assert.match(publish,/!m_texture \|\| m_frameId == UINT64_MAX[\s\S]*?PublishNamedFrame\(m_slot, \{\}\); return false/);
  assert.match(publish,/!ValidNamedFrame\(info, m_ns\)[\s\S]*?PublishNamedFrame\(m_slot, \{\}\); return false/);
  const worker=read('Native/RemoteIdd/NamedCaptureWorker.cpp');
  assert.match(worker,/CopyResource[\s\S]*?m_channel.Publish\(qpc, mode.Mode.RefreshNumer, mode.Mode.RefreshDenom\)[\s\S]*?m_mutex->ReleaseSync\(0\)/);
  const driver=read('Native/RemoteIdd/Driver.cpp');
  assert.match(driver,/if \(md.pSurface && !md.HwProtectedSurface && m_owner.Session.Get\(\) &&[^]*?QueryInterface[^]*?m_named->Publish[^]*?else m_named->Invalidate\(\);/);
});


test('capture revocation requires the exact acknowledged grant and cannot revoke another acquisition',()=>{
  const admission=read('Core/Helpers/RemoteIddAdmission.cs');
  assert.match(admission,/BoundedDeviceIo\.Invoke\(_device, AdmitCode, _grant, null\);\s*_admitted = true/);
  assert.match(admission,/if \(_admitted && [^]*?BoundedDeviceIo\.Invoke\(_device, RevokeCode, _grant, null\)/);
  const driver=read('Native/RemoteIdd/Driver.cpp');
  assert.match(driver,/IOCTL_REMOTEIDD_REVOKE_CAPTURE && inputLength == sizeof\(CaptureAdmission\)[^]*?state.Admission.Revoke\(\*expected\)/);
  assert.doesNotMatch(driver,/IOCTL_REMOTEIDD_REVOKE_CAPTURE && !inputLength/);
  assert.match(read('Native/RemoteIdd/CaptureAdmission.h'),/bool Revoke\(const CaptureAdmission& expected\)[^]*?if \(!m_bound \|\| std::memcmp\(&expected, &m_grant, sizeof\(m_grant\)\)\) return false;/);
});


test('expired capture devices report terminal masks and delayed renewals cannot revive a managed lease',()=>{
  const admission=read('Core/Helpers/RemoteIddAdmission.cs');
  assert.match(admission,/renewedAt >= 0 && now >= renewedAt && now - renewedAt < 5000/);
  const renew=admission.slice(admission.indexOf('internal void Renew('),admission.indexOf('private void RenewOrRevoke()'));
  assert.match(renew,/if \(_admitted && !IsLive\)[^]*?GetCaptureLogonSid[^]*?if \(_admitted && !LeaseIsCurrent\(_renewedAt, started\)\)[^]*?BoundedDeviceIo\.Invoke\(_device, AdmitCode/);
  assert.match(read('Native/RemoteIdd/CaptureAdmission.h'),/m_revoked \|\| \(m_bound && !live\) \? mask/);
});


test('device I/O reserves bounded capacity through actual cancellation completion',()=>{
  const io=read('Core/Helpers/BoundedDeviceIo.cs');
  assert.match(io,/SemaphoreSlim RequestSlots = new\(16, 16\)/);
  assert.match(io,/if \(!RequestSlots.Wait\(0\)\)[^]*?new PendingRequest[^]*?catch \{ RequestSlots.Release\(\); throw; \}/);
  assert.doesNotMatch(io,/RetiredRequests.Count >=/);
  assert.match(io,/RetiredRequests.TryAdd\(request, 0\);[^]*?CancelIoEx/);
  assert.match(io,/RegisterWaitForSingleObject[^]*?GetOverlappedResult\(Handle, Overlapped, out _, false\)[^]*?ErrorIoIncomplete\) return;[^]*?Dispose\(\)/);
  assert.match(io,/Interlocked.Exchange\(ref _disposed, 1\)[^]*?finally \{ RequestSlots.Release\(\); \}/);
});


test('terminal capture retry admits only a fresh device under the retained logon and generation fence',()=>{
  const service=read('Core/Api/StreamSessionService.Capture.cs');
  assert.match(service,/if \(!admission.IsLive\)[^]*?if \(!explicitRetry\) throw[^]*?RecoverTerminalLabAdmission\(session, admission, generation, binding\)/);
  const recover=service.slice(service.indexOf('private void RecoverTerminalLabAdmission'),service.indexOf('private static void RevokeCapture'));
  assert.match(recover,/previous.Dispose\(\);[^]*?RemoteIddAdmission.Create\(binding, previous.MonitorCount,[^]*?CaptureRecoveryStillWanted\(session, previous, generation\), terminalRecovery: true\)[^]*?WaitUntilMonitorReady\(binding,[^]*?CaptureRecoveryStillWanted\(session, previous, generation\)/);
  assert.match(recover,/RequireBoundLogon\(binding, session.RdpSessionId\)[^]*?Interlocked.CompareExchange\(ref session.CaptureAdmission, replacement, previous\)[^]*?replacement = null/);
  assert.match(recover,/finally[^]*?if \(replacement is not null\)[^]*?replacement.Dispose\(\)/);
  assert.doesNotMatch(recover,/Logoff\(|ReconnectRdp\(|ForceStopInternal\(/);
  assert.match(read('Core/Api/StreamSessionService.cs'),/CaptureAdmission is \{ IsLive: false \} terminal[^]*?terminal.Dispose\(\)/);
});


test('fresh-device selection skips only explicitly terminal devices during terminal recovery',()=>{
  const admission=read('Core/Helpers/RemoteIddAdmission.cs');
  assert.match(admission,/terminalRecovery && response.Phase == AdmissionPhase.Terminal\) return false/);
  assert.match(admission,/response.Phase != AdmissionPhase.Unused \|\| response.RetiredMask != 0/);
  assert.match(admission,/if \(!IsFreshCandidate\(response, binding.SessionId, monitorCount, terminalRecovery\)\) continue;\s*if \(selected != null\)/);
  assert.match(admission,/response.Phase != AdmissionPhase.Live/);
  assert.match(read('Native/RemoteIdd/Driver.cpp'),/out\[5\] = static_cast<uint32_t>\(captureStatus.Phase\)/);
});


test('device discovery is cancellation-aware and initial grant rejects a newly retired connector',()=>{
  const admission=read('Core/Helpers/RemoteIddAdmission.cs');
  assert.match(admission,/now - started >= DiscoveryBudgetMs/);
  assert.match(admission,/CheckDiscovery\(\);\s*var response = Query\(handle\);\s*CheckDiscovery\(\)/);
  assert.match(admission,/result.Renew\(CheckDiscovery\);\s*CheckDiscovery\(\)/);
  assert.match(admission,/GetCaptureLogonSid\(_binding\)[^]*?beforeRequest\?\.Invoke\(\);[^]*?BoundedDeviceIo.Invoke\(_device, AdmitCode/);
  assert.match(admission,/var response = Query\(_device\);\s*if \(!IsLive\)/);
  assert.match(read('Native/RemoteIdd/CaptureAdmission.h'),/if \(!m_bound && \(m_retired.load\(\) & /);
});


test('terminal recovery tolerates failed local revoke but must independently discover an eligible device',()=>{
  const service=read('Core/Api/StreamSessionService.Capture.cs');
  assert.match(service,/try \{ previous.Dispose\(\); \}[^]*?catch \(Exception\)[^]*?if \(!CaptureRecoveryStillWanted\(session, previous, generation\)\) return;[^]*?RemoteIddAdmission.Create/);
});


test('qualification swapchain health check includes idle compositor paths',()=>{
  const driver=read('Native/RemoteIdd/Driver.cpp');
  assert.match(driver,/CaptureInterval deviceCheck;[^]*?m_named->Poll\(\) : CaptureModeSnapshot\{\};[^]*?deviceCheck.Due\(GetTickCount64\(\)\) && FAILED\(m_device->GetDeviceRemovedReason\(\)\)[^]*?return Exit::SwapChainLost;[^]*?IddCxSwapChainReleaseAndAcquireBuffer/);
  assert.match(driver,/Exit why = RunCore\(\);[^]*?m_named->Invalidate\(\);/);
});


test('named frame invalidation is independent of wake events and non-consuming probes preserve identity',()=>{
  const consumer=read('Native/RemoteIdd/NamedFrameConsumer.cpp');
  assert.match(consumer,/!m_lastObserved.FrameId && EmptyNamedFrame\(frame\)/);
  assert.match(consumer,/read == SlotRead::Invalid[^]*?return Wait::Error/);
  assert.match(consumer,/NamedFrameWaitSlice\(started, GetTickCount64\(\), timeout\)[^]*?if \(!slice\) return Wait::Timeout[^]*?WaitForSingleObject\(m_ready, slice\)/);
  assert.match(consumer,/!NamedFrameFollows\(now, before, m_ns\)/);
  assert.match(consumer,/ObserveNamedFrame\(frame, m_lastObserved, m_lastAcquiredFrame, m_ns\)/);
  assert.match(consumer,/if \(consume\) m_lastAcquiredFrame = now.FrameId/);
});

test('failed shared resource opens back off per name without throttling cached success',()=>{
  const consumer=read('Native/RemoteIdd/NamedFrameConsumer.cpp');
  assert.match(consumer,/m_texture && name == std::string_view\(m_textureName\)\) return true;\s*if \(!m_openRetry.Due\(name, GetTickCount64\(\)\)\) return false/);
  assert.match(consumer,/m_openRetry.Failed\(name, GetTickCount64\(\)\)/);
  assert.match(consumer,/m_texture = tex; m_mutex = mutex; m_openRetry.Reset\(\)/);
});


test('named capture rejects unsafe mutex results before reporting successful output',()=>{
  const consumer=read('Native/RemoteIdd/NamedFrameConsumer.cpp');
  assert.match(consumer,/hr != static_cast<HRESULT>\(WAIT_TIMEOUT\)\) RejectTexture\(\)/);
  assert.match(consumer,/m_rejectedTexture.empty\(\)[^]*?FrameTextureNameView\(frame, m_ns\) == std::string_view\(m_rejectedTexture\)/);
  assert.match(consumer,/bool NamedFrameConsumer::Release\(\)[^]*?ReleaseSync\(0\) == S_OK\) return true;[^]*?RejectTexture\(\);[^]*?return false/);
  assert.match(read('Native/RemoteIdd/NamedCaptureWorker.cpp'),/described && result == S_OK && m_channel.SignalReady/);
});


test('qualification producer invalidates fatal mutex failures and failed publications in the admission section',()=>{
  const worker=read('Native/RemoteIdd/NamedCaptureWorker.cpp');
  assert.match(worker,/hr != static_cast<HRESULT>\(WAIT_TIMEOUT\)\) Invalidate\(\)/);
  assert.match(worker,/m_admission.WithChannel[^]*?m_channel.Publish[^]*?const bool ready = described && result == S_OK && m_channel.SignalReady\(\);[^]*?if \(!ready\) Invalidate\(\);[^]*?return ready/);
});


test('contended final compositor frames retry only from a private admitted channel-bound copy',()=>{
  const worker=read('Native/RemoteIdd/NamedCaptureWorker.cpp');
  const driver=read('Native/RemoteIdd/Driver.cpp');
  assert.match(worker,/StagePending[^]*?D3D11_TEXTURE2D_DESC scratch\{\}[^]*?scratch.Usage = D3D11_USAGE_DEFAULT;[^]*?WithChannel\(0, channel,[^]*?CopyResource\(m_pending.Get\(\), source\)/);
  assert.match(worker,/void NamedCaptureWorker::Invalidate\(\)\s*\{\s*DiscardPending\(\)/);
  assert.match(worker,/!pendingChannel.empty\(\) && pendingChannel != std::string_view\(grant.Channel, 32\)/);
  assert.match(worker,/else if \(pendingChannel.empty\(\) && !StagePending/);
  assert.match(driver,/if \(hr == E_PENDING\)\s*\{[^]*?m_named->RetryPending\(\);/);
  assert.match(read('Native/RemoteIdd/DeferredCaptureFrame.h'),/128ull \* 1024 \* 1024/);
});


test('initial named-frame acquisition retries without consuming frames or extending the original wait budget',()=>{
  const consumer=read('Native/RemoteIdd/NamedFrameConsumer.cpp');
  const startup=consumer.slice(consumer.indexOf('bool NamedFrameConsumer::AcquireInitial'),consumer.indexOf('void NamedFrameConsumer::RejectTexture'));
  assert.match(startup,/WaitFrame\(0\)[^]*?state == Wait::Error[^]*?Acquire\(0, texture, info, false\)/);
  assert.match(startup,/NamedFrameWaitSlice\(started, GetTickCount64\(\), timeout\)[^]*?Sleep\(slice\);[^]*?NamedFrameWaitSlice\(started, GetTickCount64\(\), timeout\)/);
});


test('qualification capture uses the OS committed mode and fences deferred submissions by connector mode epoch',()=>{
  const driver=read('Native/RemoteIdd/Driver.cpp');
  const worker=read('Native/RemoteIdd/NamedCaptureWorker.cpp');
  const admission=read('Native/RemoteIdd/CaptureAdmission.h');
  assert.match(driver,/EvtAdapterCommitModes\(IDDCX_ADAPTER adapter[^]*?IDDCX_PATH_FLAGS_ACTIVE[^]*?MakeCommittedCaptureMode[^]*?CommitMonitorModes/);
  assert.match(driver,/const auto captureMode = m_named \? m_named->Poll\(\) : CaptureModeSnapshot\{\};[^]*?IddCxSwapChainReleaseAndAcquireBuffer[^]*?m_named->Publish\(src.Get\(\), md.PresentDisplayQPCTime, captureMode\)/);
  assert.match(admission,/CommitMonitorModes[^]*?unique_lock[^]*?\+\+current.Epoch;[^]*?SetMonitorReady\(i, false\)/);
  assert.match(worker,/mode.Epoch != m_modeEpoch[^]*?Invalidate\(\)/);
  assert.match(worker,/WithChannel\(0, channel, mode.Epoch,[^]*?CopyResource\(m_pending.Get\(\), source\)/);
  assert.match(worker,/WithChannel\(0, std::string_view\(grant.Channel, 32\), mode.Epoch,[^]*?m_channel.Publish\(qpc, mode.Mode.RefreshNumer, mode.Mode.RefreshDenom\)/);
});


test('both native monitors retain swapchains, but only the primary exports admitted frames',()=>{
  const driver=read('Native/RemoteIdd/Driver.cpp');
  const ctor=driver.slice(driver.indexOf('SwapChainProcessor::SwapChainProcessor('),driver.indexOf('SwapChainProcessor::~SwapChainProcessor'));
  assert.match(ctor,/if \(connectorIndex == 0\)[^]*?m_named.emplace[^]*?m_terminate = CreateEventW[^]*?CreateThread/);
  const loop=driver.slice(driver.indexOf('SwapChainProcessor::Exit SwapChainProcessor::RunCore'),driver.indexOf('static NTSTATUS ArriveMonitor'));
  assert.match(loop,/IddCxSwapChainSetDevice[^]*?IddCxSwapChainReleaseAndAcquireBuffer[^]*?if \(m_named\)[^]*?m_named->Publish[^]*?IddCxSwapChainFinishedProcessingFrame/);
  assert.match(driver,/IddCxMonitorArrival/);
  assert.match(driver,/BuildHorizontalLayout/);
  const grant=read('Native/RemoteIdd/CaptureAdmission.h');
  assert.match(grant,/char Channel\[32\] = \{\};[^]*?sizeof\(CaptureAdmission\) == 64/);
  assert.match(grant,/monitor == 0 && !\(m_retired.load\(\) & 1u\) && action\(grant\)/);
  assert.match(grant,/request.Version != kChannelReplacementVersion \|\| request.Reserved/);
  assert.match(driver,/IOCTL_REMOTEIDD_QUERY_MONITOR_TARGET && !inputLength[^]*?constexpr uint32_t index = 0/);
});

test('named GPU transport admits only the primary connector and native topology owns its capacity',()=>{
  const contract=read('Native/RemoteIdd/NamedFrameContract.h');
  const consumer=read('Native/RemoteIdd/NamedFrameConsumer.cpp');
  const publisher=read('Native/RemoteIdd/NamedFramePublisher.cpp');
  const topology=read('Native/RemoteIdd/MonitorLayout.h');
  assert.match(contract,/kPrimaryCaptureConnector = 0/);
  assert.match(consumer,/MonitorIndex != kPrimaryCaptureConnector/);
  assert.match(publisher,/MonitorIndex = kPrimaryCaptureConnector/);
  assert.match(publisher,/NamedFramePublisher::OpenProvisioned\(/);
  assert.doesNotMatch(publisher,/NamedFramePublisher::Open\(|NamedFramePublisher::SetTexture\(/);
  assert.match(topology,/kMonitorCapacity = 2/);
  assert.match(read('Native/RemoteIdd/CaptureAdmission.h'),/monitors > kMonitorCapacity/);
});

test('native monitor state does not retain unused streaming target metadata',()=>{
  const driver=read('Native/RemoteIdd/Driver.cpp');
  const native=driver.slice(driver.indexOf('struct MonitorState'),driver.indexOf('struct DeviceState'));
  assert.doesNotMatch(native,/CaptureMonitorTarget|RenderAdapter/);
  assert.match(driver,/CaptureMonitorTarget PrimaryTarget\{\};/);
  assert.match(driver,/if \(index == 0\)[^]*?state.PrimaryTarget =/);
  assert.match(driver,/if \(mc->ConnectorIndex == 0\)[^]*?state.PrimaryRenderAdapter = in->RenderAdapterLuid/);
  assert.match(driver,/if \(mc->Owner && mc->ConnectorIndex == 0\)[^]*?state.PrimaryRenderAdapter = \{\}/);
  assert.doesNotMatch(driver,/Monitors\[[^\]]+\]\.(?:Target|RenderAdapter)/);
});


test('unchanged provider topology requests do not overwrite native display placement',()=>{
  const driver=read('Native/RemoteIdd/Driver.cpp');
  const apply=driver.slice(driver.indexOf('static NTSTATUS ApplySeatModeLocked'),driver.indexOf('static NTSTATUS ApplySeatMode(DeviceState'));
  assert.match(apply,/SubmittedLayout\.Matches\(geometry, kConfiguredMonitors\)\) return STATUS_SUCCESS;\s*state\.SubmittedLayout\.Clear\(\)/);
  assert.match(apply,/IddCxAdapterDisplayConfigUpdate\(refs.Adapter, &upd\);\s*if \(NT_SUCCESS\(st\)\) state\.SubmittedLayout\.Remember/);
  assert.match(driver,/ConfigGuard guard\(state.ConfigLock\);\s*state\.SubmittedLayout\.Clear\(\);\s*IDDCX_MONITOR arrived/);
});


test('provider mode notification shares the exact interface with retained admission',()=>{
  const provider=read('Native/RemoteIdd/Provider/RdsProvider.cpp');
  assert.match(provider,/if \(len > 32768\) return HRESULT_FROM_WIN32\(ERROR_INVALID_DATA\)/);
  assert.match(provider,/firstEnd == list.get\(\) \|\| firstEnd == end \|\| firstEnd \+ 1 == end \|\| firstEnd\[1\] != L'\\0'/);
  assert.match(provider,/CreateFileW\(list.get\(\), GENERIC_WRITE, FILE_SHARE_READ \| FILE_SHARE_WRITE,/);
  assert.match(read('Core/Helpers/RemoteIddAdmission.cs'),/CreateFileW\(path, 0xC0000000, 3,/);
});

test('Apollo pairing persistence never reads or restores a retired TV-client backup',()=>{
  const manager=read('Services/Sunshine/SunshineManager.cs');
  assert.doesNotMatch(manager,/TvClients|webrtc_tv_clients/);
  assert.match(manager,/RestoreStateBackup\(\)/);
  assert.match(manager,/MirrorStateToBackup\(force: true\)/);
  // Keep the exclusion so an old template cannot leak another account's pairing material.
  assert.match(read('Core/Api/StreamSessionService.cs'),/webrtc_tv_clients\.json/);
});

test('Apollo reserves saved alternative transport allocations but cannot activate an unavailable server',()=>{
  const ports=read('Core/Api/SunshinePorts.cs');
  assert.match(ports,/s\.StreamProtocol is StreamProtocol\.WebRtc or StreamProtocol\.Both/);
  assert.match(ports,/s\.WebRtcPort is >= 1024 and <= 65535/);
  assert.match(ports,/s\.WebRtcMediaPortMax >= s\.WebRtcMediaPortMin && s\.WebRtcMediaPortMax <= 65535/);
  assert.match(ports,/if \(s\.StreamProtocol != StreamProtocol\.Moonlight\)/);
  assert.doesNotMatch(read('Core/Helpers/StreamingFirewall.cs'),/session\.WebRtc|Add\(" WebRTC/);
  assert.match(ports,/s\.SunshineStreamPort is < MinBasePort or > MaxBasePort/);
  assert.match(ports,/FindConflict\(probe, existing\) is null\) return new\(port\)/);
  assert.match(ports,/throw new InvalidOperationException\("No free Apollo base port/);
  const service=read('Core/Api/StreamSessionService.cs');
  assert.match(service,/StreamProtocol\s*= d\.StreamProtocol \?\? StreamProtocol\.Moonlight/);
  for (const field of ['WebRtcPort','WebRtcMediaPortMin','WebRtcMediaPortMax']) {
    assert.match(service,new RegExp(`${field}: s\\.${field}`));
    assert.match(service,new RegExp(`${field}\\s*= d\\.${field}`));
    assert.match(service,new RegExp(`int ${field} = 0`));
  }
  assert.match(read('Core/Api/SessionEndpoints.cs'),/SunshineSupportsWebRtc: false/);
  const ui=read('Core/wwwroot/app.js');
  assert.doesNotMatch(ui,/sess-webrtc|clientsWebRtc|sunshineSupportsWebRtc/);
  assert.match(ui,/latest\.streamProtocol !== 'Moonlight' &&\s*!await ask\(t\('proto\.apolloConvert'\)/);
  assert.doesNotMatch(read('Core/wwwroot/index.html'),/sess-webrtc|sess-proto-/);
});

test('explicit protocol conversion and composite edits retain process ownership and validate before mutation',()=>{
  const service=read('Core/Api/StreamSessionService.cs');
  const convert=service.slice(service.indexOf('public StreamSession SetStreamProtocol'),service.indexOf('public SuggestedPortsResponse SuggestPorts'));
  assert.match(convert,/lock \(session\.LifecycleLock\)/);
  assert.match(convert,/_sunshine\.ContainsKey\(id\)/);
  assert.match(convert,/SunshinePorts\.ValidateConfiguration\(candidate\) \?\?[\s\S]*SunshinePorts\.FindConflict\(candidate, _sessions\.Values\);[\s\S]*RemoveFirewallRule\(id\);\s*session\.StreamProtocol = protocol;/);
  assert.doesNotMatch(convert,/AddFirewallRule|RelaunchSunshine/);
  const composite=read('Core/Api/StreamSessionService.Composite.cs');
  const edit=composite.slice(composite.indexOf('public StreamSession UpdateComposite'),composite.indexOf('private (List<CompositeSlot>'));
  assert.match(edit,/lock \(session\.LifecycleLock\)/);
  assert.match(edit,/_sunshine\.ContainsKey\(id\)/);
  assert.match(edit,/EnsurePortsAvailable\(candidate, _sessions\.Values\);[\s\S]*session\.Name\s*= candidate\.Name/);
  assert.doesNotMatch(edit,/_sunshine\.TryRemove/);
  const update=service.slice(service.indexOf('public StreamSession UpdateConfig'),service.indexOf('// ── CONTROL'));
  assert.match(update,/var executable = ResolveExePath\(sunshineExePath\);[\s\S]*Stop\(id\)/);
  assert.doesNotMatch(update,/Directory\.Delete|AddFirewallRule/);
});

test('retired Apollo managers cannot mirror pairing state after instance replacement',()=>{
  const manager=read('Services/Sunshine/SunshineManager.cs');
  const stop=manager.slice(manager.indexOf('public void Stop()'),manager.indexOf('public void FlushStateMirror()'));
  assert.match(stop,/lock \(_processLock\)[\s\S]*lock \(_mirrorLock\)[\s\S]*if \(!_retired\)[\s\S]*MirrorStateToBackup\(force: true\);\s*_retired = true;/);
  assert.match(manager,/private void MirrorStateToBackupIfStale\(\)[\s\S]*?lock \(_mirrorLock\)\s*\{\s*if \(_retired\) return;/);
  assert.match(manager,/private void MirrorStateToBackup\(bool force = false\)[\s\S]*?lock \(_mirrorLock\)\s*\{\s*if \(_retired\) return;/);
  assert.match(read('Core/Api/StreamSessionService.cs'),/!ReferenceEquals\(current, mgr\)\) return;\s*mgr\.FlushStateMirror\(\)/);
});

test('restart retains transitional ownership and validates all configured ports before launching',()=>{
  const service=read('Core/Api/StreamSessionService.cs');
  assert.match(service,/session\.State\s*= cleanupFailed \? SessionState\.Error :\s*restarting \? SessionState\.Stopping : SessionState\.Stopped/);
  const start=service.slice(service.indexOf('public void Start(Guid id)'),service.indexOf('public StreamSession SetStreamProtocol'));
  assert.match(start,/session\.CaptureAdmission is not null \|\| session\.FreeRdpPid != 0/);
  assert.match(start,/EnsurePortsAvailable\(session, _sessions\.Values\);\s*session\.State\s*= SessionState\.Starting/);
  const launch=service.slice(service.indexOf('private void DoStartLocked'),service.indexOf('private void StartLocal'));
  assert.match(launch,/EnsurePortsAvailable\(session, _sessions\.Values\);[\s\S]*ApolloPayload\.ValidateTemplate/);
  assert.match(service,/private bool StartStillWanted[\s\S]*?ReferenceEquals\(registered, session\)/);
  assert.match(read('Core/Api/StreamSessionService.Capture.cs'),/EnsurePortsAvailable\(session, _sessions\.Values\)/);
});

test('Apollo management bounds queue, login and response work and rejects malformed success data',()=>{
  const proxy=read('Core/Api/SunshineProxy.cs');
  assert.match(proxy,/MaximumResponseBytes = 8 \* 1024 \* 1024/);
  assert.match(proxy,/deadline.CancelAfter\(RequestBudget\);[\s\S]*await gate.WaitAsync\(deadline.Token\)/);
  assert.match(proxy,/MaxResponseContentBufferSize = MaximumResponseBytes/);
  assert.match(proxy,/PostAsync\([\s\S]*?deadline.Token\)/);
  assert.match(proxy,/SendAsync\(req, HttpCompletionOption.ResponseContentRead, deadline.Token\)/);
  assert.match(proxy,/finally \{ if \(entered\) gate.Release\(\); \}/);
  assert.match(proxy,/target.AbsolutePath.StartsWith\("\/api\/"/);
  assert.match(proxy,/doc.RootElement.ValueKind == JsonValueKind.Object/);
  assert.match(proxy,/resp.IsSuccessStatusCode && parsed is null\) return \(502, null\)/);
  const endpoints=read('Core/Api/SessionEndpoints.cs');
  assert.match(endpoints,/"\/api\/pin", payload, ct\)/);
  assert.match(endpoints,/"\/api\/clients\/list", ct: ct\)/);
  assert.match(endpoints,/"\/api\/clients\/unpair", new \{ uuid \}, ct\)/);
  assert.match(endpoints,/"\/api\/clients\/unpair-all", ct: ct\)/);
  assert.match(endpoints,/item.ValueKind != System.Text.Json.JsonValueKind.Object[\s\S]*?statusCode: 502/);
});

test('serialized session persistence takes its membership snapshot inside the save lock',()=>{
  const service=read('Core/Api/StreamSessionService.cs');
  const save=service.slice(service.indexOf('private void SaveSessions()'),service.indexOf('private void LoadSessions()'));
  assert.match(save,/lock \(_saveLock\)\s*\{\s*var data = _sessions.Values.Select[\s\S]*?SecureFile.WriteAllText\(SessionsFile, JsonSerializer.Serialize\(data, JsonOpts\)\)/);
});


test('pending WebRTC reservation edits never authorize an unavailable transport',()=>{
  const ports=read('Core/Api/SunshinePorts.cs');
  const service=read('Core/Api/StreamSessionService.cs');
  const endpoint=read('Core/Api/SessionEndpoints.cs');
  assert.match(ports,/"reserved WebRTC discovery", Shared: true/);
  assert.match(ports,/a\.Shared && b\.Shared && a\.Range == b\.Range/);
  assert.match(ports,/if \(Collide\(claims\[i\], claims\[j\]\)\)/);
  assert.match(ports,/public static string\? Validate\(StreamSession s\)[\s\S]*if \(s\.StreamProtocol != StreamProtocol\.Moonlight\)/);
  const convert=service.slice(service.indexOf('public StreamSession SetStreamProtocol'),service.indexOf('public SuggestedPortsResponse SuggestPorts'));
  for (const field of ['WebRtcPort','WebRtcMediaPortMin','WebRtcMediaPortMax']) {
    assert.match(convert,new RegExp(`session\\.${field} = candidate\\.${field};`));
    assert.match(endpoint,new RegExp(`int\\? ${field} = null`));
  }
  assert.doesNotMatch(convert,/AddFirewallRule|RelaunchSunshine|Start\(id\)/);
});


test('pending protocol dialog saves only transport reservations and cannot start sessions',()=>{
  const ui=read('Core/wwwroot/app.js');
  const dialog=ui.slice(ui.indexOf('let protocolSessionId'),ui.indexOf('// ── Mandos físicos de una sesión'));
  assert.match(dialog,/!\['Created', 'Stopped', 'Error'\]\.includes\(session.state\)/);
  assert.match(dialog,/session.composite/);
  assert.match(dialog,/if \(protocol !== 'Moonlight'\)/);
  assert.match(dialog,/Number.isInteger\(p\)/);
  assert.match(dialog,/ports\[1\] > ports\[2\]/);
  assert.match(dialog,/api\('PUT', `\/api\/sessions\/\$\{id\}\/protocol`, body\)/);
  assert.doesNotMatch(dialog,/restartSession|startSession|\/config|\/start|\/restart/);
  const html=read('Core/wwwroot/index.html');
  assert.match(html,/id="protocol-modal"/);
  assert.match(html,/onsubmit="saveProtocol\(event\)"/);
  assert.match(html,/value="WebRtc" data-i18n="proto.pendingWebRtc"/);
});


test('protocol reservation form rejects bad input and submits only the requested allocation',async()=>{
  const vm=require('node:vm');
  const ui=read('Core/wwwroot/app.js');
  const dialog=ui.slice(ui.indexOf('let protocolSessionId'),ui.indexOf('// ── Mandos físicos de una sesión'));
  const elements=new Map();
  const byId=id=>{
    if (!elements.has(id)) elements.set(id,{value:'',valueAsNumber:NaN,classList:{add(){},remove(){}},focus(){}});
    return elements.get(id);
  };
  const calls=[];
  const ctx=vm.createContext({byId, sessions:[{id:'seat',state:'Created',streamProtocol:'WebRtc',webRtcPort:8000,webRtcMediaPortMin:40000,webRtcMediaPortMax:40019}],
    t:k=>k, show(){},hide(){},toast(){},async loadSessions(){},
    api:async (...args)=>{calls.push(args);return {ok:true};}});
  vm.runInContext(dialog,ctx);
  ctx.openProtocolModal('seat');
  assert.equal(byId('protocol-mode').value,'WebRtc');
  assert.equal(byId('protocol-port').value,8000);
  byId('protocol-port').valueAsNumber=8000;
  byId('protocol-media-min').valueAsNumber=40019;
  byId('protocol-media-max').valueAsNumber=40000;
  const event={preventDefault(){}};
  await ctx.saveProtocol(event);
  assert.equal(calls.length,0);
  byId('protocol-media-min').valueAsNumber=40000;
  byId('protocol-media-max').valueAsNumber=40019;
  await ctx.saveProtocol(event);
  assert.deepEqual(JSON.parse(JSON.stringify(calls)),[['PUT','/api/sessions/seat/protocol',{protocol:'WebRtc',webRtcPort:8000,webRtcMediaPortMin:40000,webRtcMediaPortMax:40019}]]);
  ctx.openProtocolModal('seat');
  byId('protocol-mode').value='Moonlight';
  ctx.updateProtocolFields();
  assert.equal(byId('protocol-port').disabled,true);
  await ctx.saveProtocol(event);
  assert.deepEqual(JSON.parse(JSON.stringify(calls[1])),['PUT','/api/sessions/seat/protocol',{protocol:'Moonlight'}]);
});

test('session cards distinguish saved alternative reservations from native access',()=>{
  const vm=require('node:vm');
  const ui=read('Core/wwwroot/app.js');
  const source=ui.slice(ui.indexOf('function protocolChips('),ui.indexOf('// Una sesión: miniatura'));
  const ctx=vm.createContext({t:k=>k, uiIcon:k=>`[${k}]`, esc:v=>String(v).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('"','&quot;')});
  vm.runInContext(source,ctx);
  const saved={sunshineStreamPort:47989,webRtcPort:8000,webRtcMediaPortMin:40000,webRtcMediaPortMax:40019};
  const native=ctx.protocolChips({...saved,streamProtocol:'Moonlight'});
  assert.match(native,/chip-moonlight.*Moonlight \/ Artemis.*47989/);
  assert.doesNotMatch(native,/8000|pending/);
  const web=ctx.protocolChips({...saved,streamProtocol:'WebRtc'});
  assert.match(web,/chip-protocol-pending.*proto.pendingHint.*proto.pendingWebRtc/);
  assert.match(web,/8000.*40000.*40019/);
  assert.doesNotMatch(web,/47989|chip-moonlight|onclick|href=/);
  const both=ctx.protocolChips({...saved,streamProtocol:'Both'});
  assert.match(both,/proto.pendingBoth.*47989.*8000.*40000.*40019/);
  assert.doesNotMatch(both,/chip-moonlight|onclick|href=/);
  const invalid=ctx.protocolChips({...saved,streamProtocol:'WebRtc',webRtcPort:'<img>',webRtcMediaPortMin:40020});
  assert.match(invalid,/proto.pendingWebRtc/);
  assert.doesNotMatch(invalid,/img|40020|40019/);
  assert.equal(ctx.protocolChips({...saved,streamProtocol:'Unknown'}),'');
  assert.match(ui,/const protos = protocolChips\(s\)/);
});
