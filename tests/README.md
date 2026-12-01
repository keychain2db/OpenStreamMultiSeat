# Localization validation

The tests do not install or start OpenStreamMS, drivers, Windows services, or
streaming sessions. Run from the repository root.

```powershell
node --test tests/i18n.test.cjs
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o Core/Installer/publish
node tests/verify-package.cjs
```

`verify-package.cjs` checks the complete copied `wwwroot` file inventory and
byte content against the source for both build and publish directories.
Missing, changed or obsolete extra assets fail qualification. Use clean build
and publish directories to avoid stale files. The four required UI pages must
exist in the source tree and contain nonblank content after HTML comments are
removed. Their literal, quoted root-relative script and link references must
resolve to nonempty source assets; referenced JavaScript and CSS cannot be
whitespace-only. This catches empty matching source/output copies. This is not a general
HTML parser and does not validate dynamically generated URLs or browser loading.
`node --test tests/web-assets.test.cjs`
exercises this check with inert temporary files; it does not build an installer.

The package check also verifies the staged Apollo manifest's minimum inventory
(executable, license, default applications and web assets), exact declared file
paths and SHA-256 digests. It rejects undeclared files and non-regular entries.
`node --test tests/apollo-package.test.cjs` exercises this with inert files only.
This is an offline consistency check, not a substitute for Windows runtime
validation, signature verification or authentic upstream build provenance.

`i18n.test.cjs` checks every dictionary, the effective original values at source
commit `79a032e5d00efb37bb53a71991408acbd94c3a11`, placeholders, safe HTML,
asynchronous startup, storage, races, English fallback and error recovery.
The reconstructed import also has a separate 22-catalog comparison against
its post-extraction baseline `b80c9d9f6b65e5f97de13b0c0846c7a8f72c1947`.
`fixtures/imported-locale-values.json` records the original shared key list,
explicit migration exclusions and SHA-256 of the UTF-8 JSON serialization of
sorted `[key, value]` pairs for each original catalog. This check runs without
Git metadata in source archives. Update the fixture only from an independently
reviewed baseline, never from the current translations merely to make tests pass.
It does not replace the unavailable pre-extraction fixture; a failure of the
original historical test is still reported.

If the reconstructed repository does not contain the historical commit, use
an independently obtained complete local upstream Git checkout as the source
of that exact object (the checkout's current branch need not be the original
revision). For example:

```powershell
$env:I18N_HISTORY_ROOT = 'C:/path/to/authentic-upstream-checkout'
node --test tests/i18n.test.cjs
```

```sh
I18N_HISTORY_ROOT=/path/to/authentic-upstream-checkout node --test tests/i18n.test.cjs
```

The historical comparison still reads the fixed commit and file, not HEAD or
working-tree content, and ignores Git replacement objects. An unavailable
object in the selected repository is a test failure, not a reason to fall
back to current translations or the imported digest. Use a complete local
repository, not a partial clone; the test does not request a fetch or merge.
The upstream source is available for inspection at
<https://github.com/OpenstreamCo/OpenStreamMultiSeat/blob/79a032e5d00efb37bb53a71991408acbd94c3a11/Core/wwwroot/i18n.js>.
A public file page does not itself supply a local Git object.

Browser tests require the `playwright` Node package and default to installed Microsoft
Edge. Use an existing package installation via `NODE_PATH` if appropriate.
To qualify another installed Chromium-based browser, set `I18N_BROWSER_EXECUTABLE`
to its executable path. This changes only the test browser, not the application.

```powershell
node tests/i18n-browser.cjs
$env:I18N_WEB_ROOT = (Resolve-Path Core/Installer/publish/wwwroot).Path
$env:I18N_TEST_OUTPUT = 'C:/path/to/test-results'
node tests/i18n-browser.cjs
```

All API requests in this suite are intercepted. The suite checks all 22
languages on Login, Setup and Dashboard, language persistence, open session/seat
forms, preservation of unsaved fields, errors, fallback and Russian action labels
at 375/720/1280 pixels in light/dark themes. Driver dialogs also check localized
progress/success/failure log rendering, live language changes, preserved technical
details and safe text rendering. Driver API calls must remain GET-only; no driver
is installed or removed. Screenshots and JSON results are saved. The result file
also records completed checks and caught failures, including missing Playwright
and failure to start the local fixture server. The output directory must be
writable; abrupt process termination cannot guarantee a report.

For real ASP.NET static-file and public-path checks, generate a separate host
outside the product source tree:

```powershell
./tests/prepare-validation-host.ps1 -OutputDirectory C:/path/to/validation-host
dotnet build C:/path/to/validation-host/ValidationHost.csproj -c Release
dotnet C:/path/to/validation-host/bin/Release/net10.0/ValidationHost.dll C:/path/to/publish/wwwroot http://127.0.0.1:51972
```

This host compiles the current `IsPublicPath` method extracted from `Program.cs`
and the actual `TrayText.cs`, but links no streaming/system code. In another shell:

```powershell
node tests/verify-http.cjs http://127.0.0.1:51972
$env:I18N_BASE_URL = 'http://127.0.0.1:51972'
node tests/i18n-browser.cjs
dotnet C:/path/to/validation-host/bin/Release/net10.0/ValidationHost.dll --tray-test ru-RU
```

The validation cookie is test-only. This host does not validate real accounts,
register services, or reproduce the complete application's authentication flow.
`--tray-test` checks all tray dictionaries, format arguments, Windows language
detection and fallback; it does not test the real notification icon or service.

`preview-server.cjs <published-wwwroot> [port]` is an optional visual preview with
inert session and device fixtures. All write API calls fail without side effects.
It is not an integration test of Windows, RDP, devices or streaming.

Full installation, uninstallation, tray integration and driver behavior must be
tested separately in an explicitly permitted disposable Windows VM.

## Windows managed test evidence

The source-validation workflow runs the managed tests with
`RemoteIddQualification=false` and `RemoteIddQualification=true` in separate
Windows jobs. Each retains its TRX result as a distinct, 14-day workflow
artifact (`managed-tests-qualification-false` or
`managed-tests-qualification-true`). The upload runs after test failures as well
as successes unless the job is cancelled; the test step's exit status still
controls its outcome. A missing TRX (for example, after a compilation failure)
causes artifact upload to fail rather than suggesting a report exists. Inspect
that job's console output in this case. These are test evidence artifacts, not
installer releases or proof of Windows driver or hardware qualification.

For an offline/local Windows review, use the same Node.js runtime as the
portable tests, with the .NET 10 SDK and project dependencies available. Run
from the source checkout and choose a **new** results directory outside it:

```powershell
$results = Join-Path $env:TEMP ('osms-managed-' + [Guid]::NewGuid().ToString('N'))
node tests/run-managed-qualification.cjs $results
```

The runner records `dotnet --info`, Git revision and dirty status initially
and before and after each configuration, separate console logs and TRX reports for
both qualification values, and `summary.json` with exact command arguments,
exit codes and evidence availability. Each configuration uses its own `build/`
artifact root via `dotnet test --artifacts-path` (supported by .NET 8 and later),
so build and intermediate outputs are not shared between the two invocations.
These directories may be large; retain locally and review before sharing.
Both configurations are attempted after
successful SDK discovery, even when the first test command fails. It refuses
existing result directories and returns nonzero for a failed command or
missing/empty report, or missing, dirty or inconsistent Git provenance at any
recorded boundary. Dirty-status checks explicitly include untracked files and
submodule changes regardless of Git status preferences. Each checkpoint
requires the source directory to match the Git worktree root (resolving filesystem aliases), not an enclosing
repository. Reports from both configurations are retained even when
source checkpoints fail. An absent SDK leaves both configurations explicitly
unexecuted. No product installation, workflow dispatch or publishing occurs.
This does not enforce a specific SDK version, validate TRX XML or test counts,
or establish upstream authenticity. Source checkpoints do not detect
transient changes between checks or changes to ignored files; review report
contents, failures, skips and source provenance before declaring qualification.
Use a clean checkout and avoid concurrent changes. Forced interruption or disk
failure can leave partial evidence. The runner does not impose a deadline.
`node --test tests/managed-qualification.test.cjs` exercises the runner with
inert process fixtures and temporary Git repositories, not actual managed tests.

## Portable native contract tests (Linux)

Run the same nine RemoteIdd contract programs as the independent native CI
job, using either locally installed compiler:

```sh
CXX=g++ bash tests/run-native-contracts.sh
CXX=clang++ bash tests/run-native-contracts.sh
```

The runner enables assertions, warnings as errors, AddressSanitizer and
UndefinedBehaviorSanitizer, and sends TERM after 30 seconds and KILL five seconds later if needed.
Assertion-based contract sources also reject compilation with NDEBUG defined.
The committed-mode fixture checks exact fractional refresh rates and atomic rejection.
It uses a temporary build directory, continues independent contracts after a
compile or execution failure, prints a summary, and returns nonzero if any fail.
Run `bash tests/test-native-runner.sh` to check the runner with inert compiler
and timeout fixtures.
It requires Linux Bash, GNU coreutils and the selected compiler with sanitizer
runtime support. It does not build or install the Windows driver, provider or
Apollo, access a real display, or qualify actual session isolation. The native
CI matrix runs independently of the dashboard tests so a localization failure
cannot prevent native validation.

## Standalone portable native contracts (Windows or Linux)

The same nine contracts can be built using CMake 3.20 or newer without the
Windows Driver Kit, driver build, .NET SDK, Apollo or a graphics device:

```sh
cmake -S Native/RemoteIdd/test -B /path/to/contract-build
cmake --build /path/to/contract-build --config Release
ctest --test-dir /path/to/contract-build -C Release --output-on-failure --no-tests=error
```

For a Visual Studio generator, select `-A x64` at configure time. For a
single-configuration generator, set `-DCMAKE_BUILD_TYPE=Release` at configure
time. Assertions remain enabled in all configurations; each test has a
30-second CTest timeout. The standalone Windows CI job is independent of the
WDK build job and checks that all nine required contracts are registered and
not explicitly disabled, skippable or configured to override process exit
status before running CTest. On a local build,
run `ctest --test-dir /path/to/contract-build -C Release --show-only=json-v1`
and pipe its successful JSON output to `node tests/verify-osms-test-inventory.cjs`.
The portable Node tests also check that the CMake, Linux and Windows batch
registries agree with the required inventory. Update all registries when
adding a required contract. The Linux shell runner remains the sanitizer-enabled default;
this CMake project does not enable sanitizers automatically. These tests
qualify portable logic only, not Windows device or streaming behavior.

## Cross-repository RemoteIdd source parity

When both source trees are available, run this read-only check from OpenStreamMS
before qualifying or packaging a paired Apollo build:

```sh
node tests/verify-remoteidd-contracts.cjs /path/to/Apollo
```

The three shared headers (`NamedFrameContract.h`, `NamedFrameSlot.h`, and
`NamedTextureName.h`) must match, allowing Git checkout CRLF/LF differences.
The command reports all missing and mismatched headers and exits nonzero on
failure. It does not fetch, modify, or synchronize repositories. The portable
Node suite tests the verifier with inert source fixtures; a real parity check
requires both source trees. Matching header text is a prerequisite for source
consistency, not a substitute for binary ABI, Windows, or streaming tests.

## Paired portable native qualification (Linux)

With both local source trees available, the paired runner combines the source
parity check, the existing OpenStreamMS native runner and Apollo's independent
CMake contracts in Debug and Release:

```sh
CXX=g++ bash tests/run-paired-native-contracts.sh /path/to/Apollo
CXX=clang++ bash tests/run-paired-native-contracts.sh /path/to/Apollo
```

Use Linux Bash, GNU coreutils, Node.js, CMake 3.20 or newer and GCC or Clang
with sanitizer runtime support. Both Apollo configurations use ASan/UBSan,
warnings as errors and the existing assertion and CTest timeout settings.
The runner uses fresh temporary build directories, rejects empty CTest runs,
requires both named Apollo contract registrations with runnable commands and
no disable/skip or process-result override settings, reports all four independent stages and exits
nonzero on any failure. Additional registered tests are permitted. A failed
configure, build or inventory check prevents subsequent steps for that configuration only.
It does not fetch sources, build the full applications or establish runtime
compatibility. Run `bash tests/test-paired-native-runner.sh` for inert runner
control-flow fixtures; these do not require an Apollo checkout.

## Apollo dependency provenance preflight (full builds)

Before attempting a full Apollo build from a recovered source checkout, run:

```sh
node tests/verify-apollo-dependency-pins.cjs /path/to/Apollo
```

This read-only check reports the committed HEAD, every top-level submodule
path and recorded gitlink object ID. It fails if a committed `.gitmodules`
path lacks its gitlink, a gitlink has no declaration, or metadata cannot be
read. It uses committed metadata rather than working-tree files or the index;
source archives alone cannot pass. Local Git replacement objects and lazy
fetching are disabled for these checks, including recursive dependencies.
It does not initialize submodules, fetch objects or verify upstream authenticity. By default
it checks metadata only. Once the pinned top-level checkouts are available, use:

```sh
node tests/verify-apollo-dependency-pins.cjs /path/to/Apollo --check-checkouts
```

This additional check requires each pinned path to be an independent local Git
checkout at the committed revision, with no tracked or non-ignored untracked
changes reported by Git. It rejects absent and redirected checkouts. To apply
these checks recursively, including each dependency's committed declarations and
gitlinks, use:

```sh
node tests/verify-apollo-dependency-pins.cjs /path/to/Apollo --check-recursive
```

The recursive mode permits leaf repositories without submodules and inspects
nested metadata only at the expected revision. It does not verify ignored files,
upstream authenticity or full build inputs. A successful result is necessary but
not sufficient for full-build provenance. Compare the revision and pins with
independently obtained upstream history before building.
Do not substitute branch tips for missing pins. Portable RemoteIdd contract
qualification remains independent of the full dependency tree.

The reconstructed Apollo iteration-81 tree has 17 declarations and no gitlinks.
The preflight therefore fails as expected until authentic pin metadata is
recovered. The pinned original WebRTC source is a separate prerequisite; see
`docs/alternative-streaming-qualification.md`.

## Apollo archive import comparison (offline)

The staged payload has a separately specified build base:
`adc5c5a0bd80831ce495434bb16aee2cd4175fb8` (see
`Core/Installer/Stage-Apollo.ps1`, `Core/Helpers/ApolloPayload.cs` and
`THIRD_PARTY_NOTICES.md`). Recover that exact commit and its dependency pins
for the reviewed build target. The [upstream commit page](https://github.com/ClassicOldSong/Apollo/commit/adc5c5a0bd80831ce495434bb16aee2cd4175fb8)
identifies the commit; it is not evidence that its objects are present locally.
The staging base is a useful explicit candidate for comparison, but is not
established as the original archive revision. Do not relabel the synthetic
import or the patched companion as that commit. The static build-base
consistency test in `tests/apollo-backend.test.cjs` checks the existing
staging, runtime, package verification and corresponding-source declarations;
it does not qualify a payload or establish source provenance.

When an independently obtained authentic Apollo checkout is available, compare
an explicit candidate commit with the synthetic original archive import:

```sh
node tests/compare-apollo-import.cjs /path/to/reconstructed-apollo /path/to/upstream-apollo <full-candidate-commit>
```

Use complete local SHA-1 Git repositories and Git with `--no-lazy-fetch`
support (tested with 2.47.3). No fetch, checkout or merge is performed. The
original import is fixed at `52f28c2c15e14c8f47d05626898c72895b5641b2`.
The JSON report compares committed non-gitlink paths, blob IDs and file modes,
listing missing, extra, changed and mode-only differences; candidate gitlinks
are listed separately. Replacement objects and uncommitted files are ignored.
Exit zero means only that the non-gitlink inventory matches exactly. Archive
extraction may have changed executable modes or file bytes, and distinct
commits can have identical non-gitlink inventories and different dependency
pins. Do not infer the original revision, authenticate a source, or select
pins solely from this comparison. After independently establishing the original
revision, use the existing recursive dependency verifier on its actual checkout.
`node --test tests/apollo-import.test.cjs` tests the comparison with inert Git
fixtures, including candidates with identical files but different gitlinks.

If the original commit is unknown but an independently obtained local history
is available, search the ancestry of an explicit full commit tip (not a moving
branch name), with a limit of 1–1000 commits:

```sh
node tests/compare-apollo-import.cjs /path/to/reconstructed-apollo /path/to/upstream-apollo <full-tip-commit> --search 1000
```

Search examines the selected tip and its reachable ancestors in Git traversal
order, with each distinct committed tree compared once. It reports every matching
commit and its gitlinks, even when several commits share a tree. The separate
`executableModeMatches` list reports identical paths and blobs differing only
in regular-file executable bits (not symlink or other type differences). It
is diagnostic only: these candidates do not count as exact matches or verify
any dependency pins. `truncated`
means the limit excluded older/unvisited commits; `shallow` means the checkout
has incomplete history. `complete` means neither condition was detected, not
that other refs were searched or upstream provenance was established. Exit zero
requires a complete scan with at least one exact match; a partial scan or no
match returns nonzero. No candidate is automatically selected, and no dependency
is fetched or initialized. Review all matches and independently establish the
original revision; a complete search of the reconstructed repository itself
cannot establish upstream identity. The limit bounds the number of commits,
not the overall elapsed runtime; existing per-command time and output limits
apply.
