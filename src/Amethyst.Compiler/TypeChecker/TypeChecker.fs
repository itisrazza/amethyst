module Amethyst.Compiler.TypeChecker.TypeChecker

open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.Parser.Ast
open Amethyst.Compiler.TypeChecker.Types
open Amethyst.Compiler.TypeChecker.SymbolTable
open Amethyst.Compiler.TypeChecker.TypeError

// ---------------------------------------------------------------------------
// Type checker (Phase 4 — stub for MVP pipeline)
// ---------------------------------------------------------------------------
// This is a minimal pass-through for Phase 3 (MVP pipeline).
// Real type checking is implemented incrementally in Phase 4.
// ---------------------------------------------------------------------------

type CheckResult = {
    Diagnostics : Diagnostic list
}

let check (program: Program) (table: SymbolTable) (nullSafety: bool) : CheckResult =
    // Phase 3 stub: no type checking, just collect diagnostics from structure
    let diags = System.Collections.Generic.List<Diagnostic>()

    // Minimal validation: warn on public methods without return type annotations
    let rec checkDecl (d: Decl) =
        match d with
        | MethodDecl m when m.Visibility = Public && m.ReturnType = Inferred && not m.IsAbstract ->
            diags.Add(ReturnTypeMissing (m.Name, m.Span) |> TypeError.toDiagnostic)
        | ClassDecl c ->
            c.Members |> List.iter checkDecl
        | StructDecl s ->
            s.Members |> List.iter checkDecl
        | EnumDecl e ->
            e.Members |> List.iter checkDecl
        | ProtocolDecl proto ->
            proto.Members |> List.iter checkDecl
        | MixinDecl mx ->
            mx.Members |> List.iter checkDecl
        | ExtensionDecl ext ->
            ext.Members |> List.iter checkDecl
        | NamespaceDecl ns ->
            match ns.Body with
            | Some body -> body |> List.iter checkDecl
            | None -> ()
        | _ -> ()

    program.Declarations |> List.iter checkDecl
    { Diagnostics = diags |> Seq.toList }
