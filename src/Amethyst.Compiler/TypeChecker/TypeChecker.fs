module Amethyst.Compiler.TypeChecker.TypeChecker

open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.Parser.Ast
open Amethyst.Compiler.TypeChecker.Types
open Amethyst.Compiler.TypeChecker.SymbolTable
open Amethyst.Compiler.TypeChecker.TypeError

// ---------------------------------------------------------------------------
// Type checker (Phase 4)
// ---------------------------------------------------------------------------

/// Resolved type of every expression the checker inferred, keyed by node identity.
type ExprTypes = System.Collections.Generic.IReadOnlyDictionary<Expr, ResolvedType>

type CheckResult = {
    Diagnostics : Diagnostic list
    Table       : SymbolTable
    ExprTypes   : ExprTypes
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

/// Public/protected/internal methods without an annotation return Void;
/// private ones have their return type inferred (not yet implemented).
let methodReturnType (table: SymbolTable) (m: MethodDef) : ResolvedType =
    match m.ReturnType, m.Visibility with
    | Inferred, Private -> TPending
    | Inferred, _       -> TVoid
    | t, _              -> resolveTypeRef table t

let private isOkCondition (t: ResolvedType) =
    t = TBool || t = TAny || isNullable t || (match t with TError _ -> true | _ -> false)

// ---------------------------------------------------------------------------
// Main check function
// ---------------------------------------------------------------------------

let check (program: Program) (table: SymbolTable) (nullSafety: bool) : CheckResult =
    let diags = System.Collections.Generic.List<Diagnostic>()
    let exprTypes = System.Collections.Generic.Dictionary<Expr, ResolvedType>(HashIdentity.Reference)

    // ---------------------------------------------------------------------------
    // Pass 1 — Registration: build augmented symbol table from all declarations
    // Must happen before inner function definitions so closures capture augmented table.
    // ---------------------------------------------------------------------------

    let buildMethodSig (t: SymbolTable) (m: MethodDef) (isStatic: bool) : MethodSignature =
        { Name = m.Name
          Params = m.Params |> List.map (fun p ->
              { Name = p.Name; Type = resolveTypeRef t p.TypeAnnot
                IsKeyword = (p.Kind = Keyword); IsVariadic = (p.Kind = Variadic)
                Default = p.Default.IsSome })
          ReturnType = methodReturnType t m
          IsStatic = isStatic; IsAsync = m.IsAsync; IsAbstract = m.IsAbstract
          Visibility = match m.Visibility with
                       | Public -> "public" | Private -> "private"
                       | Protected -> "protected" | Internal -> "internal" }

    let mutable symTable = table
    for decl in program.Declarations do
        match decl with
        | MethodDecl m ->
            let sig_ = buildMethodSig symTable m true
            symTable <- registerGlobalMethod symTable sig_
        | ClassDecl c ->
            // Validate AM3007 (? method not returning Bool) and AM3008 (! collision)
            let classMethods =
                c.Members |> List.choose (function MethodDecl m -> Some m | _ -> None)
            for m in classMethods do
                let resolvedRet = resolveTypeRef symTable m.ReturnType
                if m.Name.EndsWith("?") && resolvedRet <> TBool && resolvedRet <> TPending then
                    diags.Add(QuestionMethodNotBool(m.Name, m.Span) |> toDiagnostic)
            let bangBases =
                classMethods
                |> List.choose (fun m ->
                    if m.Name.EndsWith("!") then Some m.Name.[0..m.Name.Length-2] else None)
            let nonBangNames =
                classMethods
                |> List.choose (fun m ->
                    if not (m.Name.EndsWith("!") || m.Name.EndsWith("?")) then Some m.Name else None)
                |> Set.ofList
            for baseName in bangBases do
                if nonBangNames.Contains(baseName) then
                    diags.Add(BangMethodCollision(baseName, c.Span) |> toDiagnostic)
            // Build TypeDef from class members
            let methodMap =
                classMethods
                |> List.map (fun m -> m.Name, [buildMethodSig symTable m false])
                |> Map.ofList
            let propMap =
                c.Members
                |> List.choose (function PropertyDecl p -> Some p | _ -> None)
                |> List.map (fun p ->
                    let t = resolveTypeRef symTable p.TypeAnnot
                    p.Name, (t, t))
                |> Map.ofList
            let fieldMap = propMap |> Map.map (fun _ (t, _) -> t)
            let td : TypeDef = {
                Kind = TypeKind.Class; Name = c.Name; FullName = c.Name; TypeParams = []
                Parent = None; Implements = []; Methods = methodMap
                Properties = propMap; Fields = fieldMap }
            symTable <- registerType symTable td
        | _ -> ()
    // Shadow `table` with the augmented version so inner functions capture it
    let table = symTable

    // Slice 2 — Pure expression type inference (no scope mutation)
    // Used for sub-expression typing where we don't expect new bindings.
    let rec inferType (scope: Scope) (expr: Expr) : ResolvedType =
        let t = inferUnrecorded scope expr
        exprTypes[expr] <- t
        t

    and inferUnrecorded (scope: Scope) (expr: Expr) : ResolvedType =
        match expr with
        | IntLiteral _        -> TInt
        | FloatLiteral _      -> TFloat
        | BoolLiteral _       -> TBool
        | StringLiteral(parts, _) ->
            for part in parts do
                match part with
                | InterpPart exprs -> exprs |> List.iter (inferType scope >> ignore)
                | TextPart _ -> ()
            TString
        | CharLiteral _       -> TChar
        | SymbolLiteral _     -> TSymbol
        | NilLiteral _        -> TNil

        | LocalRef(n, sp) ->
            match lookupLocal scope n with
            | Some t -> t
            | None ->
                // Class name used as a value (e.g. User in User.new(...))
                match lookupType table n with
                | Some _ -> TClass(n, [])
                | None ->
                    // Bareword property or parameterless method on the current class,
                    // then a parameterless top-level method
                    let parameterless (sigs: MethodSignature list option) =
                        match sigs with
                        | Some (sig_ :: _) when sig_.Params.IsEmpty -> Some sig_.ReturnType
                        | _ -> None
                    let classMember =
                        scope.CurrentType
                        |> Option.bind (fun td ->
                            match td.Properties |> Map.tryFind n with
                            | Some (getterT, _) -> Some getterT
                            | None -> parameterless (td.Methods |> Map.tryFind n))
                    let globalMethod = parameterless (Some (lookupGlobalMethod table n))
                    match classMember |> Option.orElse globalMethod with
                    | Some t -> t
                    | None ->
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
            | ">" | "<" | ">=" | "<=" | "==" | "!="
            | "&&" | "||" | "and" | "or" ->
                inferType scope l |> ignore
                inferType scope r |> ignore
                TBool
            | _ -> TAny

        | UnaryOp("-", operand, _)    -> inferType scope operand
        | UnaryOp("!", operand, _) | UnaryOp("not", operand, _) ->
            inferType scope operand |> ignore
            TBool
        | UnaryOp("~", operand, _)    -> inferType scope operand
        | UnaryOp(_, _, _)            -> TAny

        | Call(recv, name, _, args, block, sp) ->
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
            | None, methodName ->
                match lookupGlobalMethod table methodName with
                | sig_ :: _ -> sig_.ReturnType
                | [] ->
                    diags.Add(MethodNotFound("(top-level)", methodName, sp) |> toDiagnostic)
                    TError("method not found: " + methodName)
            | Some (LocalRef(className, _)), "new" ->
                match lookupType table className with
                | Some _ -> TClass(className, [])
                | None   -> TAny
            | Some recvExpr, methodName ->
                let recvType = inferType scope recvExpr
                match recvType with
                | TClass(className, _) ->
                    match lookupType table className with
                    | Some td ->
                        match td.Methods |> Map.tryFind methodName with
                        | Some (sig_ :: _) -> sig_.ReturnType
                        | _ ->
                            diags.Add(MethodNotFound(className, methodName, sp) |> toDiagnostic)
                            TError("method not found")
                    | None -> TAny
                | _ -> TAny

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

        | SelfRef _ ->
            match scope.CurrentType with
            | Some td -> TClass(td.Name, [])
            | None    -> TAny
        | SuperRef _ -> TAny
        | InstanceVar(name, _) ->
            let ivarName = if name.StartsWith("@") then name.[1..] else name
            match scope.CurrentType with
            | Some td ->
                match td.Fields |> Map.tryFind ivarName with
                | Some t -> t
                | None   -> TAny
            | None -> TAny

        | Await(inner, _) -> inferType scope inner  // simplified; Phase 5: unwrap TTask

        | Raise(exn, _) ->
            inferType scope exn |> ignore
            TNever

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
            if not (isOkCondition condT) then
                diags.Add(NotBoolCondition(displayName condT, sp) |> toDiagnostic)
            let bodyScope = ref (childScope !scope)
            checkExprs bodyScope body |> ignore
            TVoid

        | Until(cond, body, sp) ->
            let condT = inferType !scope cond
            if not (isOkCondition condT) then
                diags.Add(NotBoolCondition(displayName condT, sp) |> toDiagnostic)
            let bodyScope = ref (childScope !scope)
            checkExprs bodyScope body |> ignore
            TVoid

        | PostfixIf(body, cond, sp) | PostfixUnless(body, cond, sp) ->
            let condT = inferType !scope cond
            if not (isOkCondition condT) then
                diags.Add(NotBoolCondition(displayName condT, sp) |> toDiagnostic)
            checkExpr (ref (childScope !scope)) body |> ignore
            TVoid

        // Instance variable assignment: check against field type
        | Assign(InstanceVarTarget name, value, sp) ->
            let ivarName = if name.StartsWith("@") then name.[1..] else name
            let inferredT = inferType !scope value
            match (!scope).CurrentType with
            | Some td ->
                match td.Fields |> Map.tryFind ivarName with
                | Some existingT when not (isAssignableFrom existingT inferredT) ->
                    diags.Add(TypeMismatch(displayName existingT, displayName inferredT, sp) |> toDiagnostic)
                | _ -> ()
            | None -> ()
            inferredT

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
            let classScope =
                match lookupType table c.Name with
                | Some td -> { parentScope with CurrentType = Some td }
                | None    -> parentScope
            c.Members |> List.iter (checkDecl classScope)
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
    { Diagnostics = diags |> Seq.toList; Table = table; ExprTypes = exprTypes }
