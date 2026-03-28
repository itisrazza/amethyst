module Amethyst.Compiler.Diagnostics

/// Source location (1-based line and column, zero-based byte offset, length in bytes).
[<Struct>]
type SourceSpan = {
    File   : string
    Line   : int
    Column : int
    Offset : int
    Length : int
}

type Severity =
    | Error
    | Warning
    | Info

type Diagnostic = {
    Code     : string      // e.g. "AM0001"
    Severity : Severity
    Span     : SourceSpan
    Message  : string
}

let error code span message = { Code = code; Severity = Error; Span = span; Message = message }
let warning code span message = { Code = code; Severity = Warning; Span = span; Message = message }

let zeroSpan file = { File = file; Line = 0; Column = 0; Offset = 0; Length = 0 }
