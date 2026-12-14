# AutoChemMaster

Independent BlueMoon DM chemistry catalog and synthesis planner for InterceptorTGUI.

## Build the catalog
Run `pwsh -File tools/update-source.ps1` from the repository. The script checks out only DM source files and records the exact source SHA. Alternatively run `dotnet run -- catalog <BlueMoon checkout> <commit SHA> catalog.json`. The catalog is generated locally, not downloaded from the in-game recipe book.

Run `dotnet run` and open http://127.0.0.1:5092. Use `dotnet run -- self-test` for fixture tests.

## Architecture and limitations
- All explicit full-path chemical reaction/reagent declarations reached through tgstation.dme includes are collected, preserving raw fields and source locations. Parent fields and alternate recipes are resolved; unrecognized stoichiometric expressions and nested syntax are diagnostic, not silently executable. This is a conservative static scanner, not the DreamMaker compiler; macros, runtime-generated recipes, conditional preprocessing and unusual declarations need additional compiler-backed validation.
- Dependencies form an AND/OR hypergraph: inputs and catalysts are separate, multiple recipes produce the same result, cycles and depth are bounded.
- ThermalModel contains the in-game Pyrosium/Cryostylane hooks and heat-capacity-weighted mixing. The dispenser currently does not export temperature or ongoing reaction state; an estimate must not be presented as an observation.
- Live synthesis must confirm each operation from fresh dispenser snapshots. This initial catalog and graph implementation does not yet execute multi-step synthesis.
