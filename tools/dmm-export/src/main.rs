use dreammaker::{Context, Location, Parser, Preprocessor};
use serde::Serialize;
use std::{collections::BTreeMap, path::PathBuf, fs::File, io::BufWriter};

const ROOTS: [&str; 4] = ["/datum/reagent", "/datum/chemical_reaction", "/obj/machinery/chem_dispenser", "/obj/item/reagent_containers/glass/beaker"];
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct TypeRecord {
    path: String,
    parent: Option<String>,
    root: String,
    order: usize,
    source: String,
    fields: BTreeMap<String, String>,
    unresolved: Vec<String>,
    hooks: BTreeMap<String, String>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Export {
    schema: u32,
    parser: &'static str,
    diagnostics: Vec<String>,
    types: Vec<TypeRecord>,
}
fn source(ctx: &Context, loc: Location) -> String {
    if loc.is_builtins() { return "(builtin)".into(); }
    if loc == Location::UNKNOWN { return "(unknown)".into(); }
    format!("{}:{}", ctx.file_path(loc.file).display(), loc.line)
}
fn run() -> Result<(), Box<dyn std::error::Error>> {
    let args: Vec<_> = std::env::args_os().skip(1).collect();
    if args.len() != 2 { return Err("Usage: autochem-dmm-export <project.dme> <output.json>".into()); }
    let input = PathBuf::from(&args[0]).canonicalize()?;
    let output = PathBuf::from(&args[1]);
    let mut ctx = Context::default();
    let environment = ctx.configure(&input).map_err(|e| e.to_string())?;
    let pp = Preprocessor::new(&ctx, environment).map_err(|e| e.to_string())?;
    // Proc signatures/overrides are registered without evaluating or executing
    // bodies. The engine is a static parser, not a BYOND runtime.
    let (fatal, tree) = Parser::new(&ctx, pp).parse_object_tree_2();
    if fatal { return Err("SpacemanDMM reported a fatal object-tree parse error".into()); }
    let mut types = Vec::new();
    for (order, ty) in tree.iter_types().enumerate() {
        let lineage: Vec<_> = ty.iter_parent_types().collect();
        let Some(root) = ROOTS.iter().find(|r| lineage.iter().any(|a| a.path == **r)) else { continue; };
        let mut fields = BTreeMap::new();
        let mut unresolved = BTreeMap::new();
        let mut hooks = BTreeMap::new();
        for ancestor in lineage.iter().rev() {
            for (key, var) in ancestor.vars.iter() {
                let key = key.to_string();
                if let Some(value) = &var.value.constant {
                    fields.insert(key.clone(), value.to_string());
                    unresolved.remove(&key);
                } else if var.value.expression.is_some() {
                    fields.remove(&key);
                    unresolved.insert(key, ());
                }
            }
            if ancestor.path != *root && !ancestor.is_root() {
                // For reagents/reactions only overrides below the generic base
                // count as custom hooks. For equipment signatures are retained.
                if lineage.iter().take_while(|a| a.path != *root).any(|a| a.path == ancestor.path) {
                    for (key, proc) in ancestor.procs.iter() {
                        hooks.insert(key.to_string(), source(&ctx, proc.main_value().location));
                    }
                }
            }
        }
        types.push(TypeRecord {
            path: ty.path.clone(), parent: ty.parent_type().map(|p| p.path.clone()),
            root: root.to_string(), order, source: source(&ctx, ty.location), fields,
            unresolved: unresolved.into_keys().collect(), hooks,
        });
    }
    let diagnostics = ctx.errors().iter().map(|e| e.to_string()).collect();
    let file = BufWriter::new(File::create(output)?);
    serde_json::to_writer(file, &Export{schema:1,parser:"SpacemanDMM c68b442",diagnostics,types})?;
    Ok(())
}
fn main() {
    if let Err(e) = run() { eprintln!("{e}"); std::process::exit(1); }
}
