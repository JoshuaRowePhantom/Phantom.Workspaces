# Test storage broker

This BCL-only .NET 8 core is test infrastructure, not a production dependency.
`TestStorageBroker.Shared` creates fixed, absolute scenario directories at
`<OS-temp>\Phantom.Workspaces.Tests\<binary-location-hash>\<ScenarioName>`.
It rejects checkout/build-output roots and reparse substitutions.

The binary key is SHA-256 of the canonical absolute test assembly/probe binary
LOCATION, case-folded on Windows, never its contents. Sixteen base64url
characters keep the directory compact (96 digest bits); `.binary` stores the
full digest and rejects a compact-key collision rather than sharing a namespace.
Ordinary application entry assemblies identify themselves. A generic host
(`dotnet`, `testhost`, `pwsh`, or VSTest) is never the namespace identity.
VSTest's actual assembly is resolved from its application dependency-file
location. If that is ambiguous, pass `hostBinaryLocation` to `ForCheckout` or
the constructor. PowerShell's importer accepts `-HostBinaryLocation`.

`CreateScope` creates the scenario directory directly: no random attempt
directory, isolation mode, run lock or cross-process coordination protocol.
Concurrent runs of the same scenario are unsupported. Different fixture inputs
use explicit meaningful scenario/child-role names, such as `InventoryPrimary`
and `InventorySibling`, or `source` and `destination` beneath an owned scope.
`TempDirectory` is a direct adapter with the same lifecycle; its default name
is the caller member and an explicit prefix argument is a fixed scenario name.

Acquisition strictly cleans the EXACT expected scenario path, then creates a
fresh directory BEFORE the test starts. Prior-run files, nested directories,
and empty containers from earlier layouts require no prior-process ownership
token. Only this canonical path beneath the validated external binary namespace
is authorized: there is no namespace/root sweep or cleanup of old `pwt`,
source-inventory, split, bin or artifacts fixtures.
Disposal strictly cleans the scenario AFTER SUCCESS. A failed, canceled, or
uncompleted scenario preserves its files for inspection and reports its exact
path. The next execution pre-cleans those failed-run contents. Before-clean failures block
the test body; success-cleanup failures surface unchanged and preserve remaining
data rather than retrying. Neither phase retries,
sleeps or suppresses errors. Owned Git readonly policy applies to both phases.
Links are unlinked, never traversed or used to normalize outside targets.

Use `RunScenario(name, body, policy)` or `RunScenarioAsync` for automatic
outcome-aware execution: only normal body completion authorizes after-clean.
Exceptions (including assertions and cancellation) retain their original
exception/stack and leave evidence. `CreateScope`/`using` require `Complete()`
after successful work; absent that signal, disposal preserves rather than
guessing success. `DisposeWithFailure` preserves the primary error and, if
resource retirement itself fails, surfaces both errors. A retained or failed active resource whose
actual exit/drain proofs are incomplete still blocks pre-cleaning. Retention
does not authorize ending its storage lifetime while an owned user is alive
or unproved. The broker never preserves running processes in lieu of closing them.

The shared `TempDirectory` adapter registers with the xUnit 2/3 outcome adapters.
Method-local `using` and fixture disposal defer deletion until the individual
test's result, after test-class disposal. Failed tests preserve their registered
directories; passed tests complete and clean them. There are no per-test catches.
Cleanup errors convert the outgoing pass to one failure, with corrected
case/method/class/collection/assembly result counts; existing failure details
are preserved when adding a resource-retirement error. The adapters do not
replace facts, theory cases, Avalonia runners, or engine-internal test state.
xUnit 3 uses synchronous result reporting to finish storage before forwarding
results and honors stop-on-failure. Shared class/collection/assembly fixtures
have no single test outcome: they need an explicit scenario boundary instead
of being assigned to an arbitrary test. `TempDirectory.Run`/`RunAsync` provide
that framework-neutral boundary; explicit `Complete()` is also available for
nested scenarios which intentionally finish before their containing test.

Ordinary managed fixtures use `TempDirectory.ForTest("resource-role", policy)`.
The result adapter supplies the actual test display name and framework case ID,
including theory-case identity, for the deterministic scenario. One outcome-owned
scenario contains all that test's resource roles. Repeated helper calls use named
children (`profile`, `profile-2`), not new scenario acquisitions or random attempts.
Explicit role names cannot overwrite an already-issued ordinal role.
The first role establishes the scenario pre-clean policy; fixtures needing the
explicit Git readonly policy must acquire their Git role before strict roles.
Each child still uses its own requested cleanup policy. Owners remain registered
through constructor/body/teardown failures even when a helper returns a path.
Local disposal defers to the actual outcome, not the end of a helper call.

Composed PowerShell workflows use `CreateChildScopeForParentOutcome`: the child
must retire its resources and dispose, but neither a successful stage nor a
failed/canceled stage deletes data before the containing workflow's outcome.
The parent remains responsible for completing/preserving the whole scenario.
`scripts\Invoke-TestStorageScenario.ps1` uses the exact BCL source importer
(contract 10); it accepts an explicit parent without reacquiring/precleaning it.
Standalone invocations require the actual test/probe binary location, never
the PowerShell host. Release validators pass the published executable being
probed; test children inherit their actual test assembly's location.
Composed ZIP stages use compact `zip-c`/`zip-m` roles and the SDK smoke uses
`smoke\n` for its owned package cache, preserving Windows package-copy path
budgets without moving storage outside the broker. Callers composing multiple
validators beneath one live parent supply distinct `StorageRole` values;
reusing a live role is rejected before any pre-clean. For failure-first
qualification, `scripts\run-tests.ps1 -StopOnFirstFailure` accounts the failed
partition's emitted originals but never starts a subsequent partition, and
passes xUnit's supported `StopOnFail` setting so the host can report original
results after retiring already-running cases.

Installer tests place the entire synthetic project, its `obj`/`bin`, copied
cache and diagnostic evidence below the case owner. Read-only real prerequisite
inputs remain protected by their existing leases. The real immutable prerequisite
cache is a durable build asset, not a per-test directory: its canonical
fingerprint publication stage and `.pending` pointer replacement stay on the
destination volume under the existing cache mutex/root lease for atomic rename.
Only that exact transaction is replaced on the next preparation; failure reports
and retains it. Cargo/managed/publish/archive working data lives in the broker.
No failed-workflow `finally` deletes those inputs or masks its primary exception.
Prepared-payload negative fixtures keep a minimal project and `obj\mxcw` below
their case owner. The existing build-free `UsePreparedCopilotPayloadForTests`
opt-in can explicitly select that project's directory for the unchanged root
lease checks; ordinary production/cache inputs retain the original project
default and all canonical/reparse/fingerprint/hash checks.

String-returning fixture adapters may use `TempDirectory.RequestCleanup(path)`.
It resolves a fixture file or initially absent subject directory to the closest
scope registered to the current test, then requests that owner's root cleanup.
It never treats fixture cleanup as body success or immediately deletes the
contained subject. Paths outside the current test's storage are rejected.
Use ordinary domain deletion or `ForceDelete(child)` only when deletion itself
is the operation under test, not as a fixture-lifetime shortcut.

`DeleteOwnedDirectory(scope.Path)` and legacy `TempDirectory.ForceDelete(temp.Path)`
request root cleanup; they do NOT call `Complete`, retire ownership, or detach
the outcome registration. Without an explicit success signal they defer to the
normal outcome/disposal boundary, including when called in a failing `finally`.
After explicit `Complete`, root cleanup may execute with the original strict/Git
policy. Intentional deletion of contained child directories remains immediate.
Ownership lookup, containment and deletion share lexical full-path normalization,
including repeated trailing separators and `root/.` aliases. Root-aware trimming
preserves filesystem/UNC roots and platform case rules. It does not resolve
symlinks before the physical ownership checks.

Safe ASCII scenario names up to 16 characters remain readable. Other names,
including reserved Windows names, use `s` plus 15 base64url digest characters
(90 SHA-256 bits), not a silently truncated name. Full scenario digests
are checked in the namespace's `.names` ledger. Metadata is
outside owned fixture roots and is not physical ownership authority.
Only namespace naming metadata persists; there are no scenario-run leases.
Old namespace metadata remains untouched. Old scenario contents are cleaned
only when that exact scenario is explicitly acquired.
Actual fixture paths still enforce their requested absolute length budget;
the current Windows native payload contract retains a root <=110.

Each issued scope records actual filesystem identities for its directory and
every ancestor, with open metadata handles retaining those objects' identities.
An ordinary directory moved into an issued path is not a new owner. Access,
creation and deletion reject root or ancestor identity changes. No marker in
the fixture tree establishes ownership.
An explicit constructor cannot select an arbitrary parent or nest another
broker below an issued scope (including old `pwt` roots). A child using issued
temporary storage must receive the explicit base/checkout/BINARY handoff;
missing or conflicting binary identity is an error. It reuses the original
external namespace, never the child's already-issued TEMP as a new top root.

Use `ReservePath` for an absent subject; it does not create parent directories.
Create fixture content only beneath an issued scope. `CreateChildScope` gives a
child an independent lifetime and prevents premature parent deletion.
`TempDirectory` is a compatibility adapter, not another allocator.

Cleanup is strict: no sleeps or retries. `NormalizeOwnedReadOnlyFiles` is an
explicit Git-fixture policy that clears only the readonly attribute of owned
non-reparse files. Owned links are unlinked, never traversed or normalized.
On Windows volumes that support POSIX unlink, closing the broker's delete
handle removes the owned name even if another handle allowed delete sharing.
That prevents a delete-pending child from blocking parent removal. Handles that
deny delete sharing and registered live resource uses still block cleanup.
Other scope owners, foreign paths and historical directories are not adopted.
On Windows, operation handles deny delete sharing for the directory chain;
cleanup deletes opened entries by handle, without releasing that protection
before the final root deletion. On Linux, no-follow descriptors, `statx`,
`mkdirat` and `unlinkat` anchor broker operations to opened directories;
enumeration requires `/proc/self/fd`. Unsupported platforms fail explicitly.
Linux checks the final unlink name again, but that check and `unlinkat` are not
one atomic inode-conditional operation. This is not a sandbox against hostile
same-user namespace mutation. In particular, paths returned to callers cannot
remain protected after the method returns. Owned users must stop modifying
the tree before cleanup; lifetime registrations enforce their declared exit
and drain proofs. Ownership failures are fatal, not retries or permission to
adopt the replacement.

Hold `AcquireUse` across startup or another resource lifetime.
`RegisterProcessLifetime` requires successful **actual exit and both pipe
drains** before either deletion or failure-preserving disposal; a canceled exit observation is not proof of exit.
The broker never kills a child. `ConfigureChildProcess` supplies owned
temp/home/CWD paths and an explicit base/checkout/binary/scope handoff, so child brokers do
not recursively nest their roots. Harnesses remain responsible for registering
their real lifetime proofs. `DisposeWithFailure` preserves primary and cleanup
errors. `Retain(reason)` explicitly leaves storage at this disposal; it does not
stop processes. A later acquisition of the exact scenario pre-cleans retained
data under the current policy, but cannot bypass live/unproved owned resources.
Preserved children force their parent to preserve the containing tree too.

`BorrowIssuedScope` attaches a child host to the exact parent-issued scope,
checking its binary namespace, issued name and complete physical ancestor
identity chain without acquiring or pre-cleaning a scenario. A duplicate
attachment cannot unregister the original owner. Borrowed completion/disposal
only retires local ownership; it never deletes the parent root or declares the
parent test successful. Intentional contained domain deletion remains available.
The parent launcher holds its use until that host exits and both pipes drain.
Child NuGet packages use the explicit compact `nuget` child, rather than the
long `DOTNET_CLI_HOME\.nuget\packages` default which exceeds Windows copy-path
limits for real SDK dependencies. SDK smoke builds also put all intermediates
and outputs in the issued `sdk-build` child; shared checkout assets cannot
retain paths into successful scenario storage after its cleanup.
Those builds disable persistent build servers and shared compilation, so
compiler processes cannot outlive the command while holding scenario files.
Child .NET first-use certificate generation, telemetry, and global-tool PATH
registration are disabled rather than allowed to write host-user state.
Both environment builders force `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false`, even
when inherited as `true`. A fresh `DOTNET_CLI_HOME` does not isolate Windows
HKCU: without this supported SDK opt-out first use can append the scoped
`.dotnet\tools` directory to the real user's persisted PATH. Owned launchers
validate the final environment after replacement and explicit overrides;
missing/enabling values fail before launch. The setting is child-process-only,
never a User/Machine environment change. Existing PATH entries are not repaired
or restored by tests. The payload SDK smoke uses scoped
`--artifacts-path` build intermediates as well as scoped CLI home/package
state, so deleting successful smoke data cannot poison shared probe assets.
Synthetic SDK profiles use actual-case roles in test hosts and named client
children of this borrowed scope in support executables. Their dependency-free
environment source also compiles independently in PowerShell and the SDK smoke
probe; only the normal Testing partial depends on the xUnit outcome adapter.

`scripts\Import-TestStorageBroker.ps1` loads this same source once, or reuses
the compiled contract type. A subsequent conflicting source hash is an error.
Contract version 11 rejects older implementations without the required SDK
PATH-registration protection, including version 10's bootstrap contract, version 9,
and version 8's
unbound child-scope handoff, version 7's
trailing-root-separator routing error, version 6's
implicit-success root deletion, version 5's
unconditional after-clean, version 4's no-preclean policy and version 3's
per-attempt/run-coordination design.
It does not choose an independent temporary root.

Stages 1 and 2 cover ordinary managed fixtures, the repository-inventory pilot
and shared Main GUI service/profile/store/logger lifetimes. Stage 3 adds owned
process/CLI/transport fixtures and their script/probe consumers. Native browser
userdata, retained installer/MSBuild caches and Mongo/shared-container storage
still require their separate migration.
That later installer/cache increment includes archive-extraction validation
scratch and cache-backed installer fixture copies; those scripts are not
silently treated as migrated here.
Existing cache fingerprint/atomic-publication/locking algorithms are unchanged.
