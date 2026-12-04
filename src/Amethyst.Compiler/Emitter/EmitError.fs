module Amethyst.Compiler.Emitter.EmitError

open Amethyst.Compiler.Diagnostics

type EmitError =
    | Unsupported     of what: string * span: SourceSpan
    | MissingTypeInfo of span: SourceSpan
    | ValueRequired   of span: SourceSpan
    | ArityMismatch   of methodName: string * expected: int * got: int * span: SourceSpan

let toDiagnostic (e: EmitError) : Diagnostic =
    match e with
    | Unsupported (what, span) ->
        error "AM4001" span $"{what} is not supported by the emitter yet"
    | MissingTypeInfo span ->
        error "AM4002" span "Internal compiler error: the type checker recorded no type for this expression"
    | ValueRequired span ->
        error "AM4003" span "Expression does not produce a value, but one is required here"
    | ArityMismatch (methodName, expected, got, span) ->
        error "AM4004" span $"'{methodName}' expects {expected} argument(s), got {got}"
