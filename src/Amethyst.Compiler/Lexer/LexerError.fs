module Amethyst.Compiler.Lexer.LexerError

open Amethyst.Compiler.Diagnostics

type LexerError =
    | UnterminatedString of span: SourceSpan
    | UnterminatedRegex  of span: SourceSpan
    | UnterminatedInterpolation of span: SourceSpan
    | InvalidEscapeSequence of char: char * span: SourceSpan
    | InvalidNumericLiteral of text: string * span: SourceSpan
    | UnexpectedCharacter of char: char * span: SourceSpan
    | UnterminatedHeredoc of marker: string * span: SourceSpan

let toDiagnostic (e: LexerError) : Diagnostic =
    match e with
    | UnterminatedString span ->
        error "AM1001" span "Unterminated string literal"
    | UnterminatedRegex span ->
        error "AM1002" span "Unterminated regex literal"
    | UnterminatedInterpolation span ->
        error "AM1003" span "Unterminated string interpolation (missing closing `}`)"
    | InvalidEscapeSequence (c, span) ->
        error "AM1004" span $"Invalid escape sequence '\\{c}'"
    | InvalidNumericLiteral (text, span) ->
        error "AM1005" span $"Invalid numeric literal '{text}'"
    | UnexpectedCharacter (c, span) ->
        error "AM1006" span $"Unexpected character '{c}'"
    | UnterminatedHeredoc (marker, span) ->
        error "AM1007" span $"Unterminated heredoc — missing closing '{marker}'"
