module Amethyst.Compiler.Parser.Parser

open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.Lexer.Token
open Amethyst.Compiler.Parser.Ast
open Amethyst.Compiler.Parser.ParseError

// ---------------------------------------------------------------------------
// Parser state
// ---------------------------------------------------------------------------

type private ParserState = {
    Tokens  : Token array
    mutable Pos    : int
    mutable Errors : ParseError list
}

let private create tokens = { Tokens = tokens; Pos = 0; Errors = [] }

let private peek (p: ParserState) offset =
    let i = p.Pos + offset
    if i < p.Tokens.Length then p.Tokens.[i] else p.Tokens.[p.Tokens.Length - 1]

let private current (p: ParserState) = peek p 0
let private currentKind p = (current p).Kind
let private currentSpan p = (current p).Span

let private advance (p: ParserState) =
    let t = current p
    if t.Kind <> Eof then p.Pos <- p.Pos + 1
    t

let private check (p: ParserState) kind = (currentKind p) = kind

let private matchTok (p: ParserState) kind =
    if check p kind then advance p |> ignore; true else false

let private skipNewlines (p: ParserState) =
    while check p Newline do advance p |> ignore

let private addError (p: ParserState) err =
    p.Errors <- err :: p.Errors

let private expect (p: ParserState) kind desc =
    if check p kind then advance p
    else
        addError p (UnexpectedToken (currentKind p, desc, currentSpan p))
        current p  // return current (don't advance)

let private expectNewlineOrSemi (p: ParserState) =
    match currentKind p with
    | Newline | Semicolon -> advance p |> ignore
    | Eof -> ()
    | kind -> addError p (UnexpectedToken (kind, "newline or ';'", currentSpan p))

let private zeroSpan p = currentSpan p

// ---------------------------------------------------------------------------
// Forward declarations (F# requires these for mutual recursion)
// ---------------------------------------------------------------------------

let rec private parseExpr (p: ParserState) : Expr =
    parseAssign p

// ---------------------------------------------------------------------------
// Type references
// ---------------------------------------------------------------------------

and private parseTypeRef (p: ParserState) : TypeRef =
    let mutable result = parseSimpleType p
    // Check for ? suffix
    if check p QuestionMark then
        advance p |> ignore
        result <- Nullable result
    result

and private parseSimpleType (p: ParserState) : TypeRef =
    match currentKind p with
    | KwSelf  -> advance p |> ignore; SelfType
    | KwSuper -> advance p |> ignore; SuperType
    | LParen  ->
        // Function type: (T, U) -> R or () -> Void
        advance p |> ignore  // (
        let ``params`` = parseTypeList p
        expect p RParen "')'" |> ignore
        expect p Arrow "->" |> ignore
        let ret = parseTypeRef p
        // Check for 'with ReceiverType'
        let receiver =
            if check p KwWith then
                advance p |> ignore
                Some (parseTypeRef p)
            else None
        Function (``params``, ret, receiver)
    | Ident name ->
        advance p |> ignore
        // An identifier ending with '?' was lexed as a single token — strip it and mark nullable
        let baseName = if name.EndsWith("?") then name.[0..name.Length - 2] else name
        let wasNullableSuffix = name.EndsWith("?")
        // Check for namespace qualifier: MyApp::Models::User
        let mutable result = Named (baseName, [])
        while check p ColonColon do
            advance p |> ignore
            match currentKind p with
            | Ident next ->
                advance p |> ignore
                result <- Qualified (baseName, Named (next, []))  // simplified; full nesting handled below
            | _ -> ()
        // Parse generic args: Array[T], Hash[K, V]
        if check p LBracket then
            advance p |> ignore
            let args = parseTypeList p
            expect p RBracket "']'" |> ignore
            // Re-wrap with generic args
            result <- Named (baseName, args)
        if wasNullableSuffix then Nullable result else result
    | _ ->
        addError p (InvalidSyntax ("Expected a type", currentSpan p))
        Inferred

and private parseTypeList (p: ParserState) : TypeRef list =
    if check p RParen || check p RBracket || check p Eof then []
    else
        let first = parseTypeRef p
        let rest =
            let mutable acc = []
            while check p Comma do
                advance p |> ignore
                acc <- parseTypeRef p :: acc
            List.rev acc
        first :: rest

// ---------------------------------------------------------------------------
// Attributes
// ---------------------------------------------------------------------------

and private parseAttribute (p: ParserState) : Attribute =
    // Consumed: @[
    let span = currentSpan p
    expect p LBracket "']'" |> ignore
    let name =
        match currentKind p with
        | Ident n -> advance p |> ignore; n
        | _ -> addError p (InvalidSyntax ("Expected attribute name", currentSpan p)); "?"
    let args, namedArgs =
        if matchTok p LParen then
            let mutable args = []
            let mutable namedArgs = []
            while not (check p RParen) && not (check p Eof) do
                // Named arg?
                match currentKind p, (peek p 1).Kind with
                | Ident lbl, Colon ->
                    advance p |> ignore; advance p |> ignore
                    namedArgs <- (lbl, parseExpr p) :: namedArgs
                | _ ->
                    args <- parseExpr p :: args
                if check p Comma then advance p |> ignore
            expect p RParen "')'" |> ignore
            List.rev args, List.rev namedArgs
        else [], []
    expect p RBracket "']'" |> ignore
    { Name = name; Args = args; NamedArgs = namedArgs; Span = span }

// ---------------------------------------------------------------------------
// Parameters
// ---------------------------------------------------------------------------

and private parseParam (p: ParserState) : Param =
    let span = currentSpan p
    match currentKind p with
    | Star ->
        advance p |> ignore
        let name, typeAnnot =
            match currentKind p with
            | Ident n ->
                advance p |> ignore
                let t = if check p Colon then advance p |> ignore; parseTypeRef p else Inferred
                n, t
            | _ -> "_splat", Inferred
        { Name = name; Kind = Variadic; TypeAnnot = typeAnnot; Default = None; ShortAssign = false; Span = span }
    | StarStar ->
        advance p |> ignore
        let name =
            match currentKind p with
            | Ident n -> advance p |> ignore; n
            | _ -> "_kwargs"
        { Name = name; Kind = VariadicKw; TypeAnnot = Inferred; Default = None; ShortAssign = false; Span = span }
    | Amp ->
        advance p |> ignore
        let name =
            match currentKind p with
            | Ident n -> advance p |> ignore; n
            | _ -> "_block"
        let typeAnnot =
            if check p Colon then advance p |> ignore; parseTypeRef p else Inferred
        { Name = name; Kind = BlockParam; TypeAnnot = typeAnnot; Default = None; ShortAssign = false; Span = span }
    | At ->
        // @name shorthand for initialize
        advance p |> ignore
        match currentKind p with
        | Ident n ->
            advance p |> ignore
            let typeAnnot =
                if check p Colon then advance p |> ignore; parseTypeRef p else Inferred
            { Name = "@" + n; Kind = Positional; TypeAnnot = typeAnnot; Default = None; ShortAssign = true; Span = span }
        | _ ->
            addError p (InvalidSyntax ("Expected instance variable name after '@' in parameter", currentSpan p))
            { Name = "_"; Kind = Positional; TypeAnnot = Inferred; Default = None; ShortAssign = false; Span = span }
    | Ident name ->
        advance p |> ignore
        match currentKind p with
        | ColonColon ->
            // Keyword argument: name:: Type
            advance p |> ignore
            let typeAnnot = parseTypeRef p
            let def =
                if matchTok p TokenKind.Assign then Some (parseExpr p) else None
            { Name = name; Kind = Keyword; TypeAnnot = typeAnnot; Default = def; ShortAssign = false; Span = span }
        | Colon ->
            // Positional with type annotation: name: Type
            advance p |> ignore
            let typeAnnot = parseTypeRef p
            let def =
                if matchTok p TokenKind.Assign then Some (parseExpr p) else None
            { Name = name; Kind = Positional; TypeAnnot = typeAnnot; Default = def; ShortAssign = false; Span = span }
        | _ ->
            // Positional with no annotation
            { Name = name; Kind = Positional; TypeAnnot = Inferred; Default = None; ShortAssign = false; Span = span }
    | _ ->
        addError p (InvalidSyntax ("Expected parameter name", currentSpan p))
        advance p |> ignore
        { Name = "_"; Kind = Positional; TypeAnnot = Inferred; Default = None; ShortAssign = false; Span = span }

and private parseParamList (p: ParserState) : Param list =
    if check p RParen || check p Pipe || check p Eof then []
    else
        let first = parseParam p
        let mutable acc = [first]
        while check p Comma do
            advance p |> ignore
            skipNewlines p
            acc <- parseParam p :: acc
        List.rev acc

// ---------------------------------------------------------------------------
// Block parsing
// ---------------------------------------------------------------------------

and private parseBlock (p: ParserState) : Block option =
    let span = currentSpan p
    match currentKind p with
    | LBrace ->
        advance p |> ignore  // {
        let ``params`` = parseBlockParams p
        skipNewlines p
        let body = parseBody p [RBrace]
        expect p RBrace "'}'" |> ignore
        Some { Params = ``params``; Body = body; IsDoEnd = false; Span = span }
    | KwDo ->
        advance p |> ignore  // do
        let ``params`` = parseBlockParams p
        skipNewlines p
        let body = parseBody p [KwEnd]
        expect p KwEnd "'end'" |> ignore
        Some { Params = ``params``; Body = body; IsDoEnd = true; Span = span }
    | _ -> None

and private parseBlockParams (p: ParserState) : DestructureTarget list =
    if check p Pipe then
        advance p |> ignore  // opening |
        let ``params`` =
            if check p Pipe then []
            else
                let first = parseDestructureTarget p
                let mutable acc = [first]
                while check p Comma do
                    advance p |> ignore
                    acc <- parseDestructureTarget p :: acc
                List.rev acc
        expect p Pipe "closing '|'" |> ignore
        ``params``
    else []

// ---------------------------------------------------------------------------
// Destructure targets
// ---------------------------------------------------------------------------

and private parseDestructureTarget (p: ParserState) : DestructureTarget =
    match currentKind p with
    | Ident "_" ->
        advance p |> ignore; Discard
    | Ident name ->
        advance p |> ignore
        let typeAnnot =
            if check p Colon then advance p |> ignore; parseTypeRef p else Inferred
        BindTarget (name, typeAnnot)
    | Star ->
        advance p |> ignore
        let inner = parseDestructureTarget p
        SplatTarget inner
    | LParen ->
        advance p |> ignore
        let items =
            let first = parseDestructureTarget p
            let mutable acc = [first]
            while check p Comma do
                advance p |> ignore
                acc <- parseDestructureTarget p :: acc
            List.rev acc
        expect p RParen "')'" |> ignore
        TupleTarget items
    | _ ->
        BindTarget ("_", Inferred)

// ---------------------------------------------------------------------------
// Body: sequence of statements until a stopper token
// ---------------------------------------------------------------------------

and private parseBody (p: ParserState) (stoppers: TokenKind list) : Expr list =
    let mutable stmts = []
    let isStop () = List.contains (currentKind p) stoppers || check p Eof
    while not (isStop ()) do
        skipNewlines p
        if not (isStop ()) then
            stmts <- parseStatement p :: stmts
            match currentKind p with
            | Newline | Semicolon -> advance p |> ignore
            | _ -> ()
    List.rev stmts

and private parseStatement (p: ParserState) : Expr =
    let span = currentSpan p
    match currentKind p with
    | KwReturn ->
        advance p |> ignore
        let value =
            match currentKind p with
            | Newline | Semicolon | Eof | KwEnd | KwElse | KwElsif | KwWhen | KwEnsure | KwRescue
            | KwIf | KwUnless -> None
            | _ -> Some (parseExpr p)
        let expr = Return (value, span)
        parsePostfix p expr
    | KwBreak ->
        advance p |> ignore
        let value =
            match currentKind p with
            | Newline | Semicolon | Eof | KwEnd | KwIf | KwUnless -> None
            | _ -> Some (parseExpr p)
        parsePostfix p (Break (value, span))
    | KwNext ->
        advance p |> ignore
        let value =
            match currentKind p with
            | Newline | Semicolon | Eof | KwEnd | KwIf | KwUnless -> None
            | _ -> Some (parseExpr p)
        parsePostfix p (Next (value, span))
    | KwRaise ->
        advance p |> ignore
        let exn = parseExpr p
        parsePostfix p (Raise (exn, span))
    | KwRetry -> advance p |> ignore; Retry span
    | _ -> parseExpr p

// ---------------------------------------------------------------------------
// Expression hierarchy (precedence climbing)
// ---------------------------------------------------------------------------

and private exprToBindTarget (e: Expr) : DestructureTarget =
    match e with
    | LocalRef (n, _)    -> BindTarget (n, Inferred)
    | InstanceVar (n, _) -> BindTarget (n, Inferred)
    | _                  -> Discard

and private parseAssign (p: ParserState) : Expr =
    let span = currentSpan p
    let left = parseTernary p
    // Multi-assignment: a, b = rhs
    if check p Comma then
        match left with
        | LocalRef _ | InstanceVar _ ->
            let mutable targets = [exprToBindTarget left]
            while check p Comma do
                advance p |> ignore
                targets <- exprToBindTarget (parseTernary p) :: targets
            if check p TokenKind.Assign then
                advance p |> ignore
                MultiAssign (List.rev targets, parseAssign p, span)
            else
                left  // not actually a multi-assign; return what we have
        | _ -> left
    elif check p TokenKind.Assign then
        advance p |> ignore
        let right = parseAssign p
        match left with
        | LocalRef (n, _)    -> Ast.Assign (LocalTarget n, right, span)
        | InstanceVar (n, _) -> Ast.Assign (InstanceVarTarget n, right, span)
        | Index (r, i, _)    -> Ast.Assign (IndexTarget (r, i), right, span)
        | Call (Some r, name, [], [], None, _) -> Ast.Assign (PropertyTarget (r, name), right, span)
        | _ -> left
    else
        match currentKind p with
        | PlusEq | MinusEq | StarEq | SlashEq | PercentEq | StarStarEq
        | AmpEq | PipeEq | CaretEq | LtLtEq | GtGtEq | AndEq | OrEq ->
            let opTok = advance p
            let op = match opTok.Kind with
                     | PlusEq  -> "+" | MinusEq -> "-" | StarEq  -> "*"
                     | SlashEq -> "/" | PercentEq -> "%" | StarStarEq -> "**"
                     | AmpEq   -> "&" | PipeEq  -> "|" | CaretEq -> "^"
                     | LtLtEq  -> "<<" | GtGtEq -> ">>" | AndEq -> "&&"
                     | OrEq    -> "||" | _ -> "?"
            let right = parseAssign p
            let target =
                match left with
                | LocalRef (n, _)    -> LocalTarget n
                | InstanceVar (n, _) -> InstanceVarTarget n
                | Index (r, i, _)    -> IndexTarget (r, i)
                | Call (Some r, name, [], [], None, _) -> PropertyTarget (r, name)
                | _ -> LocalTarget "_"
            OpAssign (op, target, right, span)
        | _ -> left

and private parseTernary (p: ParserState) : Expr =
    let span = currentSpan p
    let left = parseOr p
    if check p QuestionMark then
        advance p |> ignore
        let thenE = parseExpr p
        expect p Colon "':'" |> ignore
        let elseE = parseTernary p
        Ternary (left, thenE, elseE, span)
    else left

and private parseOr (p: ParserState) : Expr =
    let mutable left = parseAnd p
    while check p Or || check p KwOr do
        let span = currentSpan p
        advance p |> ignore
        let right = parseAnd p
        left <- BinaryOp ("||", left, right, span)
    left

and private parseAnd (p: ParserState) : Expr =
    let mutable left = parseNot p
    while check p And || check p KwAnd do
        let span = currentSpan p
        advance p |> ignore
        let right = parseNot p
        left <- BinaryOp ("&&", left, right, span)
    left

and private parseNot (p: ParserState) : Expr =
    let span = currentSpan p
    if check p Not2 || check p KwNot then
        advance p |> ignore
        UnaryOp ("!", parseNot p, span)
    else parseComparison p

and private parseComparison (p: ParserState) : Expr =
    let mutable left = parseRange p
    let isCompOp () =
        match currentKind p with
        | Eq | NotEq | Lt | LtEq | Gt | GtEq | Spaceship -> true | _ -> false
    while isCompOp () do
        let span = currentSpan p
        let op = match (advance p).Kind with
                 | Eq -> "==" | NotEq -> "!=" | Lt -> "<" | LtEq -> "<="
                 | Gt -> ">" | GtEq -> ">=" | Spaceship -> "<=>" | _ -> "?"
        let right = parseRange p
        left <- BinaryOp (op, left, right, span)
    left

and private parseRange (p: ParserState) : Expr =
    let span = currentSpan p
    let left = parseBitOr p
    match currentKind p with
    | DotDot    -> advance p |> ignore; RangeLiteral (left, parseBitOr p, false, span)
    | DotDotDot -> advance p |> ignore; RangeLiteral (left, parseBitOr p, true, span)
    | _ -> left

and private parseBitOr (p: ParserState) : Expr =
    let mutable left = parseBitAnd p
    while check p Pipe || check p Caret do
        let span = currentSpan p
        let op = if check p Pipe then "|" else "^"
        advance p |> ignore
        left <- BinaryOp (op, left, parseBitAnd p, span)
    left

and private parseBitAnd (p: ParserState) : Expr =
    let mutable left = parseBitShift p
    while check p Amp do
        let span = currentSpan p
        advance p |> ignore
        left <- BinaryOp ("&", left, parseBitShift p, span)
    left

and private parseBitShift (p: ParserState) : Expr =
    let mutable left = parseAdd p
    while check p LtLt || check p GtGt do
        let span = currentSpan p
        let op = if check p LtLt then "<<" else ">>"
        advance p |> ignore
        left <- BinaryOp (op, left, parseAdd p, span)
    left

and private parseAdd (p: ParserState) : Expr =
    let mutable left = parseMul p
    while check p Plus || check p Minus do
        let span = currentSpan p
        let op = if check p Plus then "+" else "-"
        advance p |> ignore
        left <- BinaryOp (op, left, parseMul p, span)
    left

and private parseMul (p: ParserState) : Expr =
    let mutable left = parseUnary p
    while check p Star || check p Slash || check p Percent do
        let span = currentSpan p
        let op = match currentKind p with Star -> "*" | Slash -> "/" | _ -> "%"
        advance p |> ignore
        left <- BinaryOp (op, left, parseUnary p, span)
    left

and private parseUnary (p: ParserState) : Expr =
    let span = currentSpan p
    match currentKind p with
    | Minus -> advance p |> ignore; UnaryOp ("-", parsePower p, span)
    | Plus  -> advance p |> ignore; UnaryOp ("+", parsePower p, span)
    | Tilde -> advance p |> ignore; UnaryOp ("~", parsePower p, span)
    | _     -> parsePower p

and private parsePower (p: ParserState) : Expr =
    let span = currentSpan p
    let left = parsePostfixExpr p
    if check p StarStar then
        advance p |> ignore
        BinaryOp ("**", left, parseUnary p, span)  // right-assoc
    else left

// ---------------------------------------------------------------------------
// Postfix: postfix if/unless on statement expressions
// ---------------------------------------------------------------------------

and private parsePostfix (p: ParserState) (expr: Expr) : Expr =
    let span = currentSpan p
    match currentKind p with
    | KwIf ->
        advance p |> ignore
        let cond = parseExpr p
        PostfixIf (expr, cond, span)
    | KwUnless ->
        advance p |> ignore
        let cond = parseExpr p
        PostfixUnless (expr, cond, span)
    | _ -> expr

// ---------------------------------------------------------------------------
// Postfix expressions: calls, indexing, member access, safe navigation
// ---------------------------------------------------------------------------

and private parsePostfixExpr (p: ParserState) : Expr =
    let mutable expr = parsePrimary p
    let mutable cont = true
    while cont do
        let span = currentSpan p
        match currentKind p with
        | Dot ->
            advance p |> ignore
            let name =
                match currentKind p with
                | Ident n -> advance p |> ignore; n
                | KwNew   -> advance p |> ignore; "new"
                | _       ->
                    addError p (InvalidSyntax ("Expected method name after '.'", span))
                    advance p |> ignore; "?"
            let typeArgs = parseTypeArgs p
            let args, block =
                if check p LParen then
                    advance p |> ignore
                    let a = parseCallArgs p
                    expect p RParen "')'" |> ignore
                    a, parseBlock p
                elif canBeCallArg p then
                    parseCallArgs p, parseBlock p
                else [], parseBlock p
            expr <- Call (Some expr, name, typeArgs, args, block, span)
        | AmpersandDot ->
            advance p |> ignore
            let name =
                match currentKind p with
                | Ident n -> advance p |> ignore; n
                | _ -> advance p |> ignore; "?"
            let args =
                if check p LParen then
                    advance p |> ignore
                    let a = parseCallArgs p
                    expect p RParen "')'" |> ignore
                    a
                else []
            expr <- SafeNavCall (expr, name, args, span)
        | LBracket ->
            advance p |> ignore
            let idx = parseExpr p
            expect p RBracket "']'" |> ignore
            expr <- Index (expr, idx, span)
        | _ -> cont <- false
    expr

and private parseTypeArgs (p: ParserState) : TypeRef list =
    // Type args use [] syntax: method[T](...)
    if check p LBracket then
        // Disambiguate: is this a type arg list or an index?
        // Heuristic: if the content starts with an uppercase identifier or known type keyword, treat as type arg.
        let ahead = (peek p 1).Kind
        let looksLikeType =
            match ahead with
            | Ident n when n.Length > 0 && System.Char.IsUpper n.[0] -> true
            | KwSelf | KwSuper -> true
            | _ -> false
        if looksLikeType then
            advance p |> ignore
            let args = parseTypeList p
            expect p RBracket "']'" |> ignore
            args
        else []
    else []

and private canBeCallArg (p: ParserState) =
    // A call arg can follow a method name without parens if the next token is a value.
    match currentKind p with
    | IntLit _ | FloatLit _ | StringLit _ | RawStringLit _ | CharLit _ | SymbolLit _
    | TrueLit | FalseLit | NilLit | LBracket | LBrace | Colon | Amp
    | Ident _ | KwSelf | KwSuper | LParen | Minus | Not2 -> true
    | _ -> false

and private parseCallArgs (p: ParserState) : CallArg list =
    let mutable args = []
    let isEnd () =
        match currentKind p with
        | RParen | RBracket | Newline | Semicolon | Eof | KwDo | LBrace -> true
        | _ -> false
    while not (isEnd ()) do
        let arg =
            match currentKind p with
            | StarStar ->
                advance p |> ignore
                DoubleSplatArg (parseExpr p)
            | Star ->
                advance p |> ignore
                SplatArg (parseExpr p)
            | Amp ->
                advance p |> ignore
                let span = currentSpan p
                let pass =
                    match currentKind p with
                    | Colon ->
                        advance p |> ignore
                        match currentKind p with
                        | Ident n -> advance p |> ignore; PassSymbol n
                        | _ -> PassSymbol "_"
                    | Ident n -> advance p |> ignore; PassVariable n
                    | _ -> PassVariable "_"
                PosArg (BlockPass (pass, span))
            | Ident lbl when (peek p 1).Kind = Colon ->
                // keyword arg: name: value
                let label = lbl
                advance p |> ignore; advance p |> ignore
                KwArg (label, parseExpr p)
            | _ ->
                PosArg (parseExpr p)
        args <- arg :: args
        if check p Comma then advance p |> ignore; skipNewlines p
    List.rev args

// ---------------------------------------------------------------------------
// Primary expressions
// ---------------------------------------------------------------------------

and private parsePrimary (p: ParserState) : Expr =
    let span = currentSpan p
    match currentKind p with
    // --- Literals ---
    | IntLit v    -> advance p |> ignore; parsePostfix p (IntLiteral (v, span))
    | FloatLit v  -> advance p |> ignore; parsePostfix p (FloatLiteral (v, span))
    | CharLit c   -> advance p |> ignore; parsePostfix p (CharLiteral (c, span))
    | TrueLit     -> advance p |> ignore; parsePostfix p (BoolLiteral (true, span))
    | FalseLit    -> advance p |> ignore; parsePostfix p (BoolLiteral (false, span))
    | NilLit      -> advance p |> ignore; parsePostfix p (NilLiteral span)
    | KwNil       -> advance p |> ignore; parsePostfix p (NilLiteral span)
    | KwTrue      -> advance p |> ignore; parsePostfix p (BoolLiteral (true, span))
    | KwFalse     -> advance p |> ignore; parsePostfix p (BoolLiteral (false, span))

    | SymbolLit name ->
        advance p |> ignore
        parsePostfix p (SymbolLiteral (name, span))

    | RegexLit (pat, flags) ->
        advance p |> ignore
        parsePostfix p (RegexLiteral (pat, flags, span))

    | StringLit segs ->
        advance p |> ignore
        // Convert lexer segments to AST string parts
        let parts = segs |> List.map (function
            | StringSegment.Text t       -> TextPart t
            | StringSegment.InterpolationStart -> TextPart ""  // placeholder; sub-lexing done in type checker
            | StringSegment.InterpolationEnd   -> TextPart "")
        // Actually, we need to re-lex the interpolation content.
        // The lexer stored it as Text segments between InterpolationStart/End.
        // Rebuild properly:
        let astParts = buildStringParts segs
        parsePostfix p (StringLiteral (astParts, span))

    | RawStringLit s ->
        advance p |> ignore
        parsePostfix p (StringLiteral ([TextPart s], span))

    // --- Self / Super ---
    | KwSelf  -> advance p |> ignore; parsePostfix p (SelfRef span)
    | KwSuper -> advance p |> ignore; parsePostfix p (SuperRef span)

    // --- Variables / method calls ---
    | Ident name ->
        advance p |> ignore
        // Instance variable shorthand: @name was lexed as Ident "@name"
        if name.StartsWith("@") then
            parsePostfix p (InstanceVar (name, span))
        else
            // Could be: bare identifier, method call without parens, or method call with parens.
            let typeArgs = parseTypeArgs p
            if check p LParen then
                advance p |> ignore
                let args = parseCallArgs p
                expect p RParen "')'" |> ignore
                let block = parseBlock p
                parsePostfix p (Call (None, name, typeArgs, args, block, span))
            elif canBeCallArg p && List.isEmpty typeArgs then
                // Method call without parens (only if not an operator context)
                let args = parseCallArgs p
                let block = parseBlock p
                if List.isEmpty args && block.IsNone then
                    parsePostfix p (LocalRef (name, span))
                else
                    parsePostfix p (Call (None, name, typeArgs, args, block, span))
            else
                let block = parseBlock p
                match block with
                | Some b -> parsePostfix p (Call (None, name, typeArgs, [], Some b, span))
                | None   -> parsePostfix p (LocalRef (name, span))

    // --- Parenthesised expression / tuple ---
    | LParen ->
        advance p |> ignore
        if check p RParen then
            // Unit tuple ()
            advance p |> ignore
            TupleLiteral ([], span)
        else
            let first = parseExpr p
            if check p Comma then
                // Tuple literal
                let mutable items = [first]
                while check p Comma do
                    advance p |> ignore
                    if not (check p RParen) then
                        items <- parseExpr p :: items
                expect p RParen "')'" |> ignore
                TupleLiteral (List.rev items, span)
            else
                expect p RParen "')'" |> ignore
                first

    // --- Array literal ---
    | LBracket ->
        advance p |> ignore
        let items =
            let mutable acc = []
            skipNewlines p
            while not (check p RBracket) && not (check p Eof) do
                acc <- parseExpr p :: acc
                if check p Comma then advance p |> ignore; skipNewlines p
            List.rev acc
        expect p RBracket "']'" |> ignore
        parsePostfix p (ArrayLiteral (items, span))

    // --- Hash literal ---
    | LBrace ->
        advance p |> ignore
        let entries =
            let mutable acc = []
            skipNewlines p
            while not (check p RBrace) && not (check p Eof) do
                let key = parseExpr p
                expect p FatArrow "'=>'" |> ignore
                let value = parseExpr p
                acc <- (key, value) :: acc
                if check p Comma then advance p |> ignore; skipNewlines p
            List.rev acc
        expect p RBrace "'}'" |> ignore
        parsePostfix p (HashLiteral (entries, span))

    // --- Lambda: ->(x: T) { body } ---
    | Arrow ->
        advance p |> ignore
        let isAsync = check p KwAsync
        if isAsync then advance p |> ignore
        let ``params`` =
            if check p LParen then
                advance p |> ignore
                let ps = parseParamList p
                expect p RParen "')'" |> ignore
                ps
            else []
        let retType =
            if check p Colon then advance p |> ignore; parseTypeRef p else Inferred
        let body =
            match currentKind p with
            | LBrace ->
                advance p |> ignore
                let b = parseBody p [RBrace]
                expect p RBrace "'}'" |> ignore
                b
            | KwDo ->
                advance p |> ignore
                let b = parseBody p [KwEnd]
                expect p KwEnd "'end'" |> ignore
                b
            | _ ->
                addError p (InvalidSyntax ("Expected block after lambda parameters", currentSpan p))
                []
        Lambda (isAsync, ``params``, retType, body, span)

    // --- Await ---
    | KwAwait ->
        advance p |> ignore
        Await (parseExpr p, span)

    // --- if expression ---
    | KwIf ->
        advance p |> ignore
        let cond = parseExpr p
        skipNewlines p
        if check p KwThen then advance p |> ignore
        skipNewlines p
        let thenBranch = parseBody p [KwElsif; KwElse; KwEnd]
        let elsifBranches =
            let mutable acc = []
            while check p KwElsif do
                advance p |> ignore
                let c = parseExpr p
                skipNewlines p
                if check p KwThen then advance p |> ignore
                skipNewlines p
                let b = parseBody p [KwElsif; KwElse; KwEnd]
                acc <- (c, b) :: acc
            List.rev acc
        let elseBranch =
            if check p KwElse then
                advance p |> ignore; skipNewlines p
                Some (parseBody p [KwEnd])
            else None
        expect p KwEnd "'end'" |> ignore
        parsePostfix p (If (cond, thenBranch, elsifBranches, elseBranch, span))

    // --- unless ---
    | KwUnless ->
        advance p |> ignore
        let cond = parseExpr p
        skipNewlines p
        if check p KwThen then advance p |> ignore
        skipNewlines p
        let body = parseBody p [KwElse; KwEnd]
        let elseBranch =
            if check p KwElse then advance p |> ignore; skipNewlines p; Some (parseBody p [KwEnd])
            else None
        expect p KwEnd "'end'" |> ignore
        parsePostfix p (Unless (cond, body, elseBranch, span))

    // --- case/when ---
    | KwCase ->
        advance p |> ignore
        let subject =
            match currentKind p with
            | Newline | KwWhen -> None
            | _ -> Some (parseExpr p)
        skipNewlines p
        let whens =
            let mutable acc = []
            while check p KwWhen do
                let wspan = currentSpan p
                advance p |> ignore
                let pats =
                    let first = parseExpr p
                    let mutable ps = [first]
                    while check p Comma do
                        advance p |> ignore
                        ps <- parseExpr p :: ps
                    List.rev ps
                if check p KwThen then advance p |> ignore
                skipNewlines p
                let body = parseBody p [KwWhen; KwElse; KwEnd]
                acc <- { Patterns = pats; Body = body; Span = wspan } :: acc
            List.rev acc
        let elseBranch =
            if check p KwElse then advance p |> ignore; skipNewlines p; Some (parseBody p [KwEnd])
            else None
        expect p KwEnd "'end'" |> ignore
        Case (subject, whens, elseBranch, span)

    // --- while ---
    | KwWhile ->
        advance p |> ignore
        let cond = parseExpr p
        skipNewlines p
        if check p KwDo then advance p |> ignore
        skipNewlines p
        let body = parseBody p [KwEnd]
        expect p KwEnd "'end'" |> ignore
        While (cond, body, span)

    // --- until ---
    | KwUntil ->
        advance p |> ignore
        let cond = parseExpr p
        skipNewlines p
        if check p KwDo then advance p |> ignore
        skipNewlines p
        let body = parseBody p [KwEnd]
        expect p KwEnd "'end'" |> ignore
        Until (cond, body, span)

    // --- loop ---
    | KwLoop ->
        advance p |> ignore
        if check p KwDo then advance p |> ignore
        skipNewlines p
        let body = parseBody p [KwEnd]
        expect p KwEnd "'end'" |> ignore
        Loop (body, span)

    // --- for in ---
    | KwFor ->
        advance p |> ignore
        let targets =
            let first = parseDestructureTarget p
            let mutable acc = [first]
            while check p Comma do
                advance p |> ignore
                acc <- parseDestructureTarget p :: acc
            List.rev acc
        if check p KwIn then advance p |> ignore
        let iterable = parseExpr p
        if check p KwDo then advance p |> ignore
        skipNewlines p
        let body = parseBody p [KwEnd]
        expect p KwEnd "'end'" |> ignore
        ForIn (targets, iterable, body, span)

    // --- begin/rescue ---
    | KwBegin ->
        advance p |> ignore
        skipNewlines p
        let body = parseBody p [KwRescue; KwElse; KwEnsure; KwEnd]
        let rescues =
            let mutable acc = []
            while check p KwRescue do
                let rspan = currentSpan p
                advance p |> ignore
                let exnType =
                    match currentKind p with
                    | Ident _ -> Some (parseTypeRef p)
                    | _ -> None
                let binding =
                    if check p FatArrow then
                        advance p |> ignore
                        match currentKind p with
                        | Ident n -> advance p |> ignore; Some n
                        | _ -> None
                    else None
                skipNewlines p
                let rbody = parseBody p [KwRescue; KwElse; KwEnsure; KwEnd]
                acc <- { ExceptionType = exnType; Binding = binding; Body = rbody; Span = rspan } :: acc
            List.rev acc
        let elseBranch =
            if check p KwElse then advance p |> ignore; skipNewlines p; Some (parseBody p [KwEnsure; KwEnd])
            else None
        let ensureBranch =
            if check p KwEnsure then advance p |> ignore; skipNewlines p; Some (parseBody p [KwEnd])
            else None
        expect p KwEnd "'end'" |> ignore
        BeginRescue (body, rescues, elseBranch, ensureBranch, span)

    // --- var declaration ---
    | KwVar ->
        advance p |> ignore
        let name =
            match currentKind p with
            | Ident n -> advance p |> ignore; n
            | _ -> addError p (InvalidSyntax ("Expected variable name after 'var'", currentSpan p)); "_"
        let typeAnnot =
            if check p Colon then advance p |> ignore; parseTypeRef p else Inferred
        expect p TokenKind.Assign "'='" |> ignore
        let value = parseExpr p
        VarDecl (name, typeAnnot, value, span)

    | _ ->
        addError p (UnexpectedToken (currentKind p, "expression", currentSpan p))
        advance p |> ignore
        NilLiteral span

// ---------------------------------------------------------------------------
// String interpolation rebuilding
// ---------------------------------------------------------------------------

and private buildStringParts (segs: StringSegment list) : StringPart list =
    // Segs come as: [Text "hello ", InterpolationStart, Text "name", InterpolationEnd, Text "!"]
    // We re-lex the inner text expressions.
    let mutable parts : StringPart list = []
    let mutable i = 0
    let arr = List.toArray segs
    while i < arr.Length do
        match arr.[i] with
        | StringSegment.Text t ->
            parts <- TextPart t :: parts
            i <- i + 1
        | StringSegment.InterpolationStart ->
            i <- i + 1
            // Collect text until InterpolationEnd
            let exprSource = System.Text.StringBuilder()
            while i < arr.Length && arr.[i] <> StringSegment.InterpolationEnd do
                match arr.[i] with
                | StringSegment.Text t -> exprSource.Append(t) |> ignore
                | _ -> ()
                i <- i + 1
            if i < arr.Length then i <- i + 1  // consume InterpolationEnd
            // Sub-lex and sub-parse the inner expression
            let innerSrc = exprSource.ToString()
            let (innerTokens, _) = Amethyst.Compiler.Lexer.Lexer.tokenise innerSrc "<interpolation>"
            let innerP = create (Array.ofList innerTokens)
            let expr = parseExpr innerP
            parts <- InterpPart [expr] :: parts
        | StringSegment.InterpolationEnd ->
            i <- i + 1
    List.rev parts

// ---------------------------------------------------------------------------
// Top-level declarations
// ---------------------------------------------------------------------------

and private parseDecl (p: ParserState) (visibility: Visibility) (attributes: Attribute list) : Decl =
    let span = currentSpan p
    match currentKind p with
    // --- Class ---
    | KwClass ->
        advance p |> ignore
        let name =
            match currentKind p with
            | Ident n -> advance p |> ignore; n
            | _ -> addError p (InvalidSyntax ("Expected class name", span)); "?"
        let typeParams = parseTypeParams p
        let parent =
            if check p Lt then advance p |> ignore; Some (parseTypeRef p)
            else None
        let implements =
            let mutable acc = []
            skipNewlines p
            while check p KwImplements do
                advance p |> ignore
                acc <- parseTypeRef p :: acc
                if check p Comma then advance p |> ignore
                skipNewlines p
            List.rev acc
        skipNewlines p
        let members = parseMemberBody p
        expect p KwEnd "'end'" |> ignore
        ClassDecl {| Name = name; TypeParams = typeParams; Parent = parent; Implements = implements
                     Members = members; IsAbstract = false; Visibility = visibility
                     Attributes = attributes; Span = span |}

    // --- Abstract class ---
    | KwAbstract when (peek p 1).Kind = KwClass ->
        advance p |> ignore; advance p |> ignore
        let name =
            match currentKind p with
            | Ident n -> advance p |> ignore; n
            | _ -> "?"
        let typeParams = parseTypeParams p
        let parent =
            if check p Lt then advance p |> ignore; Some (parseTypeRef p) else None
        let implements =
            let mutable acc = []
            while check p KwImplements do advance p |> ignore; acc <- parseTypeRef p :: acc
            List.rev acc
        skipNewlines p
        let members = parseMemberBody p
        expect p KwEnd "'end'" |> ignore
        ClassDecl {| Name = name; TypeParams = typeParams; Parent = parent; Implements = implements
                     Members = members; IsAbstract = true; Visibility = visibility
                     Attributes = attributes; Span = span |}

    // --- Struct ---
    | KwStruct ->
        advance p |> ignore
        let name =
            match currentKind p with Ident n -> advance p |> ignore; n | _ -> "?"
        let typeParams = parseTypeParams p
        let implements =
            let mutable acc = []
            while check p KwImplements do advance p |> ignore; acc <- parseTypeRef p :: acc
            List.rev acc
        skipNewlines p
        let members = parseMemberBody p
        let fields, rest = members |> List.partition (function PropertyDecl _ -> true | _ -> false)
        let fieldDefs = fields |> List.choose (function PropertyDecl d -> Some d | _ -> None)
        expect p KwEnd "'end'" |> ignore
        StructDecl {| Name = name; TypeParams = typeParams; Implements = implements
                      Fields = fieldDefs; Members = rest; Visibility = visibility
                      Attributes = attributes; Span = span |}

    // --- Enum ---
    | KwEnum ->
        advance p |> ignore
        let name =
            match currentKind p with Ident n -> advance p |> ignore; n | _ -> "?"
        let underlyingType =
            if check p Colon then advance p |> ignore; Some (parseTypeRef p) else None
        skipNewlines p
        let isFlags = attributes |> List.exists (fun a -> a.Name = "Flags")
        let cases, members = parseEnumBody p
        expect p KwEnd "'end'" |> ignore
        EnumDecl {| Name = name; UnderlyingType = underlyingType; Cases = cases
                    Members = members; IsFlags = isFlags; Visibility = visibility
                    Attributes = attributes; Span = span |}

    // --- Protocol ---
    | KwProtocol ->
        advance p |> ignore
        let name =
            match currentKind p with Ident n -> advance p |> ignore; n | _ -> "?"
        let typeParams = parseTypeParams p
        let parents =
            let mutable acc = []
            while check p Lt do advance p |> ignore; acc <- parseTypeRef p :: acc
            List.rev acc
        skipNewlines p
        let members = parseMemberBody p
        expect p KwEnd "'end'" |> ignore
        ProtocolDecl {| Name = name; TypeParams = typeParams; Parents = parents
                        Members = members; Visibility = visibility
                        Attributes = attributes; Span = span |}

    // --- Mixin ---
    | KwMixin ->
        advance p |> ignore
        let name =
            match currentKind p with Ident n -> advance p |> ignore; n | _ -> "?"
        let typeParams = parseTypeParams p
        skipNewlines p
        let members = parseMemberBody p
        expect p KwEnd "'end'" |> ignore
        MixinDecl {| Name = name; TypeParams = typeParams; Members = members
                     Visibility = visibility; Attributes = attributes; Span = span |}

    // --- Extension ---
    | KwExtension ->
        advance p |> ignore
        if check p KwClass then advance p |> ignore
        let targetType = parseTypeRef p
        skipNewlines p
        let members = parseMemberBody p
        expect p KwEnd "'end'" |> ignore
        ExtensionDecl {| TargetType = targetType; Members = members
                         Attributes = attributes; Span = span |}

    // --- Namespace ---
    | KwNamespace ->
        advance p |> ignore
        let name =
            let buf = System.Text.StringBuilder()
            let rec loop () =
                match currentKind p with
                | Ident n ->
                    buf.Append(n) |> ignore; advance p |> ignore
                    if check p ColonColon then
                        buf.Append("::") |> ignore; advance p |> ignore; loop ()
                | _ -> ()
            loop ()
            buf.ToString()
        if check p KwDo then
            advance p |> ignore; skipNewlines p
            let body = parseTopLevel p [KwEnd]
            expect p KwEnd "'end'" |> ignore
            NamespaceDecl {| Name = name; Body = Some body; Span = span |}
        else
            // File-scoped namespace
            NamespaceDecl {| Name = name; Body = None; Span = span |}

    // --- Using ---
    | KwUsing ->
        advance p |> ignore
        let buf = System.Text.StringBuilder()
        let rec loop () =
            match currentKind p with
            | Ident n ->
                buf.Append(n) |> ignore; advance p |> ignore
                if check p ColonColon then buf.Append("::") |> ignore; advance p |> ignore; loop ()
            | _ -> ()
        loop ()
        UsingDecl (buf.ToString(), span)

    // --- null_safety ---
    | KwNullSafety ->
        advance p |> ignore
        let enabled =
            match currentKind p with
            | KwTrue | TrueLit | Ident "on"  -> advance p |> ignore; true
            | KwFalse | FalseLit | Ident "off" -> advance p |> ignore; false
            | _ -> true
        NullSafetyDirective (enabled, span)

    // --- Async method: async def ... ---
    | KwAsync ->
        advance p |> ignore  // consume 'async'
        let m = parseMethodDef p visibility attributes
        MethodDecl { m with IsAsync = true }

    // --- Method ---
    | KwDef ->
        MethodDecl (parseMethodDef p visibility attributes)

    // --- Abstract method requirement ---
    | KwAbstract | KwRequires when (peek p 1).Kind = KwDef ->
        advance p |> ignore
        let m = parseMethodDef p visibility attributes
        MethodDecl { m with IsAbstract = true; Body = None }

    // --- Property / getter / setter ---
    | KwProperty | KwGetter | KwSetter ->
        let kind =
            match currentKind p with
            | KwProperty -> PropertyRW | KwGetter -> GetterOnly | _ -> SetterOnly
        advance p |> ignore
        let name =
            match currentKind p with Ident n -> advance p |> ignore; n | _ -> "?"
        expect p Colon "':'" |> ignore
        let typeAnnot = parseTypeRef p
        let def =
            if matchTok p TokenKind.Assign then Some (parseExpr p) else None
        PropertyDecl { Kind = kind; Name = name; TypeAnnot = typeAnnot; Default = def
                       ReadVis = visibility; WriteVis = visibility
                       Attributes = attributes; Span = span }

    // --- Alias ---
    | KwAlias ->
        advance p |> ignore
        let newName  = match currentKind p with Ident n -> advance p |> ignore; n | _ -> "?"
        let origName = match currentKind p with Ident n -> advance p |> ignore; n | _ -> "?"
        AliasDecl (newName, origName, span)

    // --- Visibility blocks ---
    | KwPublic | KwPrivate | KwProtected | KwInternal ->
        let vis =
            match currentKind p with
            | KwPublic -> Public | KwPrivate -> Private
            | KwProtected -> Protected | _ -> Internal
        advance p |> ignore
        // If next is def/property/etc., apply to one decl
        match currentKind p with
        | Newline | Semicolon ->
            advance p |> ignore
            // Scope block: applies to all following members until next visibility or end
            VisibilityBlock (vis, [], span)  // parser caller handles the scope
        | _ ->
            parseDecl p vis []

    | _ ->
        // Default: expression statement
        ExprStatement (parseStatement p)

and private parseMethodDef (p: ParserState) (visibility: Visibility) (attributes: Attribute list) : MethodDef =
    let span = currentSpan p
    expect p KwDef "'def'" |> ignore
    // Is it a class method? `def self.name`
    let isStatic =
        if check p KwSelf then
            match (peek p 1).Kind with
            | Dot -> advance p |> ignore; advance p |> ignore; true
            | _ -> false
        else false
    let isAsync = check p KwAsync
    if isAsync then advance p |> ignore
    let name =
        match currentKind p with
        | Ident n -> advance p |> ignore; n
        | KwNew   -> advance p |> ignore; "new"
        | _       ->
            addError p (InvalidSyntax ("Expected method name", currentSpan p))
            "?"
    let ``params`` =
        if check p LParen then
            advance p |> ignore
            let ps = parseParamList p
            expect p RParen "')'" |> ignore
            ps
        else []
    let retType =
        if check p Colon then advance p |> ignore; parseTypeRef p else Inferred
    skipNewlines p
    let isAbstract = check p KwEnd && (peek p 0).Span.Line = span.Line  // `abstract def` parsed earlier; here handle empty def
    let body =
        match currentKind p with
        | KwEnd -> advance p |> ignore; Some []
        | _ ->
            let b = parseBody p [KwEnd; KwRescue; KwEnsure]
            // Handle inline rescue in method body
            let b2 =
                if check p KwRescue || check p KwEnsure then
                    let rescues =
                        let mutable acc = []
                        while check p KwRescue do
                            let rspan = currentSpan p
                            advance p |> ignore
                            let exnType =
                                match currentKind p with Ident _ -> Some (parseTypeRef p) | _ -> None
                            let binding =
                                if check p FatArrow then advance p |> ignore
                                                         match currentKind p with Ident n -> advance p |> ignore; Some n | _ -> None
                                else None
                            skipNewlines p
                            let rbody = parseBody p [KwRescue; KwEnsure; KwEnd]
                            acc <- { ExceptionType = exnType; Binding = binding; Body = rbody; Span = rspan } :: acc
                        List.rev acc
                    let ensure_ =
                        if check p KwEnsure then advance p |> ignore; skipNewlines p; Some (parseBody p [KwEnd])
                        else None
                    if not (List.isEmpty rescues) || ensure_.IsSome then
                        [BeginRescue (b, rescues, None, ensure_, span)]
                    else b
                else b
            expect p KwEnd "'end'" |> ignore
            Some b2
    { Name = name; Params = ``params``; ReturnType = retType; Body = body
      IsStatic = isStatic; IsAsync = isAsync; IsAbstract = false; Visibility = visibility
      Attributes = attributes; Span = span }

and private parseTypeParams (p: ParserState) : (string * TypeRef option) list =
    if check p LBracket then
        advance p |> ignore
        let mutable acc = []
        while not (check p RBracket) && not (check p Eof) do
            let name = match currentKind p with Ident n -> advance p |> ignore; n | _ -> "?"
            let bound =
                if check p Lt then advance p |> ignore; Some (parseTypeRef p)
                else None
            acc <- (name, bound) :: acc
            if check p Comma then advance p |> ignore
        expect p RBracket "']'" |> ignore
        List.rev acc
    else []

and private parseMemberBody (p: ParserState) : Decl list =
    parseTopLevel p [KwEnd; KwElse; KwEnsure; KwRescue]

and private parseEnumBody (p: ParserState) : EnumCase list * Decl list =
    let mutable cases : EnumCase list = []
    let mutable members : Decl list = []
    skipNewlines p
    while not (check p KwEnd) && not (check p Eof) do
        let span = currentSpan p
        match currentKind p with
        | Ident name when System.Char.IsUpper name.[0] ->
            // Enum case (PascalCase)
            advance p |> ignore
            let args =
                if check p LParen then
                    advance p |> ignore
                    let ts = parseTypeList p
                    expect p RParen "')'" |> ignore
                    ts
                else []
            let value =
                if check p TokenKind.Assign then advance p |> ignore; Some (parseExpr p) else None
            cases <- { Name = name; Value = value; Args = args; Span = span } :: cases
        | Newline | Semicolon -> advance p |> ignore
        | _ ->
            // Method or other declaration
            members <- parseDecl p Public [] :: members
            skipNewlines p
    List.rev cases, List.rev members

and private parseTopLevel (p: ParserState) (stoppers: TokenKind list) : Decl list =
    let mutable decls = []
    let isStop () = List.contains (currentKind p) stoppers || check p Eof
    let mutable currentVis = Public
    let mutable pendingAttrs : Attribute list = []
    while not (isStop ()) do
        skipNewlines p
        if not (isStop ()) then
            match currentKind p with
            | At ->
                advance p |> ignore
                pendingAttrs <- parseAttribute p :: pendingAttrs
            | Newline | Semicolon -> advance p |> ignore
            | KwPublic | KwPrivate | KwProtected | KwInternal ->
                let vis =
                    match currentKind p with
                    | KwPublic -> Public | KwPrivate -> Private
                    | KwProtected -> Protected | _ -> Internal
                advance p |> ignore
                match currentKind p with
                | Newline | Semicolon ->
                    // Visibility scope block
                    advance p |> ignore
                    currentVis <- vis
                | _ ->
                    // Single-decl visibility
                    let d = parseDecl p vis (List.rev pendingAttrs)
                    pendingAttrs <- []
                    decls <- d :: decls
            | _ ->
                let d = parseDecl p currentVis (List.rev pendingAttrs)
                pendingAttrs <- []
                decls <- d :: decls
    List.rev decls

// ---------------------------------------------------------------------------
// Public entry point
// ---------------------------------------------------------------------------

/// Parses `source` (already tokenised) into a `Program`.
/// Returns `(program, errors)`.
let parse (tokens: Token list) (file: string) : Program * ParseError list =
    let p = create (Array.ofList tokens)
    let decls = parseTopLevel p [Eof]
    { Declarations = decls; SourceFile = file }, List.rev p.Errors

/// Convenience: lex then parse a source string.
let parseSource (source: string) (file: string) : Program * (Amethyst.Compiler.Lexer.LexerError.LexerError list) * (ParseError list) =
    let tokens, lexErrors = Amethyst.Compiler.Lexer.Lexer.tokenise source file
    let program, parseErrors = parse tokens file
    program, lexErrors, parseErrors
