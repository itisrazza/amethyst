module Amethyst.Compiler.Parser.ParseError

open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.Lexer.Token

type ParseError =
    | UnexpectedToken  of got: TokenKind * expected: string * span: SourceSpan
    | UnexpectedEof    of expected: string * span: SourceSpan
    | InvalidSyntax    of message: string * span: SourceSpan

let toDiagnostic (e: ParseError) : Diagnostic =
    match e with
    | UnexpectedToken (got, expected, span) ->
        error "AM2001" span $"Unexpected token '{got}'; expected {expected}"
    | UnexpectedEof (expected, span) ->
        error "AM2002" span $"Unexpected end of file; expected {expected}"
    | InvalidSyntax (msg, span) ->
        error "AM2003" span msg
