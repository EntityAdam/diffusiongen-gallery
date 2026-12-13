# Remove runtime reflection from Gallery code

## Scope and completion criteria

Cover the nine original projects in `src/Gallery.slnx`, including Razor, test fixtures, the process mediator and stress tools. Remove runtime member lookup, private access by name, assembly discovery, dynamic proxies, manual reflective activation and reflection-backed JSON in repository-owned code. Enforce this in CI.

Keep ordinary type identity, generic constraints, `nameof`, generic enum operations and exception type names used in diagnostics. Changing the latter would lose information about third-party exceptions. Keep the assembly token passed to Blazor's `Router` in `Routes.razor` as a single documented framework integration. Gallery does no member lookup there. This target does not promise zero reflection inside Blazor, DI, xUnit or other dependencies. A stricter runtime-wide goal would require a separate dependency and routing assessment.

## Implementation sequence

The checklist records the implementation and compatibility checks. The new tenth project, `Gallery.Analyzers`, runs during the existing Release build through `src/Directory.Build.targets`.

### 1. Establish a baseline and prevent new uses

- [x] Inventory runtime reflection and JSON calls in C# and Razor. Remove the temporary JSON baseline once every call has an explicit contract.
- [x] Enforce architecture boundaries with `GAL001`, reflection restrictions with `GAL002` and generated JSON metadata with `GAL003`. The build treats these diagnostics as errors. Test private member lookup, aliases, assembly discovery, generated metadata, ordinary JSON properties, delegate calls and the router exception.
- [x] Keep independent expectations for migration journal keys, the Turso schema and collection receipt fingerprints. Exercise existing vault and backup compatibility tests on both storage backends.

### 2. Replace build and process metadata

- [x] Generate an internal informational-version constant for each consuming project from the final MSBuild value, including any source revision. In `WorkspaceSidebarFooter.razor` retain the leading V and strip the suffix starting with +. In `Gallery.Stress.Core/ResultWriter.cs` retain the full version. Check the rendered output in `UiComponentTests` against the generated version and compare generated values with the SDK assembly attributes during verification.
- [x] In `MeasureOpenCommand.ChildStart`, resolve the stress DLL from `AppContext.BaseDirectory` and the build output name. Preserve argument boundaries and redirection. Exercise both open and large-image child commands from a different working directory with spaces in the path.
- [x] Give `Gallery.ProcessMediator` friend access to Core for its direct call to the existing internal `VaultCreationPublication.PublishCreationReceipt`. Keep the API internal and do not grant Web access. Test interruption at each publication phase and recovery after process termination.

### 3. Make migration registration explicit

- [x] Replace both `WithScriptsAndCodeEmbeddedInAssembly` calls with ordered DbUp registrations. SQLite has two SQL scripts around the M0002 code migration. Turso has four code migrations. Instantiate code scripts directly and preserve deferred execution on the active connection.
- [x] Generate SQL text constants from the three checked-in SQL files at build time. Use the Turso baseline in `M0001_Catalog` and replace the manifest lookup in `TursoDatabaseMigrationTests` with an independent historical fixture. Check that every migration is registered once.
- [x] Compare exact journal keys and order against step 1. Verify fresh creation, pre-journal Turso adoption, partial upgrades, rollback on failure, reopening without replay and SQLite upgrade detection. Preserve both transaction policies and the Turso journal.

### 4. Replace reflective Core test arrangements

- [x] In `FirstPageBrowsingTests` and `VisionCheckpointTests`, replace all three `DispatchProxy` doubles with typed readers or a shared forwarding test decorator. Retain cancellable blocking reads, the one-time concurrent metadata edit and the vision settings read counter.
- [x] Arrange dependencies at construction and retain typed references in fixtures. Migrate `FirstPageBrowsingTests`, `NativeCreationRecoveryTests`, `VaultManagementTests`, `NativeCheckoutReleaseTests`, `LifecycleContracts` and `TursoVaultTests` away from reaching into scopes, lease state, locks and database gates. Use controlled operations and completion signals for contention. The publication test supplies its own lease state to verify monitor ownership, and the Turso tests pause a real import inside its transaction. Verify checkout release, cancellation and disposal without timing sleeps.
- [x] Call the existing queue reader and process executor directly through internal friend access. Their synthetic empty result and unstarted process cannot be produced by the normal public operations. Preserve the ordered execution and cleanup failures in `VideoCleanupContracts`. Avoid public test hooks or accessors exposing locks and keys.

### 5. Test UI behavior through typed interactions

- [x] Keep `ComponentRenderFixture` for static HTML. Use bUnit for interactive component tests and Playwright for browser behavior. Remove the custom activator, instance tracking, private member access and reflection-based capability injection.
- [x] Drive tagging, review, collection, navigation, save and discard flows through typed events and state. Cover busy and failure states, dirty guards, selection, drag and drop, and viewer updates.
- [x] Await queued publication through asynchronous catalog disposal. Check note drafts against the confirmed save result so the navigation guard can close the editor before the parent renders.

### 6. Replace metadata assertions with equivalent checks

- [x] Use typed assignments and calls in `DomainMappingTests`. In `CanonicalSerializationCompatibilityTests`, verify the actual serialized ExportFile has Content and lacks ContentBytes. Retain the public identity check via a fully qualified compile-time reference.
- [x] Use explicit capability resolution across scopes in `DomainCompositionTests`. Preserve detection of unexpected Core registrations.
- [x] Move structural restrictions to build-time Roslyn checks using project references, symbols and operation analysis. Cover `DomainArchitectureTests`, `BackupTargetBoundaryTests`, `DataOwnershipContracts`, `EditBoundaryTests`, `ExceptionContractAssertionTests`, `FocusedProductionRemediationTests` and `GalleryLocationLifetimeTests`. Keep existing project XML and file layout checks.
- [x] Test the checks with valid and violating samples. Include nested generic and array types, provider types in locals and nested classes, extra overloads, setters, virtual getters and mutable fields. Remove each old assertion only after its replacement detects a representative violation.

### 7. Eliminate reflection-backed JSON

- [x] Generate the V1 source fingerprint contract. Compare the serialized bytes against `Fixtures/CollectionSourceV1.json` and its SHA-256 digest captured from the old serializer. The importer uses the root key `collectionDefinition`. Test import cleanup after reopening or relocating a vault.
- [x] Use generated contracts for SQLite and Turso storage, vault headers and history, backup manifests, publication receipts, vision requests, diagnostics and Web formatting. Keep the original immutable byte-array converter for vault headers.
- [x] Use named contracts or explicit JSON nodes for stress reports, HTTP payloads and test data. Exercise stress child launches, checkpoint recovery, string enums, numeric measurements, backend labels and passphrase exclusion.
- [x] Disable reflection-backed JSON by default for Gallery.Tests, Gallery.ProcessMediator and Gallery.Stress. Keep generated metadata mandatory for Gallery calls in every project.

## Host compatibility

Setting `JsonSerializerIsReflectionEnabledByDefault=false` globally caused Blazor to log an error in `PersistentComponentState.PersistAsJson` on the initial page request. Playwright failed at startup in its own transport serializer. Gallery.Web and Gallery.BrowserTests therefore retain the framework defaults. Both compile with the same Gallery analyzers. The SDK's JSON generator emits its own metadata access code, which the rules exclude. Razor component bodies remain checked.

## Release gate

Follow `.github/workflows/pr-quality.yml` with the repository's .NET 11 toolchain and browser prerequisites.

```sh
dotnet build src/Gallery.slnx -c Release
pwsh ./src/tests/Gallery.BrowserTests/bin/Release/net11.0/playwright.ps1 install chromium
dotnet test src/Gallery.slnx -c Release --no-build --logger trx
```

Require passing compatibility fixtures, both stress child-launch paths, browser navigation and unknown-route coverage, and no temporary baseline. Check the final diff for new public APIs, ignored tests, broad suppressions and replacement string-based access helpers. Keep the narrow Blazor router allowance visible in the rule and its tests.
