module Amethyst.Compiler.Pipeline

open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.CompilerOptions
open Amethyst.Compiler.Lexer.LexerError
open Amethyst.Compiler.Parser.ParseError
open Amethyst.Compiler.TypeChecker.SymbolTable

// ---------------------------------------------------------------------------
// Compiler pipeline — orchestrates all phases
// ---------------------------------------------------------------------------

type CompileResult = {
    Diagnostics : Diagnostic list
    Success     : bool
}

type CompileToFileResult = {
    Diagnostics : Diagnostic list
    Success     : bool
    OutputPath  : string option
}

/// Runs the full compiler pipeline: lex → parse → type check → emit.
let compileToMemory
    (source: string)
    (file: string)
    (options: CompilerOptions)
    : Mono.Cecil.AssemblyDefinition option * Diagnostic list =

    let diags = System.Collections.Generic.List<Diagnostic>()

    // Phase 1: Lex
    let tokens, lexErrors = Lexer.Lexer.tokenise source file
    lexErrors |> List.map Amethyst.Compiler.Lexer.LexerError.toDiagnostic |> List.iter diags.Add

    // Phase 2: Parse
    let program, parseErrors = Parser.Parser.parse tokens file
    parseErrors |> List.map Amethyst.Compiler.Parser.ParseError.toDiagnostic |> List.iter diags.Add

    // Phase 3: Type check
    let table = builtinTypes
    let checkResult = TypeChecker.TypeChecker.check program table options.NullSafety
    checkResult.Diagnostics |> List.iter diags.Add

    // Abort if there are errors
    let hasErrors = diags |> Seq.exists (fun d -> d.Severity = Error)
    if hasErrors then
        None, diags |> Seq.toList
    else
        // Phase 4: Emit IL
        let emitResult = Emitter.IlEmitter.emit program checkResult options
        emitResult.Diagnostics |> List.iter diags.Add
        let emitFailed = emitResult.Diagnostics |> List.exists (fun d -> d.Severity = Error)
        (if emitFailed then None else Some emitResult.Assembly), diags |> Seq.toList

/// Compiles source to a .dll file.
let compileToFile
    (source: string)
    (file: string)
    (outputPath: string)
    (options: CompilerOptions)
    : CompileToFileResult =

    match compileToMemory source file options with
    | Some asm, diags ->
        Emitter.IlEmitter.writeAssembly { Assembly = asm; Diagnostics = [] } outputPath
        { Diagnostics = diags; Success = true; OutputPath = Some outputPath }
    | None, diags ->
        { Diagnostics = diags; Success = false; OutputPath = None }

/// Quick check — lex + parse + type check, no emit.
let check
    (source: string)
    (file: string)
    (options: CompilerOptions)
    : Diagnostic list =

    let diags = System.Collections.Generic.List<Diagnostic>()
    let tokens, lexErrors = Lexer.Lexer.tokenise source file
    lexErrors |> List.map Amethyst.Compiler.Lexer.LexerError.toDiagnostic |> List.iter diags.Add
    let program, parseErrors = Parser.Parser.parse tokens file
    parseErrors |> List.map Amethyst.Compiler.Parser.ParseError.toDiagnostic |> List.iter diags.Add
    let table = builtinTypes
    let checkResult = TypeChecker.TypeChecker.check program table options.NullSafety
    checkResult.Diagnostics |> List.iter diags.Add
    diags |> Seq.toList

/// Lex + parse only. Returns the program and any lexer/parser diagnostics.
let parse (source: string) (file: string) : Amethyst.Compiler.Parser.Ast.Program * Diagnostic list =
    let tokens, lexErrors = Lexer.Lexer.tokenise source file
    let program, parseErrors = Parser.Parser.parse tokens file
    program,
    (lexErrors |> List.map Amethyst.Compiler.Lexer.LexerError.toDiagnostic)
    @ (parseErrors |> List.map Amethyst.Compiler.Parser.ParseError.toDiagnostic)
