module Amethyst.Compiler.Emitter.NameMangler

open System

// ---------------------------------------------------------------------------
// snake_case ↔ PascalCase name mangling
// ---------------------------------------------------------------------------

/// Converts snake_case to PascalCase.  "hello_world" → "HelloWorld".
let toPascalCase (name: string) : string =
    if String.IsNullOrEmpty name then name
    else
        let parts = name.TrimStart('_').Split('_')
        parts
        |> Array.map (fun p ->
            if p.Length = 0 then p
            else Char.ToUpperInvariant(p.[0]).ToString() + p.[1..])
        |> String.concat ""

/// Converts PascalCase to snake_case.  "HelloWorld" → "hello_world".
let toSnakeCase (name: string) : string =
    if String.IsNullOrEmpty name then name
    else
        let buf = System.Text.StringBuilder()
        for i in 0..name.Length - 1 do
            let c = name.[i]
            if Char.IsUpper c && i > 0 then
                buf.Append('_') |> ignore
            buf.Append(Char.ToLowerInvariant c) |> ignore
        buf.ToString()

/// Maps an Amethyst method name to its IL method name.
/// Returns: (ilName, requiresBoolReturn) where requiresBoolReturn = true for ? methods.
let mangleName (name: string) : string * bool =
    if name.EndsWith("?") then
        let base_ = name.[0..name.Length - 2]
        // Prefix with "Is" if not already starting with Is/Has/Can/Should/Will/Must/Needs
        let ilName =
            let prefixes = [| "Is"; "Has"; "Can"; "Should"; "Will"; "Must"; "Needs" |]
            let pascal = toPascalCase base_
            if prefixes |> Array.exists pascal.StartsWith then pascal
            else "Is" + pascal
        ilName, true
    elif name.EndsWith("!") then
        let base_ = name.[0..name.Length - 2]
        toPascalCase base_, false
    else
        toPascalCase name, false

/// Returns the IL property accessor names for an Amethyst property.
let propertyAccessors (name: string) : string * string * string =
    let pascal = toPascalCase name
    let backing = "_" + Char.ToLowerInvariant(pascal.[0]).ToString() + pascal.[1..]
    pascal, "get_" + pascal, "set_" + pascal

/// Returns the IL backing field name for an Amethyst property.
/// "name" → "_name", "full_name" → "_fullName"
let backingFieldName (name: string) : string =
    let pascal = toPascalCase name
    "_" + Char.ToLowerInvariant(pascal.[0]).ToString() + pascal.[1..]

// ---------------------------------------------------------------------------
// Reverse lookup: PascalCase → snake_case for .NET interop
// ---------------------------------------------------------------------------

/// Finds the Amethyst snake_case name for a .NET PascalCase name.
/// Tries: exact match, then snake_case conversion.
let fromDotNetName (name: string) (amethystNames: string seq) : string =
    let exact = amethystNames |> Seq.tryFind (fun n -> n = name)
    match exact with
    | Some n -> n
    | None ->
        let snake = toSnakeCase name
        amethystNames |> Seq.tryFind (fun n -> n = snake) |> Option.defaultValue snake
