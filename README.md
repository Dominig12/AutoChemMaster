# AutoChemMaster — WPF desktop

Launch `AutoChemMaster.exe` from the Windows release. No local browser or HTTP server is started. The desktop app uses the chemistry engine directly; only the existing authorized Interceptor connection uses HTTP. CLI: `dotnet run -- self-test` or `dotnet run -- catalog <source> <revision> <output>`. The WPF project is `Desktop/AutoChemMaster.Desktop.csproj`.

# AutoChemMaster

Independent BlueMoon DM chemistry catalog and synthesis planner for InterceptorTGUI.

## Start

1. Install the latest InterceptorTGUI with the authorized and enabled ChemDispenser interface and actions.
2. Open the chemical dispenser in the game with an empty beaker. Keep the chemical tab visible.
3. Run AutoChemMaster.exe.
4. Save the local Interceptor URL, read key and action key. They are saved in DPAPI-protected connection.dat in the application data directory. Do not share that file.
5. Enter the local BlueMoon source folder with tgstation.dme and rebuild the catalog. The selected path is saved separately, and catalog.json is reused on subsequent launches. No game recipe book dependency.
6. Select a reagent and volume, calculate a plan or start synthesis. Stop cancels further commands; a command already delivered to the game cannot be revoked.

## CLI
Run pwsh -File tools/update-source.ps1 to fetch DM sources and generate a pinned catalog. Or run dotnet run -- catalog <BlueMoon checkout> <commit SHA> catalog.json. Run dotnet run -- self-test for fixture tests.

### Liquid chemistry simulator

`catalog` now exports the complete liquid-chemistry snapshot of the build:
all `/datum/reagent` and `/datum/chemical_reaction` descendants with their
resolved fields, numeric fields, declaration order, source locations and
hook names, the source text of effective reaction hooks and holder hooks
(`on_new`/`on_merge`), every chem dispenser subtype with its reagent lists
and numeric parameters, glass beakers, and the full table of numeric DM
macros collected from the active DME preprocessor branch.

Run a scenario against a parsed catalog:

```
dotnet run -- simulate catalog.json scenarios/mannitol.json [result.json]
```

A scenario is `{ "setup": SimSetup, "autoAdvanceFermi": true, "actions": [...] }`.
`SimSetup` selects a dispenser and a beaker plus manipulator/matter bin/capacitor
ratings, energy, optional max energy and the emag flag. Actions:

- `amount` (`target`) — `SetAmount()` from `chem_dispenser.dm`;
- `dispense` (`reagent`, optional `amount`) — energy/capacity and beaker `add_reagent`;
- `dispense_ph` (`type`: `acid`/`base`) — the dispenser's best pH reagent;
- `store`, `unstore` (`reagent`, optional `amount`), `store_all`, `unstore_all`, `clear_storage`;
- `remove` (optional `amount`, default all) — beaker `remove_all`;
- `mix` (`reagent`, `amount`, `temperature`, `purity`) — direct addition for lab scenarios;
- `tick` (`ticks`) — one dispenser cycle: Fermi `process()`, container wear and cell recharge;
- `advance` (`ticks`, default 240) — run active Fermi processing to completion.

The simulator models `holder.dm` liquid chemistry inside one dispenser: exact
add/remove/transfer stoichiometry and `0.001` quantisation, specific-heat mixing,
pH averaging and removal, purity merging, reaction indexing by the first input,
priority/temperature ordering, catalysts, `FermiChem` processing ticks, purity
thresholds, `clear_conversion` inverse/impure conversion, `FermiCreate` for
synthtissue, buffer `on_new`, and the water-into-acid smoke branch. Reaction
`on_reaction` effects are derived from parsed hook source bodies (inherited
`..()` chains, `clear_reagents()`, `chem_temp` adjustments, `remove_reagent(...,
multiplier*N)`, stabilizer guards); hooks that mutate the holder in an
unrecognised way emit an explicit warning. Beaker `PH_WEAK`/`TEMP_WEAK` wear,
dispenser upgrade lists, emag reagents, energy spend/recharge and `SetAmount`
rules are modelled too.

Out of scope for this simulator: gas/atmos chemistry, plumbing or other
machines, mob metabolism, recipe side effects (explosions, spawned objects,
anomalies), reagent `data` payloads (virus/blood/metalgen) and randomized
reactions (`New`/`datum/chemical_reaction/randomized`). Such reactions remain
in the catalog and are reported in the simulation trace instead of being
silently guessed.

## Limitations
- SourceScanner is a conservative static scanner, not DreamMaker. Inheritance, explicit paths, numeric defines and arithmetic, multiline lists, alternate recipes and raw fields are included. Conditional compilation, nested declarations, callbacks and dynamically generated recipes need validation.
- Synthesis requires an empty beaker, integral doses, supported visible controls and sufficient storage/energy. Intermediate products can be stored and withdrawn. Existing storage is not cleared. A plan must fit the current beaker. The planner uses bounded search, not proven optimality.
- The executor compares fresh server snapshots before and after each action and stops on mismatches, timeout, disconnection or ambiguous delivery. It does not silently replay commands. Interceptor's DOM selectors still require live game verification.
- Thermal mode is experimental. Fresh dispenser reagent enters at 300 K; transfers preserve holder temperature; mixing uses specific heat; Pyrosium/Cryostylane hooks and DM quantity rounding are modelled. Existing storage temperature is unknown, and no temperature measurement is exposed by ChemDispenser.
- FermiChem is an independent experimental opt-in. The planner simulates up to 240 processing ticks, tracks estimated purity and observes predicted intermediate composition and pH before continuing. Only single-product reactions with no custom hooks/conversions/special failure behavior are eligible. Unknown input purity, stalled routes, unmodelled hooks or divergent telemetry are rejected. The game does not expose purity, actual temperature or active reaction flag, so the final composition and pH must remain stable for 3 seconds; this is not a direct confirmation of the internal flag. No in-flight heating/pH correction is attempted yet.

## Diagnostics
Each run stores a JSONL file in logs/ with the planned operations, observed inventory, estimated temperatures, observed pH, energy, receipt state and final result. Connection keys are not written into the trace. Open the latest session trace from the UI or open the logs directory. Thermal oxygen dosing now evaluates supported doses through the reaction simulator and selects a locally efficient candidate; it is not a globally optimal search.

## Fermi capability audit
Run dotnet run -- fermi-audit catalog.json to list all detected Fermi recipes, resolved parameters and the reasons that prevent automatic planning. Static eligibility is not a guarantee of reachability on a particular dispenser. The same status is shown for a selected reagent in the UI. The real-source CI publishes this report alongside the parsed catalog.

Fermi preconditioning: with thermal mode enabled, the planner can withhold one required input, preheat the other reagents and virtually test the complete Fermi cycle after adding the last input. A narrow or unattainable temperature window causes the route to be rejected rather than starting an incomplete reaction.

## Purity and pH preconditioning
The planner accepts a minimum estimated product purity (0–100% in the UI) and an optional bounded quality-first search. Unknown purity cannot satisfy a positive minimum. With explicit pH adjustment enabled, it tests a limited set of available direct regulators while holding back the final Fermi input; all candidates must pass the full reaction simulator and clean-product checks. The four buffer variants have the DM on_new pH model for direct dispensing. Storage-buffer data hooks and synthesis of self-consuming buffers are not yet supported; no corrections are dispatched during active Fermi processing. Purity is still inferred, not measured.

Fermi plans now verify observable pH after all modelled preparation steps and compare it again before the next operation. The pH-only buffer action requires a matching pH snapshot even if the composition is unchanged. Thermal preconditioning can search both heat and cooling when enabled; the quality-first search remains bounded and does not guarantee a global optimum.

## Alternative recipes and rejection recovery
Planning computes base-source reachability, ranks every alternative, shares prerequisite preparation across thermal variants, explores additional ingredient orders and retries with different intermediate recipe preferences. Each top-level recipe receives an independent exploration budget. A bounded incomplete search is reported separately from unavailable sources, with recipe-specific diagnostics. Explicit transient pre-dispatch rejections can be retried only after the same dispenser inventory and pH are revalidated; ambiguous delivery is never retried. Update InterceptorTGUI for duplicate reagent-button support and detailed rejection reasons.

Intermediate production can accumulate multiple beaker-sized batches in storage when the full feedstock would not fit. Every batch must increase stock and fit the actual storage; no contents are discarded. Final output is still constrained to a single beaker in this version. Tests cover missing and cyclic alternatives, a large set of unavailable recipe declarations, fractional stoichiometry, intermediate batch accumulation, and transient action rejection recovery.

## Recovery
Automatic recovery is enabled by default for plans without Fermi processing. After a confirmed snapshot divergence or a pre-dispatch inventory change, the executor stops issuing actions, waits for stable observed composition and pH, and calculates a replacement plan for the original target and quantity. It attempts in-place completion first, then preserves remaining material in storage if possible. It never generates a drain, clear or eject command. Up to three recoveries are permitted. Ambiguous delivery, observation timeout, possible active Fermi processing, unknown reagent metadata, insufficient storage, or unresolved temperature/purity cause a stop rather than guessed state. Existing material can also be explicitly reused when starting a new plan. Replanned routes and observed state are recorded in the JSONL trace and displayed in the UI.

## Source-chain corrections
Production candidates now require a positive net yield, so regenerative thermal reactions are simulated but not treated as sources of their own reagent. Ingredient preparation reconciles all simultaneously required stock after nested recipes consume shared components. Equal-priority reactions respect the first-input index and reagent insertion order used in holder.dm. Equivalent transformations no longer cause false ambiguity; when two different supported declarative reactions share the same index, declaration order is inferred (with a warning) rather than claimed as compiler-verified. Rebuild the catalog to capture declaration order. The real-source audit includes the reported synthetic-blood, synthflesh, egg-yolk and printing-nanite chain. No game recipe book is used.

## SpacemanDMM source catalog
The packaged Rust executable uses the pinned dreammaker crate to preprocess the selected DME and export the object tree, actual parent types, evaluated initializers, registration-order estimate, sources and inherited proc overrides. The C# importer maps this to chemistry records. The legacy scanner is retained only for comparison (`catalog-legacy`) and for supplemental named macro metadata (equipment constants and flag names); it is not the source of reaction and reagent variables in the new path. No DM code is executed. Values computed at runtime and custom reaction hooks still need simulation support; SpacemanDMM-specific conditional branches and the built-in DM compiler version can differ from a deployed BYOND build. Rebuild cached catalogs to migrate to the new parser. The build bundles the exporter and needs neither Rust nor BYOND on the client machine.
