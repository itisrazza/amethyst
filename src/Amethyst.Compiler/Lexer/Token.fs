module Amethyst.Compiler.Lexer.Token

open Amethyst.Compiler.Diagnostics

// ---------------------------------------------------------------------------
// Token kinds
// ---------------------------------------------------------------------------

/// A segment inside an interpolated string, e.g. "Hello, " before #{name}.
type StringSegment =
    | Text of string
    | InterpolationStart   // #{
    | InterpolationEnd     // }  (closes an interpolation)

type TokenKind =
    // --- Literals ---
    | IntLit    of value: int64
    | FloatLit  of value: float
    /// A numeric literal with a type suffix (`42u`, `1_000L`, `2.5f`, `19.99m`).
    /// The value is normalised to decimal digits (and a '.' for fractional literals).
    | SuffixedNumLit of value: string * suffix: string
    /// A sequence of text and interpolation markers for a double-quoted string.
    | StringLit of segments: StringSegment list
    /// A plain (non-interpolated) string: 'abc' with 2+ chars, or triple-quoted, or heredoc.
    | RawStringLit of value: string
    | CharLit   of value: char
    | SymbolLit of name: string
    | RegexLit  of pattern: string * flags: string
    | TrueLit
    | FalseLit
    | NilLit

    // --- Identifiers and keywords ---
    /// Any identifier that is NOT a reserved keyword (may end in ? or !).
    | Ident of name: string
    // Keywords
    | KwDef | KwEnd | KwDo | KwClass | KwStruct | KwEnum | KwMixin | KwProtocol
    | KwExtension | KwNamespace | KwUse | KwInclude | KwExtend | KwImplements
    | KwNew | KwSelf | KwSuper | KwNil | KwTrue | KwFalse
    | KwIf | KwElsif | KwElse | KwUnless | KwThen
    | KwCase | KwWhen
    | KwWhile | KwUntil | KwLoop | KwFor | KwIn | KwBreak | KwNext | KwReturn | KwRetry | KwRedo
    | KwBegin | KwRescue | KwEnsure | KwRaise | KwRetry2  // KwRetry2 reserved to avoid dup
    | KwAnd | KwOr | KwNot
    | KwAbstract | KwRequires | KwAsync | KwAwait
    | KwProperty | KwGetter | KwSetter
    | KwPublic | KwPrivate | KwProtected | KwInternal
    | KwAlias | KwVar | KwOf
    | KwNullSafety  // null_safety
    | KwWith        // receiver block
    | KwYield

    // --- Operators ---
    | Plus | Minus | Star | Slash | Percent | StarStar     // + - * / % **
    | Amp | Pipe | Caret | Tilde                           // & | ^ ~
    | LtLt | GtGt                                          // << >>
    | Eq | NotEq | Lt | LtEq | Gt | GtEq | Spaceship      // == != < <= > >= <=>
    | And | Or | Not2                                      // && || !
    | Assign                                               // =
    | PlusEq | MinusEq | StarEq | SlashEq | PercentEq     // += -= *= /= %=
    | StarStarEq | AmpEq | PipeEq | CaretEq               // **= &= |= ^=
    | LtLtEq | GtGtEq                                     // <<= >>=
    | AndEq | OrEq                                         // &&= ||=
    | Arrow                                                // ->
    | FatArrow                                             // =>
    | AmpersandDot                                         // &.
    | AmpersandColon                                       // &: (block-from-symbol shorthand)
    | QuestionMark                                         // ?
    | Bang                                                 // standalone ! (inside ident names it's part of Ident)
    | DotDot | DotDotDot                                   // .. ...
    | HatIndex                                             // ^ (from-end index, context-sensitive)

    // --- Punctuation ---
    | Dot          // .
    | Comma        // ,
    | Colon        // : (type annotation)
    | ColonColon   // :: (keyword arg marker OR namespace separator — parser disambiguates)
    | Semicolon    // ;
    | At           // @
    | Pound        // # (standalone, not inside string)
    | Backslash    // \ (line continuation)

    // --- Brackets ---
    | LParen | RParen    // ( )
    | LBracket | RBracket  // [ ]
    | LBrace | RBrace    // { }
    | Pipe2              // | (block parameter delimiter — same char as Pipe but contextual)

    // --- Structural ---
    /// A newline that acts as a statement terminator.
    | Newline
    | Eof

// ---------------------------------------------------------------------------
// Token record
// ---------------------------------------------------------------------------

type Token = {
    Kind : TokenKind
    Span : SourceSpan
}

let token kind span = { Kind = kind; Span = span }
