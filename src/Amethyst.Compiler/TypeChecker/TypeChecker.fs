module Amethyst.Compiler.TypeChecker.TypeChecker

open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.Parser.Ast
open Amethyst.Compiler.TypeChecker.Types
open Amethyst.Compiler.TypeChecker.SymbolTable
open Amethyst.Compiler.TypeChecker.TypeError

// ---------------------------------------------------------------------------
// Type checker (Phase 4)
// ---------------------------------------------------------------------------

type CheckResult = {
    Diagnostics : Diagnostic list
}

// ---------------------------------------------------------------------------
// Slice 1 — TypeRef resolution: AST TypeRef → ResolvedType
// ---------------------------------------------------------------------------

let rec resolveTypeRef (table: SymbolTable) (t: TypeRef) : ResolvedType =
    match t with
    | Named("Int",    []) -> TInt
    | Named("Long",   []) -> TLong
    | Named("Float",  []) -> TFloat
    | Named("Double", []) -> TDouble
    | Named("Bool",   []) -> TBool
    | Named("String", []) -> TString
    | Named("Char",   []) -> TChar
    | Named("Byte",   []) -> TByte
    | Named("UByte",  []) -> TUByte
    | Named("UInt",   []) -> TUInt
    | Named("ULong",  []) -> TULong
    | Named("Symbol", []) -> TSymbol
    | Named("Nil",    []) -> TNil
    | Named("Void",   []) -> TVoid
    | Named("Never",  []) -> TNever
    | Named("Any",    []) -> TAny
    | Named("Range",  []) -> TRange
    | Named("Regex",  []) -> TRegex
    | Named(n, args) ->
        let resolvedArgs = args |> List.map (resolveTypeRef table)
        match lookupType table n with
        | Some _ -> TClass(n, resolvedArgs)
        | None   -> TError("Unknown type '" + n + "'")
    | Qualified(_, rest) ->
        // Phase 4 simplified: ignore qualifier, resolve the tail
        resolveTypeRef table rest
    | Nullable inner ->
        TNullable(resolveTypeRef table inner)
    | Function(ps, r, recv) ->
        TFunction(
            ps   |> List.map (resolveTypeRef table),
            resolveTypeRef table r,
            recv |> Option.map (resolveTypeRef table))
    | Inferred   -> TPending
    | SelfType   -> TClass("self", [])
    | SuperType  -> TClass("super", [])

// ---------------------------------------------------------------------------
// Type compatibility
// ---------------------------------------------------------------------------

let rec isAssignableFrom (target: ResolvedType) (source: ResolvedType) : bool =
    if target = source then true
    else
        match target, source with
        | TLong,        TInt    -> true
        | TFloat,       TInt    -> true
        | TFloat,       TLong   -> true
        | TDouble,      TInt    -> true
        | TDouble,      TLong   -> true
        | TDouble,      TFloat  -> true
        | TNullable _,  TNil    -> true
        | TNullable t,  s       -> isAssignableFrom t s
        | TAny,         _       -> true
        | _                     -> false

// ---------------------------------------------------------------------------
// Main check function
// ---------------------------------------------------------------------------

let check (program: Program) (table: SymbolTable) (nullSafety: bool) : CheckResult =
    let diags = System.Collections.Generic.List<Diagnostic>()

    // Slice 2 — Pure expression type inference (no scope mutation)
    // Used for sub-expression typing where we don't expect new bindings.
    let rec inferType (scope: Scope) (expr: Expr) : ResolvedType =
        match expr with
        | IntLiteral _        -> TInt
        | FloatLiteral _      -> TFloat
        | BoolLiteral _       -> TBool
        | StringLiteral _     -> TString
        | CharLiteral _       -> TChar
        | SymbolLiteral _     -> TSymbol
        | NilLiteral _        -> TNil

        | LocalRef(n, sp) ->
            match lookupLocal scope n with
            | Some t -> t
            | None   ->
                diags.Add(UndefinedVariable(n, sp) |> toDiagnostic)
                TError("undefined: " + n)

        | BinaryOp(op, l, r, sp) ->
            match op with
            | "+" | "-" | "*" | "/" | "%" ->
                let lt = inferType scope l
                let rt = inferType scope r
                match lt, rt with
                | TError _, _ | _, TError _   -> TError "propagated"
                | TInt,    TInt               -> TInt
                | TInt,    TLong  | TLong,  TInt  -> TLong
                | TLong,   TLong              -> TLong
                | TInt,    TFloat | TFloat, TInt  -> TFloat
                | TLong,   TFloat | TFloat, TLong -> TFloat
                | TFloat,  TFloat             -> TFloat
                | TInt,    TDouble | TDouble, TInt   -> TDouble
                | TLong,   TDouble | TDouble, TLong  -> TDouble
                | TFloat,  TDouble | TDouble, TFloat -> TDouble
                | TDouble, TDouble            -> TDouble
                | TString, TString when op = "+" -> TString
                | _ ->
                    diags.Add(TypeMismatch(displayName lt, displayName rt, sp) |> toDiagnostic)
                    TError "incompatible arithmetic"
            | ">" | "<" | ">=" | "<=" | "==" | "!=" -> TBool
            | "&&" | "||" | "and" | "or"            -> TBool
            | _                                      -> TAny

        | UnaryOp("-", operand, _)    -> inferType scope operand
        | UnaryOp("!", _, _)          -> TBool
        | UnaryOp("not", _, _)        -> TBool
        | UnaryOp("~", operand, _)    -> inferType scope operand
        | UnaryOp(_, _, _)            -> TAny

        | Call(recv, name, _, args, block, _) ->
            // Always check receiver and arguments for sub-expression errors (e.g. AM3001)
            recv |> Option.iter (fun r -> inferType scope r |> ignore)
            for arg in args do
                match arg with
                | PosArg e | KwArg(_, e) | SplatArg e | DoubleSplatArg e ->
                    inferType scope e |> ignore
            block |> Option.iter (fun b ->
                b.Body |> List.iter (fun e -> inferType scope e |> ignore))
            // Determine return type
            match recv, name with
            | None,   "puts"  -> TVoid
            | None,   "print" -> TVoid
            | Some _, "to_s"  -> TString
            | Some _, "to_i"  -> TInt
            | Some _, "to_f"  -> TFloat
            | _               -> TAny  // Phase 4 fallback; Phase 5 adds method lookup

        | Ternary(_, thenE, elseE, _) ->
            let t1 = inferType scope thenE
            let t2 = inferType scope elseE
            if t1 = t2 then t1 else TAny

        | If _ | Unless _ | While _ | Until _ | Loop _ -> TVoid
        | VarDecl _ -> TVoid   // scope-mutating; real type tracked via checkExpr
        | Assign _ | MultiAssign _ | OpAssign _ -> TVoid

        | Return(Some v, _) -> inferType scope v
        | Return(None,   _) -> TVoid

        | ArrayLiteral _  -> TArray TAny
        | HashLiteral _   -> THash(TAny, TAny)
        | TupleLiteral _  -> TTuple []
        | RangeLiteral _  -> TRange

        | SelfRef _  -> TAny  // Phase 5: use CurrentType
        | SuperRef _ -> TAny
        | InstanceVar _ -> TAny  // Phase 5: field lookup

        | Await(inner, _) -> inferType scope inner  // simplified; Phase 5: unwrap TTask

        | _ -> TAny

    // Walk a list of expressions, threading scope mutations.
    // Returns the type of the last expression (implicit return value).
    and checkExprs (scope: Scope ref) (exprs: Expr list) : ResolvedType =
        let mutable lastT = TVoid
        for expr in exprs do
            lastT <- checkExpr scope expr
        lastT

    // Slice 3 — Scope-mutating expression check
    and checkExpr (scope: Scope ref) (expr: Expr) : ResolvedType =
        match expr with

        // VarDecl: resolve declared type, infer RHS, check compatibility, bind in scope
        | VarDecl(name, typeAnnot, value, sp) ->
            let declaredT = resolveTypeRef table typeAnnot
            let inferredT = inferType !scope value
            let finalT =
                if declaredT = TPending then
                    inferredT
                elif isAssignableFrom declaredT inferredT then
                    declaredT
                else
                    diags.Add(TypeMismatch(displayName declaredT, displayName inferredT, sp) |> toDiagnostic)
                    TError "type mismatch"
            scope := bindLocal !scope name finalT
            finalT

        // Assign to local: check type compatibility, or bind if new
        | Assign(LocalTarget name, value, sp) ->
            let inferredT = inferType !scope value
            match lookupLocal !scope name with
            | Some existingT ->
                if not (isAssignableFrom existingT inferredT) then
                    diags.Add(TypeMismatch(displayName existingT, displayName inferredT, sp) |> toDiagnostic)
            | None ->
                scope := bindLocal !scope name inferredT
            inferredT

        // Slice 4 — If/Unless condition type check (AM3003)
        | If(cond, thenBranch, elsifs, elseBranch, sp) ->
            let condT = inferType !scope cond
            let isOkCondition t =
                t = TBool || t = TAny || isNullable t || (match t with TError _ -> true | _ -> false)
            if not (isOkCondition condT) then
                diags.Add(NotBoolCondition(displayName condT, sp) |> toDiagnostic)
            let thenScope = ref (childScope !scope)
            checkExprs thenScope thenBranch |> ignore
            for (elsifCond, elsifBody) in elsifs do
                let elsifCondT = inferType !scope elsifCond
                if not (isOkCondition elsifCondT) then
                    diags.Add(NotBoolCondition(displayName elsifCondT, sp) |> toDiagnostic)
                let elsifScope = ref (childScope !scope)
                checkExprs elsifScope elsifBody |> ignore
            match elseBranch with
            | Some body ->
                let elseScope = ref (childScope !scope)
                checkExprs elseScope body |> ignore
            | None -> ()
            TVoid

        | Unless(cond, body, elseBranch, sp) ->
            let condT = inferType !scope cond
            let isOkCondition t =
                t = TBool || t = TAny || isNullable t || (match t with TError _ -> true | _ -> false)
            if not (isOkCondition condT) then
                diags.Add(NotBoolCondition(displayName condT, sp) |> toDiagnostic)
            let bodyScope = ref (childScope !scope)
            checkExprs bodyScope body |> ignore
            match elseBranch with
            | Some elseBody ->
                let elseScope = ref (childScope !scope)
                checkExprs elseScope elseBody |> ignore
            | None -> ()
            TVoid

        | While(cond, body, sp) ->
            let condT = inferType !scope cond
            let isOkCondition t =
                t = TBool || t = TAny || isNullable t || (match t with TError _ -> true | _ -> false)
            if not (isOkCondition condT) then
                diags.Add(NotBoolCondition(displayName condT, sp) |> toDiagnostic)
            let bodyScope = ref (childScope !scope)
            checkExprs bodyScope body |> ignore
            TVoid

        | Until(cond, body, sp) ->
            let condT = inferType !scope cond
            let isOkCondition t =
                t = TBool || t = TAny || isNullable t || (match t with TError _ -> true | _ -> false)
            if not (isOkCondition condT) then
                diags.Add(NotBoolCondition(displayName condT, sp) |> toDiagnostic)
            let bodyScope = ref (childScope !scope)
            checkExprs bodyScope body |> ignore
            TVoid

        // Default: delegate to pure inferType
        | other -> inferType !scope other

    // ---------------------------------------------------------------------------
    // Walk declarations
    // ---------------------------------------------------------------------------

    let rec checkDecl (parentScope: Scope) (d: Decl) =
        match d with
        | MethodDecl m ->
            // AM3006: warn on public methods with no return type annotation
            if m.Visibility = Public && m.ReturnType = Inferred && not m.IsAbstract then
                diags.Add(ReturnTypeMissing(m.Name, m.Span) |> toDiagnostic)
            // Type-check the body
            match m.Body with
            | Some body ->
                let methodScope = ref (childScope parentScope)
                for p in m.Params do
                    let t = resolveTypeRef table p.TypeAnnot
                    methodScope := bindLocal !methodScope p.Name t
                checkExprs methodScope body |> ignore
            | None -> ()
        | ClassDecl c ->
            c.Members |> List.iter (checkDecl parentScope)
        | StructDecl s ->
            s.Members |> List.iter (checkDecl parentScope)
        | EnumDecl e ->
            e.Members |> List.iter (checkDecl parentScope)
        | ProtocolDecl proto ->
            proto.Members |> List.iter (checkDecl parentScope)
        | MixinDecl mx ->
            mx.Members |> List.iter (checkDecl parentScope)
        | ExtensionDecl ext ->
            ext.Members |> List.iter (checkDecl parentScope)
        | NamespaceDecl ns ->
            match ns.Body with
            | Some body -> body |> List.iter (checkDecl parentScope)
            | None -> ()
        | ExprStatement expr ->
            let scope = ref parentScope
            checkExpr scope expr |> ignore
        | _ -> ()

    let globalScope = emptyScope nullSafety
    program.Declarations |> List.iter (checkDecl globalScope)
    { Diagnostics = diags |> Seq.toList }
