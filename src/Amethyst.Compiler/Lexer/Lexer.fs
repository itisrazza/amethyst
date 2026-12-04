module Amethyst.Compiler.Lexer.Lexer

open System
open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.Lexer.Token
open Amethyst.Compiler.Lexer.LexerError

// ---------------------------------------------------------------------------
// Lexer state
// ---------------------------------------------------------------------------

type private LexerState = {
    Source  : string
    File    : string
    mutable Pos    : int
    mutable Line   : int
    mutable Col    : int
    mutable Errors : LexerError list
}

let private create source file = {
    Source = source; File = file
    Pos = 0; Line = 1; Col = 1; Errors = []
}

// ---------------------------------------------------------------------------
// Character utilities
// ---------------------------------------------------------------------------

let private peek (s: LexerState) offset =
    let i = s.Pos + offset
    if i < s.Source.Length then ValueSome s.Source.[i] else ValueNone

let private current (s: LexerState) = peek s 0
let private next    (s: LexerState) = peek s 1

let private isAtEnd (s: LexerState) = s.Pos >= s.Source.Length

let private advance (s: LexerState) =
    if not (isAtEnd s) then
        let c = s.Source.[s.Pos]
        s.Pos <- s.Pos + 1
        if c = '\n' then s.Line <- s.Line + 1; s.Col <- 1
        else s.Col <- s.Col + 1

let private spanFrom (s: LexerState) startPos startLine startCol =
    { File = s.File; Line = startLine; Column = startCol
      Offset = startPos; Length = s.Pos - startPos }

let private addError (s: LexerState) err =
    s.Errors <- err :: s.Errors

// ---------------------------------------------------------------------------
// Keyword table
// ---------------------------------------------------------------------------

let private keywords =
    dict [
        "def",        KwDef;       "end",        KwEnd
        "do",         KwDo;        "class",      KwClass
        "struct",     KwStruct;    "enum",        KwEnum
        "mixin",      KwMixin;     "protocol",   KwProtocol
        "extension",  KwExtension; "namespace",  KwNamespace
        "use",        KwUse;       "include",    KwInclude
        "extend",     KwExtend;    "implements", KwImplements
        "new",        KwNew;       "self",       KwSelf
        "super",      KwSuper;     "nil",        KwNil
        "true",       KwTrue;      "false",      KwFalse
        "if",         KwIf;        "elsif",      KwElsif
        "else",       KwElse;      "unless",     KwUnless
        "then",       KwThen;      "case",       KwCase
        "when",       KwWhen;      "while",      KwWhile
        "until",      KwUntil;     "loop",       KwLoop
        "for",        KwFor;       "in",         KwIn
        "break",      KwBreak;     "next",       KwNext
        "return",     KwReturn;    "retry",      KwRetry
        "redo",       KwRedo;      "begin",      KwBegin
        "rescue",     KwRescue;    "ensure",     KwEnsure
        "raise",      KwRaise;     "and",        KwAnd
        "or",         KwOr;        "not",        KwNot
        "abstract",   KwAbstract;  "requires",   KwRequires
        "async",      KwAsync;     "await",      KwAwait
        "property",   KwProperty;  "getter",     KwGetter
        "setter",     KwSetter;    "public",     KwPublic
        "private",    KwPrivate;   "protected",  KwProtected
        "internal",   KwInternal;  "alias",      KwAlias
        "var",        KwVar;       "of",         KwOf
        "null_safety",KwNullSafety;"with",       KwWith
        "yield",      KwYield
    ]

/// The source spelling of a keyword token, if it is one. Used where keywords may
/// appear as method names (`obj.use`, `obj.class`).
let keywordName (kind: TokenKind) : string option =
    keywords |> Seq.tryFind (fun kv -> kv.Value = kind) |> Option.map (fun kv -> kv.Key)

// ---------------------------------------------------------------------------
// Helpers for numeric literals
// ---------------------------------------------------------------------------

let private isDigit c = c >= '0' && c <= '9'
let private isHexDigit c = isDigit c || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')
let private isBinDigit c = c = '0' || c = '1'
let private isOctDigit c = c >= '0' && c <= '7'
let private isIdentStart c = Char.IsLetter c || c = '_'
let private isIdentCont  c = Char.IsLetterOrDigit c || c = '_'

// ---------------------------------------------------------------------------
// String / character reading
// ---------------------------------------------------------------------------

/// Reads a standard escape sequence after the backslash has been consumed.
/// Returns (decoded char, error option).
let private readEscape (s: LexerState) span : char * LexerError option =
    match current s with
    | ValueSome 'n'  -> advance s; '\n', None
    | ValueSome 't'  -> advance s; '\t', None
    | ValueSome 'r'  -> advance s; '\r', None
    | ValueSome '\\' -> advance s; '\\', None
    | ValueSome '"'  -> advance s; '"',  None
    | ValueSome '\'' -> advance s; '\'', None
    | ValueSome '0'  -> advance s; '\000', None
    | ValueSome 'u'  ->
        advance s // consume 'u'
        let hexBuf = System.Text.StringBuilder()
        for _ in 1..4 do
            match current s with
            | ValueSome c when isHexDigit c -> hexBuf.Append(c) |> ignore; advance s
            | _ -> ()
        let hex = hexBuf.ToString()
        if hex.Length = 4 then
            char (Convert.ToInt32(hex, 16)), None
        else
            '?', Some (InvalidEscapeSequence ('u', span))
    | ValueSome 'x'  ->
        advance s // consume 'x'
        let hexBuf = System.Text.StringBuilder()
        for _ in 1..2 do
            match current s with
            | ValueSome c when isHexDigit c -> hexBuf.Append(c) |> ignore; advance s
            | _ -> ()
        let hex = hexBuf.ToString()
        if hex.Length = 2 then
            char (Convert.ToInt32(hex, 16)), None
        else
            '?', Some (InvalidEscapeSequence ('x', span))
    | ValueSome c ->
        advance s
        '?', Some (InvalidEscapeSequence (c, span))
    | ValueNone ->
        '?', None

/// Reads a double-quoted string (already consumed the opening `"`).
/// Returns the segment list.  Handles #{...} interpolation.
let private readDoubleString (s: LexerState) startSpan : StringSegment list =
    let segments = System.Collections.Generic.List<StringSegment>()
    let buf = System.Text.StringBuilder()

    let flushText () =
        if buf.Length > 0 then
            segments.Add(Text (buf.ToString()))
            buf.Clear() |> ignore

    let rec loop () =
        match current s with
        | ValueNone ->
            addError s (UnterminatedString startSpan)
        | ValueSome '"' ->
            advance s  // closing quote
        | ValueSome '#' when next s = ValueSome '{' ->
            flushText ()
            advance s; advance s  // consume #{
            segments.Add InterpolationStart
            // Scan until matching } at depth 0, tracking nested braces.
            let mutable depth = 1
            while depth > 0 && not (isAtEnd s) do
                match current s with
                | ValueSome '{' -> depth <- depth + 1; buf.Append('{') |> ignore; advance s
                | ValueSome '}' ->
                    depth <- depth - 1
                    if depth > 0 then buf.Append('}') |> ignore
                    advance s
                | ValueSome c   -> buf.Append(c) |> ignore; advance s
                | ValueNone     -> ()
            if depth > 0 then addError s (UnterminatedInterpolation startSpan)
            // The text inside the interpolation braces is the Amethyst expression source.
            // We store it as a single Text segment so the parser can sub-lex it.
            let inner = buf.ToString()
            buf.Clear() |> ignore
            if inner.Length > 0 then segments.Add(Text inner)
            segments.Add InterpolationEnd
            loop ()
        | ValueSome '\\' ->
            let escSpan = spanFrom s s.Pos s.Line s.Col
            advance s  // consume backslash
            let ch, err = readEscape s escSpan
            match err with Some e -> addError s e | None -> ()
            buf.Append(ch) |> ignore
            loop ()
        | ValueSome c ->
            buf.Append(c) |> ignore; advance s; loop ()
    loop ()
    flushText ()
    segments |> Seq.toList

/// Reads a single-quoted literal (already consumed the opening `'`).
/// Single quotes hold exactly one character or one escape sequence → CharLit.
/// Anything longer is kept as a RawStringLit so the parser can report it.
let private readSingleQuoted (s: LexerState) startSpan : TokenKind =
    let buf = System.Text.StringBuilder()
    let mutable chars = 0
    let rec loop () =
        match current s with
        | ValueNone | ValueSome '\n' ->
            addError s (UnterminatedString startSpan)
        | ValueSome '\'' ->
            advance s  // closing quote
        | ValueSome '\\' ->
            let escSpan = spanFrom s s.Pos s.Line s.Col
            advance s
            let ch, err = readEscape s escSpan
            match err with Some e -> addError s e | None -> ()
            buf.Append(ch) |> ignore
            chars <- chars + 1
            loop ()
        | ValueSome c ->
            buf.Append(c) |> ignore; chars <- chars + 1; advance s; loop ()
    loop ()
    let text = buf.ToString()
    if text.Length = 1 then CharLit text.[0]
    else RawStringLit text

/// Removes the common leading indentation from every non-blank line.
let private dedent (text: string) : string =
    let lines = text.Split('\n')
    let indentOf (l: string) = l.Length - l.TrimStart(' ', '\t').Length
    let nonBlank = lines |> Array.filter (fun l -> l.Trim().Length > 0)
    let minIndent = if nonBlank.Length = 0 then 0 else nonBlank |> Array.map indentOf |> Array.min
    lines
    |> Array.map (fun l -> if l.Length >= minIndent then l.Substring(minIndent) else l.TrimStart(' ', '\t'))
    |> String.concat "\n"

/// Splits text into interpolation segments, processing escapes (heredocs).
let private segmentize (s: LexerState) (text: string) span : StringSegment list =
    let segments = System.Collections.Generic.List<StringSegment>()
    let buf = System.Text.StringBuilder()
    let flush () =
        if buf.Length > 0 then
            segments.Add(Text (buf.ToString()))
            buf.Clear() |> ignore
    let mutable i = 0
    while i < text.Length do
        let c = text.[i]
        if c = '#' && i + 1 < text.Length && text.[i + 1] = '{' then
            flush ()
            segments.Add InterpolationStart
            i <- i + 2
            let mutable depth = 1
            let inner = System.Text.StringBuilder()
            while depth > 0 && i < text.Length do
                let d = text.[i]
                if d = '{' then depth <- depth + 1
                elif d = '}' then depth <- depth - 1
                if depth > 0 then inner.Append(d) |> ignore
                i <- i + 1
            if depth > 0 then addError s (UnterminatedInterpolation span)
            if inner.Length > 0 then segments.Add(Text (inner.ToString()))
            segments.Add InterpolationEnd
        elif c = '\\' && i + 1 < text.Length then
            let sub = create (text.Substring(i + 1)) s.File
            let ch, err = readEscape sub span
            match err with Some e -> addError s e | None -> ()
            buf.Append(ch) |> ignore
            i <- i + 1 + sub.Pos
        else
            buf.Append(c) |> ignore
            i <- i + 1
    flush ()
    segments |> Seq.toList

/// Reads a triple-quoted raw string `"""..."""`.
let private readTripleString (s: LexerState) startSpan : TokenKind =
    let buf = System.Text.StringBuilder()
    let rec loop () =
        if isAtEnd s then
            addError s (UnterminatedString startSpan)
        elif current s = ValueSome '"' && next s = ValueSome '"' && peek s 2 = ValueSome '"' then
            advance s; advance s; advance s  // consume closing """
        else
            buf.Append(s.Source.[s.Pos]) |> ignore
            advance s; loop ()
    loop ()
    let mutable text = buf.ToString().Replace("\r\n", "\n")
    // Leading and trailing newlines are stripped, and common indentation removed.
    let firstNl = text.IndexOf('\n')
    if firstNl >= 0 && text.Substring(0, firstNl).Trim().Length = 0 then
        text <- text.Substring(firstNl + 1)
    let lastNl = text.LastIndexOf('\n')
    if lastNl >= 0 && text.Substring(lastNl + 1).Trim().Length = 0 then
        text <- text.Substring(0, lastNl)
    RawStringLit (dedent text)

/// Reads a heredoc header (`<<~MARKER` or `<<~'MARKER'`, `<<` already consumed) and its
/// body, which starts on the line after the header (or after an earlier heredoc's body
/// on the same line). Returns the token and the offset just past the terminator line;
/// the rest of the header line is lexed normally.
let private readHeredoc (s: LexerState) (bodyStart: int) startLine startCol startOffset : TokenKind * int =
    let squiggly = current s = ValueSome '~'
    if squiggly then advance s
    let noInterp = current s = ValueSome '\''
    if noInterp then advance s
    let markerBuf = System.Text.StringBuilder()
    let rec readMarker () =
        match current s with
        | ValueSome c when Char.IsLetterOrDigit c || c = '_' ->
            markerBuf.Append(c) |> ignore; advance s; readMarker ()
        | _ -> ()
    readMarker ()
    if noInterp then
        match current s with ValueSome '\'' -> advance s | _ -> ()
    let marker = markerBuf.ToString()
    let src = s.Source
    let bodyBuf = System.Text.StringBuilder()
    let mutable pos = bodyStart
    let mutable found = false
    while not found && pos < src.Length do
        let lineEnd = match src.IndexOf('\n', pos) with -1 -> src.Length | i -> i
        let line = src.Substring(pos, lineEnd - pos).TrimEnd('\r')
        if line.Trim() = marker then found <- true
        else bodyBuf.Append(line).Append('\n') |> ignore
        pos <- min src.Length (lineEnd + 1)
    let span = { File = s.File; Line = startLine; Column = startCol; Offset = startOffset; Length = s.Pos - startOffset }
    if not found then addError s (UnterminatedHeredoc (marker, span))
    let body = if squiggly then dedent (bodyBuf.ToString()) else bodyBuf.ToString()
    // dedent keeps the final newline's empty line as ""; restore exact trailing newline
    let body = if body.EndsWith("\n") then body else body + (if bodyBuf.Length > 0 then "\n" else "")
    let kind = if noInterp then RawStringLit body else StringLit (segmentize s body span)
    kind, pos

// ---------------------------------------------------------------------------
// Numeric literals
// ---------------------------------------------------------------------------

let private readNumeric (s: LexerState) startPos startLine startCol : TokenKind =
    let buf = System.Text.StringBuilder()
    // Determine base
    let radix =
        if current s = ValueSome '0' then
            match next s with
            | ValueSome 'x' | ValueSome 'X' -> advance s; advance s; 16
            | ValueSome 'b' | ValueSome 'B' -> advance s; advance s; 2
            | ValueSome 'o' | ValueSome 'O' -> advance s; advance s; 8
            | _ -> 10
        else 10
    let isValidDigit c =
        match radix with
        | 16 -> isHexDigit c
        | 2  -> isBinDigit c
        | 8  -> isOctDigit c
        | _  -> isDigit c
    let rec readDigits () =
        match current s with
        | ValueSome '_' -> advance s; readDigits ()  // separator
        | ValueSome c when isValidDigit c -> buf.Append(c) |> ignore; advance s; readDigits ()
        | _ -> ()
    readDigits ()
    // Type suffix: u, L, UL (integers); f, d, m (any decimal literal)
    let readSuffix (isFloat: bool) =
        let isSuffixEnd i =
            match peek s i with
            | ValueSome c -> not (isIdentCont c)
            | ValueNone -> true
        let take n (text: string) = (for _ in 1..n do advance s); text
        let c0 = current s |> ValueOption.map Char.ToLowerInvariant
        let c1 = next s |> ValueOption.map Char.ToLowerInvariant
        match c0, c1 with
        | ValueSome 'u', ValueSome 'l' when not isFloat && isSuffixEnd 2 -> take 2 "UL"
        | ValueSome 'u', _ when not isFloat && isSuffixEnd 1 -> take 1 "u"
        | ValueSome 'l', _ when not isFloat && isSuffixEnd 1 -> take 1 "L"
        | ValueSome 'f', _ when radix = 10 && isSuffixEnd 1 -> take 1 "f"
        | ValueSome 'd', _ when radix = 10 && isSuffixEnd 1 -> take 1 "d"
        | ValueSome 'm', _ when radix = 10 && isSuffixEnd 1 -> take 1 "m"
        | _ -> ""
    // Float?
    let isFloat =
        radix = 10 &&
        current s = ValueSome '.' &&
        (match next s with ValueSome c -> isDigit c | ValueNone -> false)
    if isFloat then
        buf.Append('.') |> ignore; advance s  // consume '.'
        readDigits ()
        // Optional exponent
        match current s with
        | ValueSome 'e' | ValueSome 'E' ->
            buf.Append('e') |> ignore; advance s
            match current s with
            | ValueSome '+' | ValueSome '-' -> buf.Append(s.Source.[s.Pos]) |> ignore; advance s
            | _ -> ()
            readDigits ()
        | _ -> ()
        let suffix = readSuffix true
        let span = spanFrom s startPos startLine startCol
        match Double.TryParse(buf.ToString(), Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
        | true, v  -> if suffix = "" then FloatLit v else SuffixedNumLit (buf.ToString(), suffix)
        | false, _ -> addError s (InvalidNumericLiteral (buf.ToString(), span)); IntLit 0L
    else
        let suffix = readSuffix false
        let span = spanFrom s startPos startLine startCol
        let text = buf.ToString()
        if text.Length = 0 then
            addError s (InvalidNumericLiteral ("", span)); IntLit 0L
        else
            try
                let v = Convert.ToUInt64(text, radix)
                if suffix = "" then IntLit (int64 v) else SuffixedNumLit (string v, suffix)
            with _ ->
                addError s (InvalidNumericLiteral (text, span)); IntLit 0L

// ---------------------------------------------------------------------------
// Symbol literals
// ---------------------------------------------------------------------------

let private readSymbol (s: LexerState) : TokenKind =
    match current s with
    | ValueSome '"' ->
        advance s  // consume opening "
        let segs = readDoubleString s { File = s.File; Line = s.Line; Column = s.Col; Offset = s.Pos; Length = 0 }
        // For symbols, only plain text is supported (no interpolation)
        let name = segs |> List.choose (function Text t -> Some t | _ -> None) |> String.concat ""
        SymbolLit name
    | ValueSome c when isIdentStart c ->
        let buf = System.Text.StringBuilder()
        let rec loop () =
            match current s with
            | ValueSome c when isIdentCont c -> buf.Append(c) |> ignore; advance s; loop ()
            | ValueSome '?' | ValueSome '!' ->
                buf.Append(s.Source.[s.Pos]) |> ignore; advance s
            | _ -> ()
        loop ()
        SymbolLit (buf.ToString())
    | _ ->
        // Bare colon — not a symbol, just a colon token; handled by caller.
        Colon

// ---------------------------------------------------------------------------
// Regex literals  /pattern/flags
// ---------------------------------------------------------------------------

let private readRegex (s: LexerState) startSpan : TokenKind =
    let pat = System.Text.StringBuilder()
    let rec loop () =
        match current s with
        | ValueNone ->
            addError s (UnterminatedRegex startSpan)
        | ValueSome '/' ->
            advance s
        | ValueSome '\\' ->
            advance s
            match current s with
            | ValueSome c -> pat.Append('\\') |> ignore; pat.Append(c) |> ignore; advance s
            | ValueNone   -> ()
            loop ()
        | ValueSome c ->
            pat.Append(c) |> ignore; advance s; loop ()
    loop ()
    // Read flags
    let flags = System.Text.StringBuilder()
    let rec readFlags () =
        match current s with
        | ValueSome c when "imsxu".Contains(c) ->
            flags.Append(c) |> ignore; advance s; readFlags ()
        | _ -> ()
    readFlags ()
    RegexLit (pat.ToString(), flags.ToString())

// ---------------------------------------------------------------------------
// Identifiers
// ---------------------------------------------------------------------------

let private readIdent (s: LexerState) (firstChar: char) : TokenKind =
    let buf = System.Text.StringBuilder()
    buf.Append(firstChar) |> ignore
    let rec loop () =
        match current s with
        | ValueSome c when isIdentCont c -> buf.Append(c) |> ignore; advance s; loop ()
        | _ -> ()
    loop ()
    // Allow trailing ? or ! as part of method name identifiers (but not keywords)
    let hasSuffix =
        match current s with
        | ValueSome '?' | ValueSome '!' ->
            // '?' is not part of the name if followed by '.' or ':' (ternary context)
            // '!' is not part of the name if it's a standalone '!=' context
            // Heuristic: consume if followed by a non-ident, non-eq char
            let suffix = s.Source.[s.Pos]
            let afterSuffix = peek s 1
            match suffix, afterSuffix with
            | '?', _ ->
                buf.Append('?') |> ignore; advance s; true
            | '!', ValueSome '=' ->
                // != — do NOT consume the !
                false
            | '!', _ ->
                buf.Append('!') |> ignore; advance s; true
            | _ -> false
        | _ -> false
    let name = buf.ToString()
    // Only plain identifiers (no ? or !) are checked against the keyword table.
    if not hasSuffix then
        match keywords.TryGetValue(name) with
        | true, kw -> kw
        | _ ->
            match name with
            | "true"  -> TrueLit
            | "false" -> FalseLit
            | "nil"   -> NilLit
            | _       -> Ident name
    else
        Ident name

// ---------------------------------------------------------------------------
// Significant-newline tracking
// ---------------------------------------------------------------------------

/// After emitting this kind of token, a following newline IS significant (statement end).
let private endsStatement = function
    | Ident _ | IntLit _ | FloatLit _ | SuffixedNumLit _ | StringLit _ | RawStringLit _ | CharLit _
    | SymbolLit _ | RegexLit _ | TrueLit | FalseLit | NilLit
    | KwEnd | KwBreak | KwNext | KwReturn | KwRetry | KwSelf | KwSuper | KwNew
    | RParen | RBracket | RBrace
    | KwTrue | KwFalse | KwNil | KwRaise | KwYield | KwRedo -> true
    | _ -> false

// ---------------------------------------------------------------------------
// Main tokenise function
// ---------------------------------------------------------------------------

/// Tokenises `source` and returns `(tokens, errors)`.
/// The token stream always ends with an `Eof` token.
let tokenise (source: string) (file: string) : Token list * LexerError list =
    let s = create source file
    let tokens = System.Collections.Generic.List<Token>()
    let mutable lastKind : TokenKind option = None
    let mutable bracketDepth = 0
    // Heredoc bodies on the current line: where the next body starts, and where
    // lexing resumes once the header line's newline is reached.
    let mutable heredocResume : int option = None

    let emit kind =
        let span = { File = file; Line = s.Line; Column = s.Col; Offset = s.Pos; Length = 0 }
        tokens.Add({ Kind = kind; Span = span })
        lastKind <- Some kind

    let emitSpanned kind span =
        match kind with
        | LParen | LBracket | LBrace -> bracketDepth <- bracketDepth + 1
        | RParen | RBracket | RBrace -> bracketDepth <- bracketDepth - 1
        | _ -> ()
        tokens.Add({ Kind = kind; Span = span })
        lastKind <- Some kind

    let skipLineComment () =
        while not (isAtEnd s) && current s <> ValueSome '\n' do advance s

    while not (isAtEnd s) do
        let startPos  = s.Pos
        let startLine = s.Line
        let startCol  = s.Col

        let mk kind =
            let span = spanFrom s startPos startLine startCol
            emitSpanned kind span

        match current s with
        // --- Whitespace (non-newline) ---
        | ValueSome ' ' | ValueSome '\t' | ValueSome '\r' -> advance s

        // --- Line comment ---
        | ValueSome '#' when next s <> ValueSome '{' ->
            advance s; skipLineComment ()

        // --- Newline (significant?) ---
        | ValueSome '\n' ->
            advance s
            match lastKind with
            | Some k when endsStatement k && bracketDepth = 0 ->
                let span = spanFrom s startPos startLine startCol
                emitSpanned Newline span
            | _ -> ()
            match heredocResume with
            | Some resume ->
                // Skip over the heredoc bodies that followed this line
                while s.Pos < resume do advance s
                heredocResume <- None
            | None -> ()

        // --- Line continuation ---
        | ValueSome '\\' when next s = ValueSome '\n' ->
            advance s; advance s  // skip both \ and \n

        // --- String literals ---
        | ValueSome '"' ->
            advance s
            let span = spanFrom s startPos startLine startCol
            if current s = ValueSome '"' && next s = ValueSome '"' then
                advance s; advance s  // consume remaining ""
                mk (readTripleString s span)
            else
                let segs = readDoubleString s span
                let span2 = spanFrom s startPos startLine startCol
                emitSpanned (StringLit segs) span2

        | ValueSome '\'' ->
            advance s
            let span = spanFrom s startPos startLine startCol
            mk (readSingleQuoted s span)

        // --- Heredoc ---
        | ValueSome '<' when next s = ValueSome '<' ->
            advance s; advance s  // consume <<
            let startsHeredoc =
                match current s, next s with
                | ValueSome '~', ValueSome c -> c = '\'' || isIdentStart c
                | _ -> false
            if startsHeredoc then
                let bodyStart =
                    match heredocResume with
                    | Some r -> r
                    | None ->
                        match s.Source.IndexOf('\n', s.Pos) with
                        | -1 -> s.Source.Length
                        | i -> i + 1
                let kind, resume = readHeredoc s bodyStart startLine startCol startPos
                heredocResume <- Some resume
                mk kind
            else
                // It's a << operator, not a heredoc
                match current s with
                | ValueSome '=' -> advance s; mk LtLtEq
                | _ -> mk LtLt

        // --- Regex literal: /pattern/ (only after specific token contexts) ---
        // A / is a regex literal if it appears at start of expression (after operator, (, [, , etc.)
        | ValueSome '/' ->
            let isRegexContext =
                match lastKind with
                | None -> true
                | Some (Ident _ | KwSelf) ->
                    // `puts /re/` — after an identifier, a slash preceded by a space and
                    // not followed by one starts a regex; `a / b` and `a/b` divide.
                    let spaceBefore = startPos > 0 && (s.Source.[startPos - 1] = ' ' || s.Source.[startPos - 1] = '\t')
                    let spaceAfter =
                        match next s with
                        | ValueSome ' ' | ValueSome '=' -> true
                        | _ -> false
                    spaceBefore && not spaceAfter
                | Some (IntLit _ | FloatLit _ | SuffixedNumLit _ | RParen | RBracket | RBrace | StringLit _ | RawStringLit _ | CharLit _ | KwEnd) -> false
                | Some _ -> true
            if isRegexContext then
                advance s
                let span = spanFrom s startPos startLine startCol
                mk (readRegex s span)
            else
                advance s
                match current s with
                | ValueSome '=' -> advance s; mk SlashEq
                | _ -> mk Slash

        // --- Symbols: :name or :"name" ---
        | ValueSome ':' ->
            advance s
            match current s with
            | ValueSome ':' ->
                advance s; mk ColonColon
            | ValueSome c when isIdentStart c || c = '"' ->
                let kind = readSymbol s
                mk kind
            | _ ->
                mk Colon

        // --- Numeric literals ---
        | ValueSome c when isDigit c ->
            let kind = readNumeric s startPos startLine startCol
            let span = spanFrom s startPos startLine startCol
            emitSpanned kind span

        // --- Identifiers and keywords ---
        | ValueSome c when isIdentStart c ->
            advance s
            let kind = readIdent s c
            mk kind

        // --- @ prefix ---
        | ValueSome '@' ->
            advance s
            // @instance_var or @[ attribute
            match current s with
            | ValueSome '[' ->
                mk At  // parser will see At then LBracket
            | ValueSome c when isIdentStart c ->
                let buf = System.Text.StringBuilder()
                buf.Append('@') |> ignore
                buf.Append(c) |> ignore; advance s
                let rec loop () =
                    match current s with
                    | ValueSome c when isIdentCont c -> buf.Append(c) |> ignore; advance s; loop ()
                    | _ -> ()
                loop ()
                mk (Ident (buf.ToString()))
            | _ ->
                mk At

        // --- Operators and punctuation ---
        | ValueSome '+' -> advance s; (match current s with ValueSome '=' -> advance s; mk PlusEq | _ -> mk Plus)
        | ValueSome '-' ->
            advance s
            match current s with
            | ValueSome '>' -> advance s; mk Arrow
            | ValueSome '=' -> advance s; mk MinusEq
            | _ -> mk Minus
        | ValueSome '*' ->
            advance s
            match current s with
            | ValueSome '*' ->
                advance s
                match current s with ValueSome '=' -> advance s; mk StarStarEq | _ -> mk StarStar
            | ValueSome '=' -> advance s; mk StarEq
            | _ -> mk Star
        | ValueSome '%' ->
            advance s
            match current s with
            | ValueSome '=' ->
                advance s; mk PercentEq
            | ValueSome 'w' | ValueSome 'i' ->
                // %w[ ... ] and %i[ ... ] word/symbol list literals
                let isSymbol = s.Source.[s.Pos] = 'i'
                advance s  // consume w or i
                match current s with
                | ValueSome '[' ->
                    advance s  // consume [
                    let items = System.Collections.Generic.List<string>()
                    let buf = System.Text.StringBuilder()
                    let rec loop () =
                        match current s with
                        | ValueNone | ValueSome ']' -> ()
                        | ValueSome ' ' | ValueSome '\t' | ValueSome '\n' ->
                            if buf.Length > 0 then items.Add(buf.ToString()); buf.Clear() |> ignore
                            advance s; loop ()
                        | ValueSome c -> buf.Append(c) |> ignore; advance s; loop ()
                    loop ()
                    if buf.Length > 0 then items.Add(buf.ToString())
                    match current s with ValueSome ']' -> advance s | _ -> ()
                    let span = spanFrom s startPos startLine startCol
                    emitSpanned LBracket span
                    for item in items do
                        let ispan = spanFrom s startPos startLine startCol
                        if isSymbol then emitSpanned (SymbolLit item) ispan
                        else emitSpanned (StringLit [Text item]) ispan
                        emitSpanned Comma ispan
                    emitSpanned RBracket (spanFrom s startPos startLine startCol)
                | _ -> mk Percent
            | _ -> mk Percent
        | ValueSome '&' ->
            advance s
            match current s with
            | ValueSome '.' -> advance s; mk AmpersandDot
            | ValueSome ':' -> advance s; mk AmpersandColon
            | ValueSome '&' ->
                advance s
                match current s with ValueSome '=' -> advance s; mk AndEq | _ -> mk And
            | ValueSome '=' -> advance s; mk AmpEq
            | _ -> mk Amp
        | ValueSome '|' ->
            advance s
            match current s with
            | ValueSome '|' ->
                advance s
                match current s with ValueSome '=' -> advance s; mk OrEq | _ -> mk Or
            | ValueSome '=' -> advance s; mk PipeEq
            | _ -> mk Pipe
        | ValueSome '^' -> advance s; (match current s with ValueSome '=' -> advance s; mk CaretEq | _ -> mk Caret)
        | ValueSome '~' -> advance s; mk Tilde
        | ValueSome '>' ->
            advance s
            match current s with
            | ValueSome '>' -> advance s; (match current s with ValueSome '=' -> advance s; mk GtGtEq | _ -> mk GtGt)
            | ValueSome '=' -> advance s; mk GtEq
            | _ -> mk Gt
        | ValueSome '<' ->
            advance s
            match current s with
            | ValueSome '=' ->
                advance s
                match current s with ValueSome '>' -> advance s; mk Spaceship | _ -> mk LtEq
            | _ -> mk Lt
        | ValueSome '=' ->
            advance s
            match current s with
            | ValueSome '=' -> advance s; mk Eq
            | ValueSome '>' -> advance s; mk FatArrow
            | _ -> mk Assign
        | ValueSome '!' ->
            advance s
            match current s with
            | ValueSome '=' -> advance s; mk NotEq
            | _ -> mk Not2
        | ValueSome '.' ->
            advance s
            match current s with
            | ValueSome '.' ->
                advance s
                match current s with ValueSome '.' -> advance s; mk DotDotDot | _ -> mk DotDot
            | _ -> mk Dot
        | ValueSome '?' -> advance s; mk QuestionMark
        | ValueSome '(' -> advance s; mk LParen
        | ValueSome ')' -> advance s; mk RParen
        | ValueSome '[' -> advance s; mk LBracket
        | ValueSome ']' -> advance s; mk RBracket
        | ValueSome '{' -> advance s; mk LBrace
        | ValueSome '}' -> advance s; mk RBrace
        | ValueSome ',' -> advance s; mk Comma
        | ValueSome ';' -> advance s; mk Semicolon

        | ValueSome c ->
            let span = spanFrom s startPos startLine startCol
            addError s (UnexpectedCharacter (c, span))
            advance s

        | ValueNone -> ()

    // Final EOF
    let eofSpan = { File = file; Line = s.Line; Column = s.Col; Offset = s.Pos; Length = 0 }
    tokens.Add({ Kind = Eof; Span = eofSpan })
    tokens |> Seq.toList, List.rev s.Errors
