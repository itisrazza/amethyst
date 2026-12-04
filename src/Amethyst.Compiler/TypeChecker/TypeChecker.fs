module Amethyst.Compiler.TypeChecker.TypeChecker

open System
open System.Reflection
open System.Collections.Generic
open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.Parser.Ast
open Amethyst.Compiler.TypeChecker.Types
open Amethyst.Compiler.TypeChecker.NetInterop
open Amethyst.Compiler.TypeChecker.TypeOps
open Amethyst.Compiler.TypeChecker.Bound
open Amethyst.Compiler.TypeChecker.TypeError
open Amethyst.Compiler.Emitter.NameMangler

// ---------------------------------------------------------------------------
// The type checker (binder)
//
// Walks the AST, resolves every name, type and call, and produces the bound tree
// (Bound.fs) for each method body. Program types are `UserType`s; .NET types are
// looked up by reflection.
// ---------------------------------------------------------------------------

type CheckResult = {
    Diagnostics : Diagnostic list
    /// Every type declared in the program, including the modules holding top-level code
    Types : UserType list
    EntryPoint : MethodSym option
    /// Attributes of types, methods, properties and fields (keyed by the symbol)
    Attributes : Dictionary<obj, AttrData list>
}

// --- Call candidates ---------------------------------------------------------

type DefaultSpec =
    | NoDefault
    | NetDefault of obj
    | UserDefault of Expr

type CParam = {
    PName : string
    PType : ResolvedType
    PKind : ParamKind
    PDefault : DefaultSpec
    IsOut : bool
    IsRef : bool
}

type CandKind =
    | CMethod of MethodRef
    | CField of FieldRef
    | CEnumCase of UserType * string
    | CNetEnumCase of FieldInfo

type Cand = {
    Kind : CandKind
    Params : CParam list
    Ret : ResolvedType
    NVars : int
    VarKinds : string list array
    VarBounds : ResolvedType list array
    IsExtension : bool
    SelfType : ResolvedType
    IsStatic : bool
    Virtual : bool
    /// A .NET method whose nullable-annotated return is a generic parameter
    RetGenericNullable : bool
}

// --- Arguments ---------------------------------------------------------------

type PArg =
    /// Bound up front
    | PBound of BExpr
    /// Typed against the parameter: lambdas and empty collection literals
    | PLazy of Expr
    | PBlock of Block
    | PBlockPass of BlockPassExpr * SourceSpan
    | POut of string * SourceSpan
    | PRef of BExpr

type ArgSpec = {
    Label : string option
    Arg : PArg
    IsSplat : bool
    IsBlock : bool
    ASpan : SourceSpan
}

type Slot =
    | SArg of ArgSpec
    | SVariadic of ArgSpec list
    | SKwHash of (string * ArgSpec) list
    | SDefault of DefaultSpec
    /// A keyword parameter taken from a `**hash` argument (the default when the key is missing)
    | SFromHash of hash: BExpr * key: string * fallback: DefaultSpec
    | SNull

// --- Scopes ------------------------------------------------------------------

[<AllowNullLiteral>]
type Scope(parent: Scope, func: FuncInfo, isFuncRoot: bool) =
    member val Vars = Dictionary<string, LocalSym>()
    member val Narrowed = Dictionary<LocalSym, ResolvedType>(HashIdentity.Reference)
    member this.Parent = parent
    member this.Func = func
    member this.IsFuncRoot = isFuncRoot

type Ctx = {
    Func : FuncInfo
    Method : MethodSym
    Type : UserType
    TypeEnv : Map<string, ResolvedType>
    Scope : Scope
    Loop : LoopInfo option
    /// Inside a block: the id a `break` throws to, and a flag set when one does
    BreakTarget : (int * bool ref) option
    /// Receiver-block receivers, innermost first
    Receivers : LocalSym list
    IsStatic : bool
    Namespace : string
    /// The type `self` has here (the extended type in extensions, the enum in enum methods)
    SelfType : ResolvedType
    /// For the block argument of the call being bound: where its `break` goes
    PendingBreak : (int * bool ref) option
}

let private opNames =
    dict [ "+", "Add"; "-", "Subtract"; "*", "Multiply"; "/", "Divide"; "%", "Modulo"; "**", "Power"
           "==", "Equals"; "!=", "NotEquals"; "<=>", "CompareTo"; "<", "LessThan"; ">", "GreaterThan"
           "<=", "LessThanOrEqual"; ">=", "GreaterThanOrEqual"; "<<", "Push"; ">>", "ShiftRight"
           "&", "BitwiseAnd"; "|", "BitwiseOr"; "^", "Xor"; "~", "Complement"; "[]", "get_Item"
           "[]=", "set_Item"; "[]?", "GetItemOrDefault"; "!", "Not" ]

let private netOpNames =
    dict [ "+", "op_Addition"; "-", "op_Subtraction"; "*", "op_Multiply"; "/", "op_Division"
           "%", "op_Modulus"; "==", "op_Equality"; "!=", "op_Inequality"; "<", "op_LessThan"
           ">", "op_GreaterThan"; "<=", "op_LessThanOrEqual"; ">=", "op_GreaterThanOrEqual"
           "&", "op_BitwiseAnd"; "|", "op_BitwiseOr"; "^", "op_ExclusiveOr" ]

let private isConstName (n: string) = n.Length > 0 && Char.IsUpper n.[0]

type Binder(program: Program, defaultNullSafety: bool) =
    let diags = ResizeArray<Diagnostic>()
    let mutable suppress = 0
    let mutable nullSafety = defaultNullSafety
    let mutable nextId = 1
    let types = ResizeArray<UserType>()
    /// Full name ("Ns.Name") → type
    let typesByFullName = Dictionary<string, UserType>()
    let modules = Dictionary<string, UserType>()
    let uses = ResizeArray<string>()
    /// Top-level `Json = System::Text::Json` (namespace) and `Names = Array[String]` (type)
    let namespaceAliases = Dictionary<string, string>()
    let typeAliases = Dictionary<string, TypeRef>()
    let extensionMethods = ResizeArray<MethodSym>()
    let kernelMethods = ResizeArray<MethodSym>()
    let mixinDecls = Dictionary<UserType, Decl list>(HashIdentity.Reference)
    let typeDecls = ResizeArray<UserType * Decl * string>()
    let topMethods = ResizeArray<MethodDef * string>()
    let topStatements = ResizeArray<Expr * string>()
    let topConsts = ResizeArray<string * Expr * string * SourceSpan>()
    let extensionDecls = ResizeArray<Decl * string>()
    let aliases = Dictionary<UserType, Dictionary<string, string>>(HashIdentity.Reference)
    let enumCompanions = Dictionary<UserType, UserType>(HashIdentity.Reference)
    let staticInits = Dictionary<UserType, MethodSym>(HashIdentity.Reference)
    let fieldState = Dictionary<FieldSym, int>(HashIdentity.Reference)
    let mutable suppressedErrors = 0
    let mutable entryPoint : MethodSym option = None

    member _.Diags = diags
    member _.Types = types
    member _.EntryPoint = entryPoint
    member _.TypeDecls = typeDecls
    member _.TopMethods = topMethods
    member _.TopStatements = topStatements
    member _.TopConsts = topConsts
    member _.ExtensionDecls = extensionDecls
    member _.ExtensionMethods = extensionMethods
    member _.Aliases = aliases
    member _.EnumCompanions = enumCompanions
    member _.StaticInits = staticInits
    member _.FieldState = fieldState
    member _.Uses = uses
    member _.NamespaceAliases = namespaceAliases
    member _.TypeAliases = typeAliases
    member _.TypesByFullName = typesByFullName
    member _.SetEntryPoint m = entryPoint <- Some m
    member _.SetNullSafety v = nullSafety <- v

    member _.Error (e: TypeError) =
        if suppress = 0 then diags.Add(toDiagnostic e)
        else
            let d = toDiagnostic e
            if d.Severity = Severity.Error then suppressedErrors <- suppressedErrors + 1
    member this.Err (span: SourceSpan) (msg: string) =
        if suppress = 0 then diags.Add(error "AM3013" span msg)
        else suppressedErrors <- suppressedErrors + 1
    member _.Warn (code: string) (span: SourceSpan) (msg: string) =
        if suppress = 0 then diags.Add(warning code span msg)
    /// Runs `f` with diagnostics suppressed; returns its result and whether it reported errors.
    member _.Quietly (f: unit -> 'a) : 'a * bool =
        let before = suppressedErrors
        suppress <- suppress + 1
        try
            let r = f ()
            r, suppressedErrors > before
        finally
            suppress <- suppress - 1
    member _.IsQuiet = suppress > 0
    /// Errors reported so far (including suppressed ones)
    member _.ErrorCount = suppressedErrors + (diags |> Seq.filter (fun d -> d.Severity = Severity.Error) |> Seq.length)
    member _.NewId () =
        nextId <- nextId + 1
        nextId
    member _.NullSafety = nullSafety

    // -----------------------------------------------------------------------
    // Modules (holders of top-level methods and constants)
    // -----------------------------------------------------------------------

    member this.ModuleFor (ns: string) : UserType =
        match modules.TryGetValue ns with
        | true, m -> m
        | _ ->
            let m = UserType("Program", ns, KModule)
            m.IsStaticModule <- true
            modules.[ns] <- m
            types.Add m
            m

    member this.GlobalModule = this.ModuleFor ""

    // -----------------------------------------------------------------------
    // Type name resolution
    // -----------------------------------------------------------------------

    member this.FindUserType (ns: string) (name: string) : UserType option =
        let tryFull (full: string) =
            match typesByFullName.TryGetValue full with
            | true, u -> Some u
            | _ -> None
        let candidates =
            [ if ns <> "" then
                // enclosing namespaces, innermost first
                let parts = ns.Split('.')
                for i in parts.Length .. -1 .. 1 do
                    yield String.Join(".", parts, 0, i) + "." + name
              for u in uses do yield u + "." + name
              yield name ]
        match candidates |> List.tryPick tryFull with
        | Some u -> Some u
        | None ->
            // Unique simple name anywhere
            let matches = types |> Seq.filter (fun u -> u.Name = name && u.Kind <> KModule) |> Seq.toList
            match matches with
            | [u] -> Some u
            | _ -> None

    member this.FindNetType (ns: string) (name: string) (arity: int) : Type option =
        let suffix = if arity > 0 then "`" + string arity else ""
        let namespaces =
            [ if ns <> "" then yield ns
              yield! uses
              yield "System"; yield "Amethyst"; yield "Amethyst.Runtime"
              yield "System.Collections.Generic"; yield "System.Threading.Tasks"; yield "System.Text"
              yield "System.IO"; yield "System.Text.RegularExpressions" ]
        let tryName (n: string) =
            namespaces |> List.tryPick (fun n2 -> findType (n2 + "." + n + suffix))
            |> Option.orElse (findType (n + suffix))
        match tryName name with
        | Some t -> Some t
        | None ->
            // .NET interfaces drop their I in Amethyst: Disposable → IDisposable
            match tryName ("I" + name) with
            | Some t when t.IsInterface -> Some t
            | _ -> None

    member this.ResolveType (ctx: Ctx) (t: TypeRef) : ResolvedType =
        this.ResolveTypeIn ctx.TypeEnv ctx.Namespace (Some ctx) t

    member this.ResolveTypeIn (env: Map<string, ResolvedType>) (ns: string) (ctx: Ctx option) (t: TypeRef) : ResolvedType =
        let recur = this.ResolveTypeIn env ns ctx
        match t with
        | Inferred -> TError
        | Nullable inner ->
            match recur inner with
            | TNullable x -> TNullable x
            | TError -> TError
            | x -> TNullable x
        | Function (ps, r, recv) -> TFunc (List.map recur ps, recur r, Option.map recur recv)
        | SelfType ->
            match ctx with
            | Some c -> c.SelfType
            | None -> TError
        | SuperType ->
            match ctx with
            | Some c ->
                match c.Type.BaseType with
                | Some b -> b
                | None -> tObject
            | None -> TError
        | Named (n, args) ->
            let rargs = List.map recur args
            this.ResolveNamed env ns n rargs (match ctx with Some c -> c.Type.Span | None -> zeroSpan "")
        | Qualified _ ->
            let rec flatten t =
                match t with
                | Qualified (q, rest) -> let p, a = flatten rest in q :: p, a
                | Named (n, a) -> [n], a
                | _ -> [], []
            let path, args = flatten t
            let rargs = List.map recur args
            match this.ResolvePath ns path rargs with
            | Some r -> r
            | None ->
                this.Err (zeroSpan program.SourceFile) ("Unknown type '" + String.Join("::", path) + "'")
                TError

    member this.ResolveNamed (env: Map<string, ResolvedType>) (ns: string) (n: string) (rargs: ResolvedType list) (span: SourceSpan) : ResolvedType =
        match env.TryFind n with
        | Some t when rargs.IsEmpty -> t
        | _ ->
        match n, rargs with
        | "Array", [e] -> tArray e
        | "Hash", [k; v] -> tHash k v
        | "Tuple", items when not items.IsEmpty && items.Length <= 7 -> tTuple items
        | "Comparable", [x] -> TNet (typedefof<IComparable<_>>, [x])
        | "Equatable", [x] -> TNet (typedefof<IEquatable<_>>, [x])
        | "Enumerable", [x] -> TNet (typedefof<IEnumerable<_>>, [x])
        | "Disposable", [] -> net typeof<IDisposable>
        | "Nil", [] -> TNil
        | "Void", [] -> TVoid
        | "Never", [] -> TNever
        | "Match", [] -> net typeof<Text.RegularExpressions.Match>
        | _ ->
        match primitiveNames.TryGetValue n with
        | true, t when rargs.IsEmpty -> t
        | _ ->
        match typeAliases.TryGetValue n with
        | true, tr when rargs.IsEmpty -> this.ResolveTypeIn Map.empty ns None tr
        | _ ->
        match this.FindUserType ns n with
        | Some u -> TUser (u, rargs)
        | None ->
            match this.FindNetType ns n rargs.Length with
            | Some t -> fromClr (fun _ -> TError) t |> (fun r -> match r with TNet (d, _) -> TNet (d, rargs) | other -> if rargs.IsEmpty then other else TNet (t, rargs))
            | None ->
                this.Err span ("Unknown type '" + n + "'")
                TError

    /// Resolves a `::` path to a type (user or .NET), following namespace aliases.
    member this.ResolvePath (ns: string) (path: string list) (rargs: ResolvedType list) : ResolvedType option =
        let path =
            match path with
            | first :: rest when namespaceAliases.ContainsKey first ->
                (namespaceAliases.[first].Split('.') |> Array.toList) @ rest
            | _ -> path
        let full = String.Join(".", path)
        match typesByFullName.TryGetValue full with
        | true, u -> Some (TUser (u, rargs))
        | _ ->
            let suffix = if rargs.IsEmpty then "" else "`" + string rargs.Length
            match findType (full + suffix) with
            | Some t -> Some (if rargs.IsEmpty then fromClrClosed t else TNet (t, rargs))
            | None ->
                let lastName = List.last path
                let prefix = String.Join(".", List.take (path.Length - 1) path)
                match findType (prefix + ".I" + lastName + suffix) with
                | Some t when t.IsInterface -> Some (if rargs.IsEmpty then fromClrClosed t else TNet (t, rargs))
                | _ -> None

    member this.IsNamespacePath (path: string list) =
        let path =
            match path with
            | first :: rest when namespaceAliases.ContainsKey first ->
                (namespaceAliases.[first].Split('.') |> Array.toList) @ rest
            | _ -> path
        let full = String.Join(".", path)
        isNamespace full || modules.ContainsKey full

    member this.NamespaceOfPath (path: string list) =
        match path with
        | first :: rest when namespaceAliases.ContainsKey first ->
            String.Join(".", (namespaceAliases.[first].Split('.') |> Array.toList) @ rest)
        | _ -> String.Join(".", path)

    // -----------------------------------------------------------------------
    // Signature contexts
    // -----------------------------------------------------------------------

    member this.SelfTypeOf (u: UserType) =
        TUser (u, u.GenericParams |> List.map TParam)

    member this.TypeEnvOf (u: UserType) =
        u.GenericParams |> List.fold (fun (m: Map<string, ResolvedType>) g -> m.Add(g.Name, TParam g)) Map.empty

    member this.SigCtx (u: UserType) (env: Map<string, ResolvedType>) : Ctx =
        { Func = null; Method = null; Type = u; TypeEnv = env; Scope = null; Loop = None; BreakTarget = None
          Receivers = []; IsStatic = false; Namespace = u.Namespace; SelfType = this.SelfTypeOf u; PendingBreak = None }

    member this.Resolve (u: UserType) (env: Map<string, ResolvedType>) (t: TypeRef) =
        this.ResolveType (this.SigCtx u env) t

    // -----------------------------------------------------------------------
    // Pass 1: collect declarations
    // -----------------------------------------------------------------------

    member this.DeclareType (ns: string) (name: string) (kind: UserKind) (d: Decl) (vis: Visibility) (attrs: Attribute list) (span: SourceSpan) =
        let u = UserType(name, ns, kind)
        u.Visibility <- vis
        u.Attributes <- attrs
        u.Span <- span
        let full = u.FullName
        if typesByFullName.ContainsKey full then
            this.Err span ("Type '" + name + "' is already defined")
        else
            typesByFullName.[full] <- u
            types.Add u
            typeDecls.Add((u, d, ns))

    member this.Collect (ns0: string) (decls: Decl list) =
        let mutable ns = ns0
        for d in decls do
            match d with
            | NamespaceDecl n ->
                let full = (if ns = "" then "" else ns + ".") + n.Name.Replace("::", ".")
                match n.Body with
                | Some body -> this.Collect full body
                | None -> ns <- full
            | UseDecl (name, _) -> uses.Add(name.Replace("::", "."))
            | NullSafetyDirective (en, _) -> nullSafety <- en
            | ClassDecl c ->
                this.DeclareType ns c.Name KClass d c.Visibility c.Attributes c.Span
            | StructDecl s -> this.DeclareType ns s.Name KStruct d s.Visibility s.Attributes s.Span
            | EnumDecl e ->
                let complex =
                    e.Cases |> List.exists (fun c -> not c.Args.IsEmpty || not c.ArgExprs.IsEmpty)
                    || e.Members |> List.exists (function MethodDecl m -> m.Name = "initialize" | _ -> false)
                this.DeclareType ns e.Name (if complex then KComplexEnum else KEnum) d e.Visibility e.Attributes e.Span
            | ProtocolDecl p -> this.DeclareType ns p.Name KProtocol d p.Visibility p.Attributes p.Span
            | MixinDecl m -> this.DeclareType ns m.Name KMixin d m.Visibility m.Attributes m.Span
            | ExtensionDecl _ -> extensionDecls.Add((d, ns))
            | MethodDecl m -> topMethods.Add((m, ns))
            | ExprStatement (Expr.Assign (LocalTarget n, value, sp)) when isConstName n ->
                match value with
                | ScopedRef (path, [], _) when this.IsNamespacePath path && (this.ResolvePath ns path []).IsNone ->
                    namespaceAliases.[n] <- this.NamespaceOfPath path
                | ScopedRef (path, targs, _) when not targs.IsEmpty && Char.IsUpper (List.last path).[0] ->
                    // `Names = Array[String]`: a type alias
                    typeAliases.[n] <- Named (String.Join("::", path), targs)
                | _ -> topConsts.Add((n, value, ns, sp))
            | ExprStatement e -> topStatements.Add((e, ns))
            | _ -> ()

    // -----------------------------------------------------------------------
    // Pass 2: type headers (generic parameters, base types, interfaces, mixins)
    // -----------------------------------------------------------------------

    member this.MakeGenericParams (isMethod: bool) (tps: (string * TypeRef option) list) =
        tps |> List.mapi (fun i (n, _) -> { Name = n; Index = i; IsMethodParam = isMethod; Bounds = []; Kinds = [] })

    member this.ApplyBounds (u: UserType) (env: Map<string, ResolvedType>) (gps: GenericParam list)
                            (tps: (string * TypeRef option) list) (constraints: TypeConstraint list) =
        for g, (_, b) in List.zip gps tps do
            match b with
            | Some b -> g.Bounds <- [this.Resolve u env b]
            | None -> ()
        for c in constraints do
            match gps |> List.tryFind (fun g -> g.Name = c.Param) with
            | Some g ->
                g.Bounds <- g.Bounds @ (c.Bounds |> List.map (this.Resolve u env))
                g.Kinds <- g.Kinds @ c.Kinds
            | None -> ()

    member this.Headers () =
        for u, d, _ in List.ofSeq typeDecls do
            let tps, constraints =
                match d with
                | ClassDecl c -> c.TypeParams, c.Constraints
                | StructDecl s -> s.TypeParams, []
                | ProtocolDecl p -> p.TypeParams, []
                | MixinDecl m -> m.TypeParams, []
                | _ -> [], []
            u.GenericParams <- this.MakeGenericParams false tps
            let env = this.TypeEnvOf u
            this.ApplyBounds u env u.GenericParams tps constraints
        for u, d, _ in List.ofSeq typeDecls do
            let env = this.TypeEnvOf u
            let res = this.Resolve u env
            let members, impls =
                match d with
                | ClassDecl c ->
                    match c.Parent with
                    | Some p ->
                        match res p with
                        | TError -> ()
                        | TUser (pu, _) as pt when pu.Kind = KMixin -> u.Includes.Add((pu, (match pt with TUser (_, a) -> a | _ -> [])))
                        | TUser (pu, _) as pt when pu.Kind = KProtocol -> u.Interfaces <- u.Interfaces @ [pt]
                        | TNet (t, _) as pt when t.IsInterface -> u.Interfaces <- u.Interfaces @ [pt]
                        | pt -> u.BaseType <- Some pt
                    | None -> ()
                    u.IsAbstract <- c.IsAbstract
                    c.Members, c.Implements
                | StructDecl s -> s.Members, s.Implements
                | ProtocolDecl p -> p.Members, p.Parents
                | MixinDecl m -> m.Members, []
                | EnumDecl e ->
                    u.IsFlags <- e.IsFlags
                    match e.UnderlyingType with
                    | Some t ->
                        match res t with
                        | TNet (ty, []) when ty.IsPrimitive -> u.EnumUnderlying <- ty
                        | _ -> this.Err e.Span "An enum's underlying type must be an integer type"
                    | None -> ()
                    e.Members, []
                | _ -> [], []
            let impls = impls @ (members |> List.collect (function ImplementsDecl (ts, _) -> ts | _ -> []))
            for i in impls do
                match res i with
                | TError -> ()
                | TUser (mu, args) when mu.Kind = KMixin -> u.Includes.Add((mu, args))
                | t -> u.Interfaces <- u.Interfaces @ [t]
            for m in members do
                match m with
                | IncludeDecl (ts, _) ->
                    for t in ts do
                        if t = Named ("DynamicMessages", []) then u.DynamicMessages <- true else
                        match res t with
                        | TUser (mu, args) when mu.Kind = KMixin -> u.Includes.Add((mu, args))
                        | TUser (pu, _) as pt when pu.Kind = KProtocol -> u.Interfaces <- u.Interfaces @ [pt]
                        | TError -> ()
                        | other -> this.Err (declSpan m) ("'" + displayName other + "' is not a mixin")
                | _ -> ()
        // Interfaces a mixin implements carry over to the types including it
        for u, _, _ in List.ofSeq typeDecls do
            for mu, args in List.ofSeq u.Includes do
                for i in mu.Interfaces do
                    let i = userSubst mu args i
                    if not (List.contains i u.Interfaces) then u.Interfaces <- u.Interfaces @ [i]

    // -----------------------------------------------------------------------
    // Pass 3: members
    // -----------------------------------------------------------------------

    member this.AliasesOf (u: UserType) =
        match aliases.TryGetValue u with
        | true, d -> d
        | _ ->
            let d = Dictionary<string, string>()
            aliases.[u] <- d
            d

    member this.ILNameFor (u: UserType) (name: string) (ret: ResolvedType) (paramCount: int) (isStatic: bool) =
        match name with
        | "initialize" -> ".ctor"
        | "to_s" when paramCount = 0 && not isStatic -> "ToString"
        | "hash" when paramCount = 0 && not isStatic -> "GetHashCode"
        | "<=>" -> "CompareTo"
        | n when opNames.ContainsKey n -> opNames.[n]
        | n when n.EndsWith "=" && n.Length > 1 && Char.IsLetter n.[0] -> "set_" + toPascalCase (n.TrimEnd('='))
        | n when n.EndsWith "?" ->
            let il, _ = mangleName n
            match ret with
            | t when t = tBool || isError t -> il
            | TNullable _ -> toPascalCase (n.TrimEnd('?')) + "OrDefault"
            | _ -> toPascalCase (n.TrimEnd('?')) + "Question"
        | n -> fst (mangleName n)

    member this.DeclareMethod (u: UserType) (env0: Map<string, ResolvedType>) (m: MethodDef) (vis: Visibility) : MethodSym =
        let ms = MethodSym(m.Name, u)
        ms.Decl <- Some m
        ms.Span <- m.Span
        ms.Visibility <- vis
        ms.IsStatic <- m.IsStatic || u.Kind = KModule
        ms.IsAsync <- m.IsAsync
        ms.Attributes <- m.Attributes
        ms.IsCtor <- m.Name = "initialize" && not m.IsStatic
        let gps = this.MakeGenericParams true m.TypeParams
        ms.GenericParams <- gps
        let env = gps |> List.fold (fun (e: Map<string, ResolvedType>) g -> e.Add(g.Name, TParam g)) env0
        this.ApplyBounds u env gps m.TypeParams []
        ms.TypeEnv <- env
        let res = this.Resolve u env
        ms.Params <-
            m.Params |> List.map (fun p ->
                let t =
                    match p.TypeAnnot with
                    | Inferred ->
                        match p.Kind with
                        | BlockParam -> TFunc ([], TVoid, None)
                        | _ ->
                            ms.IsStructuralTemplate <- true
                            TError
                    | ta ->
                        let t = res ta
                        match p.Kind with
                        | Variadic -> tArray t
                        | VariadicKw -> tHash tSymbol t
                        | _ -> t
                { Name = p.Name.TrimStart('@'); Type = t; Kind = p.Kind; Default = p.Default; IvarShorthand = p.ShortAssign })
        // An untyped parameter with a literal default takes the default's type
        for p in ms.Params do
            if isError p.Type then
                match p.Default with
                | Some (IntLiteral _) -> p.Type <- tInt
                | Some (FloatLiteral _) -> p.Type <- tFloat
                | Some (StringLiteral _) -> p.Type <- tString
                | Some (BoolLiteral _) -> p.Type <- tBool
                | Some (SymbolLiteral _) -> p.Type <- tSymbol
                | _ -> ()
        ms.IsStructuralTemplate <- ms.Params |> List.exists (fun p -> isError p.Type)
        let ret =
            match m.ReturnType with
            | Inferred ->
                if ms.IsCtor then TVoid
                elif m.Name.EndsWith "?" then tBool
                elif vis = Private || ms.IsStructuralTemplate then
                    ms.ReturnInferred <- true
                    TError
                elif m.Name.EndsWith "=" then TVoid
                else TNil
            | SelfType when ms.IsStatic -> this.SelfTypeOf u
            | t -> res t
        ms.ReturnType <-
            if m.IsAsync && not ms.ReturnInferred then
                match ret with
                | TVoid | TNil -> net typeof<Threading.Tasks.Task>
                | t -> TNet (typedefof<Threading.Tasks.Task<_>>, [t])
            else ret
        ms.ILName <- this.ILNameFor u m.Name ret ms.Params.Length ms.IsStatic
        if m.Name.EndsWith "?" && ret <> tBool && not (isError ret) && m.ReturnType = Inferred then
            this.Error (QuestionMethodNotBool (m.Name, m.Span))
        ms.IsAbstract <- m.Body.IsNone
        if m.Name.EndsWith "=" && Char.IsLetter m.Name.[0] then ms.Kind <- MkNormal
        // Instance variables from `@name` parameters
        for p in ms.Params do
            if p.IvarShorthand && not (isError p.Type) then
                this.DeclareField u p.Name p.Type false |> ignore
        ms

    member this.DeclareField (u: UserType) (name: string) (t: ResolvedType) (isStatic: bool) : FieldSym =
        match u.Fields |> Seq.tryFind (fun f -> f.Name = name) with
        | Some f ->
            if isError f.Type then f.Type <- t
            f
        | None ->
            let f = { Name = name; ILName = (if isStatic then toPascalCase name else backingFieldName name); Type = t; Owner = u
                      IsStatic = isStatic; IsConst = false; Initializer = None; Visibility = Private; Attributes = [] }
            u.Fields.Add f
            f

    member this.DeclareProperty (u: UserType) (env: Map<string, ResolvedType>) (p: PropertyDef) (isStatic: bool) =
        let t = this.Resolve u env p.TypeAnnot
        let pascal = toPascalCase p.Name
        let isProto = u.Kind = KProtocol
        let prop =
            match u.Properties |> Seq.tryFind (fun x -> x.Name = p.Name) with
            | Some x -> x
            | None ->
                let backing =
                    if isProto then None
                    else
                        let f = this.DeclareField u p.Name t isStatic
                        f.Initializer <- p.Default
                        Some f
                let x = { Name = p.Name; ILName = pascal; Type = t; Owner = u; Getter = null; Setter = null
                          Backing = backing; IsStatic = isStatic; Attributes = p.Attributes }
                u.Properties.Add x
                x
        if p.Default.IsSome then
            match prop.Backing with
            | Some f -> f.Initializer <- p.Default
            | None -> ()
        if (p.Kind = PropertyRW || p.Kind = GetterOnly) && isNull prop.Getter then
            let g = MethodSym(p.Name, u)
            g.ILName <- "get_" + pascal
            g.Kind <- MkGetter prop
            g.ReturnType <- t
            g.Visibility <- p.ReadVis
            g.IsStatic <- isStatic
            g.IsAbstract <- isProto
            g.BindState <- 2
            g.Span <- p.Span
            prop.Getter <- g
            u.Methods.Add g
        if (p.Kind = PropertyRW || p.Kind = SetterOnly) && isNull prop.Setter then
            let s = MethodSym(p.Name + "=", u)
            s.ILName <- "set_" + pascal
            s.Kind <- MkSetter prop
            s.ReturnType <- TVoid
            s.Params <- [ { Name = "value"; Type = t; Kind = Positional; Default = None; IvarShorthand = false } ]
            s.Visibility <- p.WriteVis
            s.IsStatic <- isStatic
            s.IsAbstract <- isProto
            s.BindState <- 2
            s.Span <- p.Span
            prop.Setter <- s
            u.Methods.Add s

    /// Declares the members of a type body. `asStatic` copies instance members as class methods (`extend`).
    member this.DeclareMembers (u: UserType) (env: Map<string, ResolvedType>) (members: Decl list) (fromMixin: UserType) (asStatic: bool) =
        let mutable vis = Public
        for d in members do
            match d with
            | VisibilityBlock (v, _, _) -> vis <- v
            | MethodDecl m ->
                let v = if m.Visibility = Public then vis else m.Visibility
                // `@[Alias("name")]` works like `alias name, method`
                for a in m.Attributes do
                    match a with
                    | { Name = "Alias"; Args = [StringLiteral ([TextPart alias], _)] } -> (this.AliasesOf u).[alias] <- m.Name
                    | { Name = "Alias" } -> this.Err a.Span "@[Alias] takes the other name as a string"
                    | _ -> ()
                if not (isNull fromMixin) && m.IsAbstract then
                    () // `requires def`: the including type provides it
                elif not (isNull fromMixin) && m.IsStatic then
                    () // a mixin's own class methods stay with the mixin
                else
                    let m = if asStatic then { m with IsStatic = true } else m
                    let ms = this.DeclareMethod u env m v
                    if not (isNull fromMixin) then ms.FromMixin <- fromMixin
                    if u.Kind = KProtocol && m.Body.IsSome then ms.IsVirtual <- true
                    if m.Attributes |> List.exists (fun a -> a.Name = "Property") && m.Params.IsEmpty then
                        let prop = { Name = m.Name; ILName = toPascalCase m.Name; Type = ms.ReturnType; Owner = u; Getter = ms
                                     Setter = null; Backing = None; IsStatic = ms.IsStatic; Attributes = [] }
                        ms.ILName <- "get_" + prop.ILName
                        ms.Kind <- MkGetter prop
                        u.Properties.Add prop
                    u.Methods.Add ms
            | PropertyDecl p ->
                let p = if p.ReadVis = Public && vis <> Public then { p with ReadVis = vis; WriteVis = vis } else p
                if isNull fromMixin || not asStatic then this.DeclareProperty u env p asStatic
            | ExprStatement (Expr.Assign (LocalTarget n, value, _)) when isConstName n && isNull fromMixin ->
                let f = this.DeclareField u n TError true
                u.Fields.Remove f |> ignore
                let f = { f with Initializer = Some value; IsConst = true; Visibility = Public; ILName = n }
                u.Fields.Add f
            | ExprStatement (TypedLocal (n, t, value, _)) ->
                // struct-style field declaration
                let p = { Kind = PropertyRW; Name = n; TypeAnnot = t; Default = value; ReadVis = vis; WriteVis = vis
                          Attributes = []; Span = declSpan d }
                this.DeclareProperty u env p false
            | AliasDecl (newName, orig, _) -> (this.AliasesOf u).[newName] <- orig

            | ExprStatement (Call (None, "method_missing", _, _, _, _)) -> u.DynamicMessages <- true
            | _ -> ()

    member this.Members () =
        for u, d, _ in List.ofSeq typeDecls do
            let env = this.TypeEnvOf u
            match d with
            | ClassDecl c -> this.DeclareMembers u env c.Members null false
            | StructDecl s ->
                for f in s.Fields do this.DeclareProperty u env f false
                this.DeclareMembers u env s.Members null false
            | ProtocolDecl p -> this.DeclareMembers u env p.Members null false
            | MixinDecl m -> this.DeclareMembers u env m.Members null false
            | EnumDecl e ->
                if u.Kind = KEnum then
                    let mutable next = if e.IsFlags then 1L else 0L
                    for c in e.Cases do
                        let v =
                            match c.Value with
                            | Some (IntLiteral (v, _)) -> v
                            | Some (BinaryOp ("<<", IntLiteral (a, _), IntLiteral (b, _), _)) -> a <<< int b
                            | Some other -> this.Err (exprSpan other) "Enum values must be integer literals"; next
                            | None -> next
                        u.EnumCases.Add((c.Name, v))
                        next <- if e.IsFlags then (if v = 0L then 1L else v * 2L) else v + 1L
                    // Methods go to a companion static class, taking the enum value as `self`
                    let comp = UserType(u.Name + "Extensions", u.Namespace, KModule)
                    comp.IsStaticModule <- true
                    types.Add comp
                    enumCompanions.[u] <- comp
                    let mutable vis = Public
                    for m in e.Members do
                        match m with
                        | VisibilityBlock (v, _, _) -> vis <- v
                        | MethodDecl md ->
                            let ms = this.DeclareMethod comp env md (if md.Visibility = Public then vis else md.Visibility)
                            if not md.IsStatic then
                                ms.ExtensionOf <- Some (TUser (u, []))
                                extensionMethods.Add ms
                            else ms.Owner <- comp
                            comp.Methods.Add ms
                        | _ -> ()
                else
                    for c in e.Cases do u.ComplexCases.Add((c.Name, c.ArgExprs))
                    this.DeclareMembers u env e.Members null false
            | _ -> ()
        // Mixins: copy instance members into including types (`extend` copies them as class methods)
        for u, d, _ in List.ofSeq typeDecls do
            let members =
                match d with
                | ClassDecl c -> c.Members
                | StructDecl s -> s.Members
                | _ -> []
            let copy (mu: UserType) (args: ResolvedType list) (asStatic: bool) =
                match typeDecls |> Seq.tryFind (fun (x, _, _) -> obj.ReferenceEquals(x, mu)) with
                | Some (_, MixinDecl md, _) ->
                    let env =
                        List.zip mu.GenericParams (List.truncate mu.GenericParams.Length (args @ List.replicate mu.GenericParams.Length tObject))
                        |> List.fold (fun (e: Map<string, ResolvedType>) (g, a) -> e.Add(g.Name, a)) (this.TypeEnvOf u)
                    // skip members the type defines itself
                    let own = u.Methods |> Seq.map (fun m -> m.Name) |> Set.ofSeq
                    let ms = md.Members |> List.filter (function MethodDecl m -> not (own.Contains m.Name) | _ -> true)
                    this.DeclareMembers u env ms mu asStatic
                | _ -> ()
            for mu, args in List.ofSeq u.Includes do copy mu args false
            match d with
            | MixinDecl md when md.Members |> List.exists (function ExtendDecl ([SelfType], _) -> true | _ -> false) ->
                // `extend self`: the mixin's methods are also class methods of the mixin
                let ms = md.Members |> List.filter (function MethodDecl m -> not m.IsAbstract | _ -> false)
                this.DeclareMembers u (this.TypeEnvOf u) ms u true
            | _ -> ()
            for m in members do
                match m with
                | ExtendDecl (ts, _) ->
                    for t in ts do
                        match this.Resolve u (this.TypeEnvOf u) t with
                        | TUser (mu, args) when mu.Kind = KMixin -> copy mu args true
                        | TError -> ()
                        | other -> this.Err (declSpan m) ("'" + displayName other + "' is not a mixin")
                | _ -> ()
        // Top-level methods and constants
        for m, ns in topMethods do
            let md = this.ModuleFor ns
            let ms = this.DeclareMethod md Map.empty { m with IsStatic = true } m.Visibility
            md.Methods.Add ms
        for n, value, ns, _ in topConsts do
            let md = this.ModuleFor ns
            let f = { Name = n; ILName = n; Type = TError; Owner = md; IsStatic = true; IsConst = true
                      Initializer = Some value; Visibility = Public; Attributes = [] }
            md.Fields.Add f
        // Extensions
        for d, ns in extensionDecls do
            match d with
            | ExtensionDecl e ->
                let targetName, rawArgs =
                    match e.TargetType with
                    | Named (n, args) -> n, args
                    | _ -> "", []
                // Unknown single-name type arguments (`extension class Array[T]`) are generic parameters
                let gpNames =
                    rawArgs |> List.choose (function
                        | Named (n, []) when (this.FindUserType ns n).IsNone && not (primitiveNames.ContainsKey n)
                                             && (this.FindNetType ns n 0).IsNone -> Some n
                        | _ -> None)
                let modName = (if targetName = "" then "Object" else targetName) + "Extensions"
                let md = UserType(modName, ns, KModule)
                md.IsStaticModule <- true
                types.Add md
                let mutable vis = Public
                for m in e.Members do
                    match m with
                    | VisibilityBlock (v, _, _) -> vis <- v
                    | MethodDecl m ->
                        let m = { m with TypeParams = (gpNames |> List.map (fun n -> n, None)) @ m.TypeParams; IsStatic = true }
                        let ms = this.DeclareMethod md Map.empty m (if m.Visibility = Public then vis else m.Visibility)
                        let target = this.ResolveTypeIn ms.TypeEnv ns None e.TargetType
                        md.Methods.Add ms
                        match target with
                        | TNet (def, []) when def.IsAbstract && def.IsSealed ->
                            // a static class (Kernel): the methods are free functions
                            kernelMethods.Add ms
                        | _ ->
                            ms.ExtensionOf <- Some target
                            extensionMethods.Add ms
                    | _ -> ()
            | _ -> ()

    // -----------------------------------------------------------------------
    // Pass 4: constructors, overrides, interface conformance, IL names of `!` pairs
    // -----------------------------------------------------------------------

    member this.NetCtors (t: ResolvedType) =
        match t with
        | TNet (def, _) ->
            def.GetConstructors(BindingFlags.Public ||| BindingFlags.NonPublic ||| BindingFlags.Instance)
            |> Array.filter (fun c -> c.IsPublic || c.IsFamily || c.IsFamilyOrAssembly)
            |> Array.toList
        | _ -> []

    member this.EnsureCtors (u: UserType) (visited: HashSet<UserType>) =
        if visited.Add u && (u.Kind = KClass || u.Kind = KStruct || u.Kind = KComplexEnum) then
            let hasCtor = u.Methods |> Seq.exists (fun m -> m.IsCtor)
            if not hasCtor then
                match u.Kind, u.BaseType with
                | KStruct, _ ->
                    // A struct gets a constructor taking every field, in order
                    let props = u.Properties |> Seq.filter (fun p -> p.Backing.IsSome && not p.IsStatic) |> List.ofSeq
                    if not props.IsEmpty then
                        let c = MethodSym("initialize", u)
                        c.ILName <- ".ctor"
                        c.IsCtor <- true
                        c.ReturnType <- TVoid
                        c.Params <- props |> List.map (fun p ->
                            { Name = p.Name; Type = p.Type; Kind = Positional; IvarShorthand = true
                              Default = (match p.Backing with Some f -> f.Initializer | None -> None) })
                        c.Span <- u.Span
                        u.Methods.Add c
                | _, Some (TUser (bu, bargs)) ->
                    this.EnsureCtors bu visited
                    for bc in bu.Methods |> Seq.filter (fun m -> m.IsCtor) |> List.ofSeq do
                        let c = MethodSym("initialize", u)
                        c.ILName <- ".ctor"
                        c.IsCtor <- true
                        c.ReturnType <- TVoid
                        c.Params <- bc.Params |> List.map (fun p -> { p with Type = userSubst bu bargs p.Type; IvarShorthand = false })
                        c.Visibility <- bc.Visibility
                        c.Span <- u.Span
                        c.Implements.Add(MUser (bc, bargs, []))   // marks the forwarded base constructor
                        u.Methods.Add c
                    if not (u.Methods |> Seq.exists (fun m -> m.IsCtor)) then
                        let c = MethodSym("initialize", u)
                        c.ILName <- ".ctor"; c.IsCtor <- true; c.ReturnType <- TVoid; c.Span <- u.Span
                        u.Methods.Add c
                | _, Some (TNet _ as bt) ->
                    for bc in this.NetCtors bt do
                        let c = MethodSym("initialize", u)
                        c.ILName <- ".ctor"
                        c.IsCtor <- true
                        c.ReturnType <- TVoid
                        let subst = match bt with TNet (d, a) -> typeSubst d a (fun _ -> TError) | _ -> (fun _ -> TError)
                        c.Params <- bc.GetParameters() |> Array.toList |> List.map (fun p ->
                            { Name = p.Name; Type = fromClr subst p.ParameterType; Kind = Positional; IvarShorthand = false
                              Default = None })
                        c.Visibility <- if bc.IsPublic then Public else Protected
                        c.Span <- u.Span
                        c.Implements.Add(MNet (bc, bt, []))
                        u.Methods.Add c
                | _ ->
                    let c = MethodSym("initialize", u)
                    c.ILName <- ".ctor"; c.IsCtor <- true; c.ReturnType <- TVoid; c.Span <- u.Span
                    u.Methods.Add c

    /// The method of a base type that `ms` overrides, if any.
    member this.FindBaseMethod (u: UserType) (ms: MethodSym) : MethodRef option =
        let rec walk (bt: ResolvedType option) =
            match bt with
            | Some (TUser (bu, bargs) as t) ->
                let s = userSubst bu bargs
                let found =
                    bu.Methods |> Seq.tryFind (fun bm ->
                        bm.ILName = ms.ILName && not bm.IsStatic && not bm.IsCtor && bm.Params.Length = ms.Params.Length
                        && List.forall2 (fun (a: ParamSym) (b: ParamSym) -> s a.Type = b.Type || isError b.Type) bm.Params ms.Params)
                match found with
                | Some bm -> Some (MUser (bm, bargs, []))
                | None -> walk bu.BaseType
            | Some (TNet (def, args) as t) ->
                let subst = typeSubst def args (fun _ -> TError)
                let candidates =
                    def.GetMethods(BindingFlags.Public ||| BindingFlags.NonPublic ||| BindingFlags.Instance)
                    |> Array.filter (fun m ->
                        m.Name = ms.ILName && m.IsVirtual && not m.IsFinal && m.GetParameters().Length = ms.Params.Length
                        && Array.forall2 (fun (p: ParameterInfo) (q: ParamSym) -> fromClr subst p.ParameterType = q.Type)
                                          (m.GetParameters()) (List.toArray ms.Params))
                match Array.tryHead candidates with
                | Some m -> Some (MNet (m, t, []))
                | None -> None
            | _ -> None
        match u.Kind with
        | KStruct -> walk (Some (net typeof<ValueType>))
        | _ -> walk (match u.BaseType with Some b -> Some b | None -> Some tObject)

    /// Methods an interface type requires: (name, method, is abstract)
    /// The methods an interface requires: name, IL name, abstract, parameter count, reference.
    member this.InterfaceMethods (i: ResolvedType) : (string * string * bool * int * MethodRef) list =
        match i with
        | TUser (pu, args) when pu.Kind = KProtocol ->
            let own =
                pu.Methods |> Seq.filter (fun m -> not m.IsStatic)
                |> Seq.map (fun m -> m.Name, m.ILName, m.IsAbstract, m.Params.Length, MUser (m, args, [])) |> List.ofSeq
            own @ (pu.Interfaces |> List.map (userSubst pu args) |> List.collect this.InterfaceMethods)
        | TNet (def, _) when def.IsInterface ->
            def.GetMethods() |> Array.filter (fun m -> m.IsAbstract && not m.IsStatic)
            |> Array.map (fun m ->
                let name = if m.IsSpecialName && m.Name.StartsWith "get_" then toSnakeCase (m.Name.Substring 4) else toSnakeCase m.Name
                name, m.Name, true, m.GetParameters().Length, MNet (m, i, []))
            |> Array.toList
        | _ -> []

    member this.AllMethodsOf (u: UserType) : MethodSym list =
        let own = List.ofSeq u.Methods
        match u.BaseType with
        | Some (TUser (bu, _)) -> own @ this.AllMethodsOf bu
        | _ -> own

    member this.FinishTypes () =
        let visited = HashSet<UserType>(HashIdentity.Reference)
        for u in List.ofSeq types do this.EnsureCtors u visited
        for u in List.ofSeq types do
            // `name` / `name!` pairs
            for ms in List.ofSeq u.Methods do
                if ms.Name.EndsWith "!" && ms.Name.Length > 1 then
                    let twinName = ms.Name.TrimEnd('!')
                    match u.Methods |> Seq.tryFind (fun m -> m.Name = twinName && m.IsStatic = ms.IsStatic) with
                    | Some twin ->
                        let p = toPascalCase twinName
                        let twinRet = twin.ReturnType
                        let raises = (twinRet = tBool || (match twinRet with TNullable _ -> true | _ -> false))
                                     && not (match ms.ReturnType with TNullable _ -> true | _ -> false)
                        if raises then
                            twin.ILName <- "Try" + p
                            ms.ILName <- p
                        elif ms.ReturnType = TVoid || ms.ReturnType = TNil then ms.ILName <- p + "InPlace"
                        else ms.ILName <- p + "Bang"
                    | None -> ()
            // `x=` setter with an `x` getter makes a property
            for ms in List.ofSeq u.Methods do
                if ms.Name.Length > 1 && ms.Name.EndsWith "=" && Char.IsLetter ms.Name.[0] && ms.Kind = MkNormal && ms.Params.Length = 1 then
                    let getName = ms.Name.TrimEnd('=')
                    match u.Methods |> Seq.tryFind (fun m -> m.Name = getName && m.Params.IsEmpty && m.Kind = MkNormal && m.IsStatic = ms.IsStatic) with
                    | Some g ->
                        let prop = { Name = getName; ILName = toPascalCase getName; Type = ms.Params.Head.Type; Owner = u
                                     Getter = g; Setter = ms; Backing = None; IsStatic = ms.IsStatic; Attributes = [] }
                        g.ILName <- "get_" + prop.ILName
                        g.Kind <- MkGetter prop
                        ms.Kind <- MkSetter prop
                        u.Properties.Add prop
                    | None -> ()
        for u in List.ofSeq types do
            if u.Kind = KClass || u.Kind = KStruct || u.Kind = KComplexEnum then
                for ms in List.ofSeq u.Methods do
                    if not ms.IsStatic && not ms.IsCtor && ms.ExtensionOf.IsNone then
                        match this.FindBaseMethod u ms with
                        | Some b ->
                            ms.IsVirtual <- true
                            ms.Implements.Add b
                        | None ->
                            if u.Kind = KClass && ms.Visibility <> Private then ms.IsVirtual <- true
                            if ms.IsAbstract then ms.IsVirtual <- true
                // Interface conformance
                let all = this.AllMethodsOf u
                let reported = HashSet<string>()
                for i in u.Interfaces do
                    for name, ilName, isAbstract, arity, iref in this.InterfaceMethods i do
                        let byIL = all |> List.tryFind (fun m -> m.ILName = ilName && not m.IsStatic)
                        let byName = all |> List.tryFind (fun m -> m.Name = name && m.Params.Length = arity && not m.IsStatic && not m.IsCtor)
                        match byIL, byName with
                        | Some m, _ -> m.IsVirtual <- true
                        | None, Some m ->
                            // implemented under another IL name (a getter for a method): explicit override
                            m.IsVirtual <- true
                            if obj.ReferenceEquals(m.Owner, u) then m.Implements.Add iref
                        | None, None ->
                            if isAbstract && not u.IsAbstract && reported.Add name then
                                this.Error (NotImplemented (u.Name, displayName i, name, u.Span))

    // -----------------------------------------------------------------------
    // Member lookup
    // -----------------------------------------------------------------------

    member this.UserMethodsNamed (u: UserType) (name: string) (isStatic: bool) : MethodSym list =
        let name = match (this.AliasesOf u).TryGetValue name with | true, o -> o | _ -> name
        u.Methods |> Seq.filter (fun m -> m.Name = name && m.IsStatic = isStatic && not m.IsCtor) |> List.ofSeq

    static member NetNames (name: string) : string list =
        if name.Length > 0 && Char.IsDigit name.[0] then ["Item" + string (int name + 1)]
        else
            let bare = name.TrimEnd('?', '!', '=')
            let p = toPascalCase bare
            [ yield name
              match bare with
              | "to_s" -> yield "ToString"
              | "hash" -> yield "GetHashCode"
              | "class" -> yield "GetType"
              | "length" | "size" -> yield! ["Length"; "Count"]
              | "starts_with" -> yield "StartsWith"
              | "matches" when name.EndsWith "?" -> yield "IsMatch"
              | _ -> ()
              if name.EndsWith "?" then yield! ["Is" + p; p; "Has" + p; p + "OrDefault"]
              else yield p ]
            |> List.distinct

    /// Candidate members of a .NET type (and its supertypes) called `name`.
    member this.NetMemberCands (t: ResolvedType) (name: string) (isStatic: bool) : Cand list =
        let levels =
            match t with
            | TNet _ | TArr _ -> t :: (if isStatic then [] else allSupertypes t)
            | _ -> if isStatic then [] else allSupertypes t
        let isSetter = name.Length > 1 && name.EndsWith "=" && Char.IsLetter name.[0]
        let names = Binder.NetNames name
        let flags = BindingFlags.Public ||| BindingFlags.DeclaredOnly ||| (if isStatic then BindingFlags.Static else BindingFlags.Instance)
        let rec scan (levels: ResolvedType list) =
            match levels with
            | [] -> []
            | (TNet (def, _) as lt) :: rest ->
                let tryName (n: string) =
                    let byAttr (m: MemberInfo) = amethystNameOf m = Some name
                    let methods =
                        if isSetter then []
                        else
                            def.GetMethods(flags) |> Array.filter (fun m ->
                                (m.Name = n || byAttr m) && not m.IsSpecialName)
                            |> Array.toList
                    let props =
                        def.GetProperties(flags) |> Array.filter (fun p -> p.Name = n || byAttr p) |> Array.toList
                    let fields =
                        if isSetter then []
                        else def.GetFields(flags) |> Array.filter (fun f -> f.Name = n || byAttr f) |> Array.toList
                    [ for m in methods do yield this.CandOfNet (m :> MethodBase) lt false
                      for p in props do
                          let acc = if isSetter then p.GetSetMethod() else p.GetGetMethod()
                          if not (isNull acc) then
                              let c = this.CandOfNet (acc :> MethodBase) lt false
                              let c = if not isSetter && propertyIsNullable p && not (isNullable c.Ret) && isReferenceType c.Ret
                                      then { c with Ret = TNullable c.Ret } else c
                              yield c
                      for f in fields do
                          yield { Kind = CField (FNet (f, lt)); Params = []; Ret = fromClr (typeSubst def (match lt with TNet (_, a) -> a | _ -> []) (fun _ -> TError)) f.FieldType
                                  NVars = 0; VarKinds = [||]; VarBounds = [||]; IsExtension = false; SelfType = lt
                                  IsStatic = f.IsStatic; Virtual = false; RetGenericNullable = false } ]
                let indexer () =
                    if name <> "[]" && name <> "[]=" then []
                    else
                        let isSet = name = "[]="
                        if def.IsArray then
                            def.GetMethods(flags) |> Array.filter (fun m -> m.Name = (if isSet then "Set" else "Get"))
                            |> Array.map (fun m -> this.CandOfNet (m :> MethodBase) lt false) |> Array.toList
                        else
                            [ for p in def.GetProperties(flags) do
                                if p.GetIndexParameters().Length > 0 then
                                    let acc = if isSet then p.GetSetMethod() else p.GetGetMethod()
                                    if not (isNull acc) then yield this.CandOfNet (acc :> MethodBase) lt false ]
                let found =
                    match indexer () with
                    | [] -> names |> List.tryPick (fun n -> match tryName n with [] -> None | l -> Some l)
                    | l -> Some l
                match found with
                | Some l -> l
                | None -> scan rest
            | (TArr _ as lt) :: rest ->
                match clrOf lt with
                | Some c -> scan (TNet (c, []) :: rest)
                | None -> scan rest
            | _ :: rest -> scan rest
        scan levels

    member this.CandOfNet (m: MethodBase) (declType: ResolvedType) (isExt: bool) : Cand =
        let def, args = match declType with TNet (d, a) -> d, a | _ -> null, []
        let mgen = if m.IsGenericMethodDefinition then m.GetGenericArguments() else [||]
        let subst =
            if isNull def then (fun (p: Type) -> if p.IsGenericMethodParameter then TVar p.GenericParameterPosition else TError)
            else typeSubst def args (fun p -> TVar p.GenericParameterPosition)
        let ps = m.GetParameters()
        let ps = if isExt then ps.[1..] else ps
        let cparams =
            ps |> Array.map (fun p ->
                let isParams = p.GetCustomAttribute<ParamArrayAttribute>() |> isNull |> not
                let pt = fromClr subst p.ParameterType
                let pt =
                    match pt with
                    | TVar _ | TNullable _ -> pt
                    | TNet _ | TUser _ when not isParams && isReferenceType pt && not p.IsOut && paramAcceptsNull p -> TNullable pt
                    | _ -> pt
                { PName = (match p.GetCustomAttribute<Amethyst.Runtime.AmethystNameAttribute>() with null -> toSnakeCase p.Name | a -> a.OriginalName)
                  PType = pt
                  PKind = if isParams then Variadic else Positional
                  PDefault = if p.HasDefaultValue || p.IsOptional then NetDefault (if p.HasDefaultValue then p.DefaultValue else null) else NoDefault
                  IsOut = p.ParameterType.IsByRef && p.IsOut
                  IsRef = p.ParameterType.IsByRef && not p.IsOut })
            |> Array.toList
        let ret, genNullable =
            match m with
            | :? MethodInfo as mi ->
                let r = fromClr subst mi.ReturnType
                let nullable = returnIsNullable mi
                if nullable then
                    match r with
                    | TVar _ -> r, true
                    | r when isReferenceType r && not (isNullable r) -> TNullable r, false
                    | r -> r, false
                else r, false
            | _ -> declType, false
        let kinds =
            mgen |> Array.map (fun g ->
                let a = g.GenericParameterAttributes
                [ if a.HasFlag GenericParameterAttributes.ReferenceTypeConstraint then yield "class"
                  if a.HasFlag GenericParameterAttributes.NotNullableValueTypeConstraint then yield "struct" ])
        let bounds =
            mgen |> Array.map (fun g ->
                g.GetGenericParameterConstraints() |> Array.filter (fun c -> c <> typeof<ValueType>)
                |> Array.map (fromClr subst) |> Array.toList)
        { Kind = CMethod (MNet (m, declType, []))
          Params = cparams
          Ret = ret
          NVars = mgen.Length
          VarKinds = kinds
          VarBounds = bounds
          IsExtension = isExt
          SelfType = (if isExt then fromClr subst (m.GetParameters().[0].ParameterType) else declType)
          IsStatic = m.IsStatic && not isExt
          Virtual = m.IsVirtual && not m.IsFinal || (not (isNull def) && def.IsInterface)
          RetGenericNullable = genNullable }

    member this.ReturnTypeOf (ms: MethodSym) =
        if ms.IsStructuralTemplate then TError else
        if ms.ReturnInferred && ms.BindState = 0 then this.BindMethod ms
        if ms.ReturnInferred && ms.BindState = 1 && isError ms.ReturnType then
            this.Err ms.Span ("Cannot infer the return type of '" + ms.Name + "' (it is recursive); annotate it")
        ms.ReturnType

    member this.CandOfUser (ms: MethodSym) (declArgs: ResolvedType list) : Cand =
        let s = userSubst ms.Owner declArgs
        let mvars = ms.GenericParams
        let sv = substParams (fun p ->
                    if p.IsMethodParam then
                        match List.tryFindIndex (fun g -> obj.ReferenceEquals(g, p)) mvars with
                        | Some i -> Some (TVar i)
                        | None -> None
                    else None)
        let conv t = t |> s |> sv
        let ret = this.ReturnTypeOf ms
        { Kind = CMethod (MUser (ms, declArgs, []))
          Params = ms.Params |> List.map (fun p ->
            { PName = p.Name; PType = conv p.Type; PKind = p.Kind
              PDefault = (match p.Default with Some d -> UserDefault d | None -> NoDefault); IsOut = false; IsRef = false })
          Ret = (if ms.IsCtor then TUser (ms.Owner, declArgs) else conv ret)
          NVars = mvars.Length
          VarKinds = mvars |> List.map (fun g -> g.Kinds) |> Array.ofList
          VarBounds = mvars |> List.map (fun g -> g.Bounds |> List.map sv) |> Array.ofList
          IsExtension = ms.ExtensionOf.IsSome
          SelfType = (match ms.ExtensionOf with Some t -> conv t | None -> TUser (ms.Owner, declArgs))
          IsStatic = ms.IsStatic && ms.ExtensionOf.IsNone
          Virtual = ms.IsVirtual || ms.Owner.Kind = KProtocol
          RetGenericNullable = false }

    /// Instance or static methods called `name` on a type, nearest level first.
    member this.MemberCands (t: ResolvedType) (name: string) (isStatic: bool) : Cand list =
        match t with
        | TUser (u, args) ->
            let own = this.UserMethodsNamed u name isStatic
            if not own.IsEmpty then own |> List.map (fun m -> this.CandOfUser m args)
            else
                let s = userSubst u args
                let parents =
                    (match u.BaseType with
                     | Some b -> [s b]
                     | None -> if u.Kind = KStruct then [net typeof<ValueType>] elif u.Kind = KProtocol then [] else [tObject])
                    @ (if isStatic then [] else u.Interfaces |> List.map s)
                let rec firstNonEmpty (ps: ResolvedType list) =
                    match ps with
                    | [] -> []
                    | p :: rest ->
                        match this.MemberCands p name isStatic with
                        | [] -> firstNonEmpty rest
                        | l -> l
                let r = firstNonEmpty parents
                if r.IsEmpty && u.Kind = KProtocol && not isStatic then this.MemberCands tObject name false else r
        | TParam p ->
            let rec firstNonEmpty (ps: ResolvedType list) =
                match ps with
                | [] -> []
                | b :: rest ->
                    match this.MemberCands b name isStatic with
                    | [] -> firstNonEmpty rest
                    | l -> l
            firstNonEmpty (p.Bounds @ [tObject])
        | TNet _ | TArr _ -> this.NetMemberCands t name isStatic
        | TFunc _ -> this.NetMemberCands (net typeof<Delegate>) name isStatic
        | _ -> []

    // --- Library and extension methods ---

    member val private LibIndex : Dictionary<string, ResizeArray<MethodInfo>> = null with get, set
    member val private KernelIndex : Dictionary<string, ResizeArray<MethodInfo>> = null with get, set

    member this.EnsureLibIndex () =
        if isNull this.LibIndex then
            let ext = Dictionary<string, ResizeArray<MethodInfo>>()
            let kern = Dictionary<string, ResizeArray<MethodInfo>>()
            let add (d: Dictionary<string, ResizeArray<MethodInfo>>) k m =
                match d.TryGetValue k with
                | true, l -> l.Add m
                | _ -> d.[k] <- ResizeArray [m]
            for c in libraryClasses.Value do
                for m in c.GetMethods(BindingFlags.Public ||| BindingFlags.Static ||| BindingFlags.DeclaredOnly) do
                    let key = match amethystNameOf m with Some n -> n | None -> toSnakeCase m.Name
                    if m.IsDefined(typeof<Runtime.CompilerServices.ExtensionAttribute>, false) then add ext key m
                    else add kern key m
            this.LibIndex <- ext
            this.KernelIndex <- kern

    member this.LibraryExtCands (name: string) : Cand list =
        this.EnsureLibIndex ()
        let fromLib =
            match this.LibIndex.TryGetValue name with
            | true, l -> l |> Seq.map (fun m -> this.CandOfNet (m :> MethodBase) (net m.DeclaringType) true) |> List.ofSeq
            | _ -> []
        let fromUser =
            extensionMethods |> Seq.filter (fun m -> m.Name = name) |> Seq.map (fun m -> this.CandOfUser m []) |> List.ofSeq
        fromUser @ fromLib

    member this.KernelCands (name: string) : Cand list =
        this.EnsureLibIndex ()
        let user = kernelMethods |> Seq.filter (fun m -> m.Name = name) |> Seq.map (fun m -> this.CandOfUser m []) |> List.ofSeq
        match this.KernelIndex.TryGetValue name with
        | true, l -> user @ (l |> Seq.map (fun m -> this.CandOfNet (m :> MethodBase) (net m.DeclaringType) false) |> List.ofSeq)
        | _ -> user

    member this.IsPreferred (c: Cand) =
        match c.Kind with
        | CMethod (MNet (m, _, _)) -> m.IsDefined(typeof<Amethyst.Runtime.AmethystPreferredAttribute>, false)
        | _ -> false

    // -----------------------------------------------------------------------
    // Conversions
    // -----------------------------------------------------------------------

    member this.IsCovariantTo (src: ResolvedType) (dst: ResolvedType) =
        match dst with
        | TNet (def, dargs) when def.IsInterface && def.IsGenericTypeDefinition ->
            let gps = def.GetGenericArguments()
            match findSupertype (sameDefinition dst) src with
            | Some (TNet (_, sargs)) when sargs.Length = dargs.Length ->
                List.forall2 (fun (i: int) (sa, da) ->
                    sa = da
                    || (gps.[i].GenericParameterAttributes.HasFlag GenericParameterAttributes.Covariant
                        && isReferenceType sa && (match this.ConvCost sa da with Some _ -> true | None -> false)))
                    [0 .. sargs.Length - 1] (List.zip sargs dargs)
            | _ -> false
        | _ -> false

    /// The cost of an implicit conversion, or None when there is none.
    member this.ConvCost (src: ResolvedType) (dst: ResolvedType) : int option =
        if src = dst then Some 0
        else
        match src, dst with
        | (TError | TNever), _ | _, TError -> Some 0
        | _, TVoid -> Some 0
        | TNil, TNullable _ -> Some 1
        | TNil, d when not nullSafety && (isReferenceType d || isOpenGeneric d) -> Some 1
        | TNil, TParam p when not (List.contains "struct" p.Kinds) && not nullSafety -> Some 1
        | TNullable s, TNullable d -> this.ConvCost s d
        | s, TNullable d -> this.ConvCost s d |> Option.map ((+) 1)
        | TNullable s, d when not nullSafety -> this.ConvCost s d |> Option.map ((+) 1)
        | TNullable _, _ -> None
        | TNet (a, []), TNet (b, []) when numericTypes.Contains a && numericTypes.Contains b ->
            if widensTo a b then
                let rank = numericWidening |> List.find (fun (s, _) -> s = a) |> snd |> List.findIndex ((=) b)
                Some (1 + rank)
            else None
        | TFunc (ps, r, recv), TFunc (qs, s, recv2) when ps.Length = qs.Length && ps = qs && recv = recv2 ->
            if r = s then Some 0
            elif s = TVoid || s = TNil then Some 1
            elif isReferenceType r && isReferenceType (stripNullable s) then
                // delegate return types are covariant for reference types
                this.ConvCost r s |> Option.map (fun c -> c + 1)
            else None
        | TFunc _, TNet (t, []) when t = typeof<Delegate> || t = typeof<obj> -> Some 10
        | TArr e, TNet (l, [e2]) when l = typedefof<List<_>> && e = e2 -> Some 4
        | TNet (i, []), TNet (x, []) when i = typeof<int> && x = typeof<Index> -> Some 3
        | TNet (r, []), TNet (x, []) when r = typeof<Amethyst.Runtime.Range> && x = typeof<System.Range> -> Some 3
        | TVoid, _ -> None
        | _, TNet (o, []) when o = typeof<obj> -> Some 20
        | _ ->
            match allSupertypes src |> List.tryFindIndex ((=) dst) with
            | Some i -> Some (2 + i)
            | None ->
                if this.IsCovariantTo src dst then Some 5
                else None

    member this.Retype (e: BExpr) (t: ResolvedType) =
        if e.T = t then e else mk (BConv (e, CNone)) t e.Span

    /// Builds the conversion node for an implicit conversion known to exist.
    member this.ConvNode (e: BExpr) (dst: ResolvedType) : BExpr =
        let sp = e.Span
        if e.T = dst || isError dst || isError e.T || dst = TVoid then e
        else
        match e.T, dst with
        | TNever, _ -> this.Retype e dst
        | TNil, _ ->
            let v = if isValueType dst then mk BDefault dst sp else mk (BConst null) dst sp
            match e.K with
            | BConst _ | BNop | BDefault -> v
            | BSeq items when not items.IsEmpty ->
                // keep what comes before the final nil
                let front = List.take (items.Length - 1) items
                mk (BSeq (front @ [this.ConvNode (List.last items) dst])) dst sp
            | _ -> mk (BSeq [e; v]) dst sp
        | TNullable s, TNullable d ->
            if s = d then this.Retype e dst
            elif isValueType s then
                // lifted conversion: unwrap, convert, wrap (null → null)
                let tmp = LocalSym("$n", e.T, null)
                mk (BLet (tmp, e,
                          mk (BIf (mk (BIsNull (mk (BLocal tmp) e.T sp, true)) tBool sp,
                                   mk BDefault dst sp,
                                   this.ConvNode (mk (BConv (mk (BLocal tmp) e.T sp, CUnwrapNullable)) s sp) dst)) dst sp)) dst sp
            else this.Retype (this.ConvNode (this.Retype e s) d) dst
        | s, TNullable d ->
            let inner = this.ConvNode e d
            if isValueType d then mk (BConv (inner, CWrapNullable)) dst sp
            else this.Retype inner dst
        | TNullable s, d ->
            let inner = if isValueType s then mk (BConv (e, CUnwrapNullable)) s sp else this.Retype e s
            this.ConvNode inner d
        | TNet (a, []), TNet (b, []) when numericTypes.Contains a && numericTypes.Contains b ->
            mk (BConv (e, CNumeric)) dst sp
        | TArr el, TNet (l, [_]) when l = typedefof<List<_>> ->
            let ctor = typedefof<List<_>>.GetConstructors() |> Array.find (fun c ->
                        let ps = c.GetParameters()
                        ps.Length = 1 && ps.[0].ParameterType.IsGenericType
                        && ps.[0].ParameterType.GetGenericTypeDefinition() = typedefof<IEnumerable<_>>)
            mk (BNew (Some (MNet (ctor, dst, [])), [this.Retype e (TNet (typedefof<IEnumerable<_>>, [el]))])) dst sp
        | TNet (i, []), TNet (x, []) when i = typeof<int> && x = typeof<Index> ->
            let ctor = typeof<Index>.GetConstructor([| typeof<int>; typeof<bool> |])
            mk (BNew (Some (MNet (ctor, dst, [])), [e; mk (BConst false) tBool sp])) dst sp
        | TNet (r, []), TNet (x, []) when r = typeof<Amethyst.Runtime.Range> && x = typeof<System.Range> ->
            mk (BCall (Some e, MNet (typeof<Amethyst.Runtime.Range>.GetMethod("ToSystemRange"), e.T, []), [], false)) dst sp
        | s, d when (isValueType s || isOpenGeneric s) && not (isValueType d) ->
            mk (BConv (e, CBox)) dst sp
        | _ -> this.Retype e dst

    member this.Coerce (e: BExpr) (dst: ResolvedType) : BExpr =
        if e.T = dst || isError dst || isError e.T then e
        elif dst = TVoid then e
        else
            match this.ConvCost e.T dst with
            | Some _ -> this.ConvNode e dst
            | None ->
                match e.T, dst with
                | TNullable s, _ when (this.ConvCost s dst).IsSome ->
                    this.Error (NullableAccess (displayName e.T, e.Span))
                | _ -> this.Error (TypeMismatch (displayName dst, displayName e.T, e.Span))
                this.Retype e dst

    /// An explicit conversion (`as`): any implicit one, or a checked downcast.
    member this.CastTo (e: BExpr) (dst: ResolvedType) : BExpr =
        match this.ConvCost e.T dst with
        | Some _ -> this.ConvNode e dst
        | None ->
            match e.T, dst with
            | TNet (a, []), TNet (b, []) when numericTypes.Contains a && numericTypes.Contains b ->
                mk (BConv (e, CNumeric)) dst e.Span
            | _ ->
                let src = match e.T with TNullable s when not (isValueType s) -> s | t -> t
                if isValueType dst || isOpenGeneric dst then mk (BConv (this.ConvNode e (if isValueType src then src else tObject), CUnbox)) dst e.Span
                else mk (BConv (e, CCast)) dst e.Span

    // -----------------------------------------------------------------------
    // Overload resolution
    // -----------------------------------------------------------------------

    member this.MatchSlots (c: Cand) (args: ArgSpec list) : Slot list option =
        let positional = ResizeArray(args |> List.filter (fun a -> a.Label.IsNone && not a.IsBlock))
        let keywords = Dictionary<string, ArgSpec>()
        let mutable doubleSplat = None
        for a in args do
            match a.Label with
            | Some "**" -> doubleSplat <- (match a.Arg with PBound h -> Some h | _ -> None)
            | Some l -> keywords.[l] <- a
            | None -> ()
        let mutable block = args |> List.tryFind (fun a -> a.IsBlock)
        let mutable ok = true
        let nparams = c.Params.Length
        let slots =
            c.Params |> List.mapi (fun i p ->
                match p.PKind with
                | Positional ->
                    let isLastFunc = i = nparams - 1 && (match p.PType with TFunc _ -> true | _ -> false)
                    if isLastFunc && block.IsSome && positional.Count = 0 then
                        let b = block.Value
                        block <- None
                        SArg b
                    elif positional.Count > 0 && not positional.[0].IsSplat then
                        let a = positional.[0]
                        positional.RemoveAt 0
                        SArg a
                    elif keywords.ContainsKey p.PName then
                        let a = keywords.[p.PName]
                        keywords.Remove p.PName |> ignore
                        SArg a
                    else
                        match p.PDefault with
                        | NoDefault -> ok <- false; SNull
                        | d -> SDefault d
                | Keyword ->
                    if keywords.ContainsKey p.PName then
                        let a = keywords.[p.PName]
                        keywords.Remove p.PName |> ignore
                        SArg a
                    elif doubleSplat.IsSome then SFromHash (doubleSplat.Value, p.PName, p.PDefault)
                    else
                        match p.PDefault with
                        | NoDefault -> ok <- false; SNull
                        | d -> SDefault d
                | Variadic ->
                    let items = List.ofSeq positional
                    positional.Clear()
                    SVariadic items
                | VariadicKw ->
                    let items = keywords |> Seq.map (fun kv -> kv.Key, kv.Value) |> List.ofSeq
                    keywords.Clear()
                    SKwHash items
                | BlockParam ->
                    match block with
                    | Some b ->
                        block <- None
                        SArg b
                    | None ->
                        if positional.Count > 0 then
                            let a = positional.[0]
                            positional.RemoveAt 0
                            SArg a
                        else SNull)
        if ok && positional.Count = 0 && keywords.Count = 0 && block.IsNone then Some slots else None

    member this.ElemOfVariadic (t: ResolvedType) =
        match t with
        | TArr e -> e
        | TNet (l, [e]) when l = typedefof<List<_>> -> e
        | _ -> TError

    /// Binds a target-typed argument against the parameter type.
    member this.BindLazy (ctx: Ctx) (a: ArgSpec) (pt: ResolvedType) (register: bool) : BExpr =
        match a.Arg with
        | PBound e -> e
        | PLazy e ->
            match e with
            | Lambda (isAsync, ps, ret, body, sp) ->
                let targets = ps |> List.map (fun p -> BindTarget (p.Name, p.TypeAnnot))
                let retT = match ret with Inferred -> None | t -> Some (this.ResolveType ctx t)
                this.BindLambda ctx targets body (Some pt) retT false isAsync register sp
            | _ -> this.Bind ctx e (Some pt)
        | PBlock b -> this.BindLambda ctx b.Params b.Body (Some pt) None true false register b.Span
        | PBlockPass (bp, sp) -> this.BindBlockPass ctx bp (Some pt) register sp
        | POut (name, sp) -> mk BNop pt sp
        | PRef e -> e

    member this.IsLazyArg (a: ArgSpec) =
        match a.Arg with
        | PLazy _ | PBlock _ | PBlockPass _ -> true
        | _ -> false

    /// Tries a candidate; returns (cost, inferred type arguments, slots).
    member this.TryCand (ctx: Ctx) (c: Cand) (recvT: ResolvedType option) (args: ArgSpec list) (typeArgs: ResolvedType list) =
        match this.MatchSlots c args with
        | None -> None
        | Some slots ->
            let vars : ResolvedType option array = Array.create c.NVars None
            if not typeArgs.IsEmpty then
                if typeArgs.Length = c.NVars then typeArgs |> List.iteri (fun i t -> vars.[i] <- Some t)
            let mutable ok = true
            match recvT with
            | Some rt when c.IsExtension -> if not (unify vars c.SelfType rt) then ok <- false
            | _ -> ()
            let pairs = List.zip c.Params slots
            // Arguments bound up front
            for p, s in pairs do
                match s with
                | SArg { Arg = PBound e } -> if not (unify vars p.PType e.T) then ok <- false
                | SArg { Arg = PRef e } -> unify vars p.PType e.T |> ignore
                | SFromHash (h, _, _) -> unify vars p.PType (Binder.HashValueType h.T) |> ignore
                | SVariadic items ->
                    let el = this.ElemOfVariadic p.PType
                    for it in items do
                        match it.Arg with
                        | PBound e when it.IsSplat -> unify vars p.PType e.T |> ignore
                        | PBound e -> unify vars el e.T |> ignore
                        | _ -> ()
                | _ -> ()
            // Lambdas, once their parameter types are known
            let lazyTypes = Dictionary<int, BExpr>()
            for _ in 1 .. 2 do
                pairs |> List.iteri (fun i (p, s) ->
                    match s with
                    | SArg a when this.IsLazyArg a && not (lazyTypes.ContainsKey i) ->
                        let pt = substVars vars p.PType
                        let ready =
                            match pt with
                            | TFunc (ps, _, recv) -> not (List.exists containsVars ps) && not (recv |> Option.exists containsVars)
                            | t -> not (containsVars t)
                        if ready then
                            let e, failed = this.Quietly (fun () -> this.BindLazy ctx a pt false)
                            if failed then ok <- false
                            else
                                lazyTypes.[i] <- e
                                if not (unify vars p.PType e.T) then ok <- false
                    | _ -> ())
            let allLazyDone =
                pairs |> List.mapi (fun i (_, s) -> i, s) |> List.forall (fun (i, s) ->
                    match s with
                    | SArg a when this.IsLazyArg a -> lazyTypes.ContainsKey i
                    | _ -> true)
            if not ok || not allLazyDone || Array.exists Option.isNone vars then None
            else
                let sub = substVars vars
                // Constraints
                let constraintsOk =
                    vars |> Array.mapi (fun i v ->
                        let t = v.Value
                        let kinds = if i < c.VarKinds.Length then c.VarKinds.[i] else []
                        let bounds = if i < c.VarBounds.Length then c.VarBounds.[i] else []
                        (not (List.contains "struct" kinds) || (isValueType t && not (isNullable t)))
                        && (not (List.contains "class" kinds) || isReferenceType t)
                        && (bounds |> List.forall (fun b -> (this.ConvCost t (sub b)).IsSome)))
                    |> Array.forall id
                if not constraintsOk then None
                else
                    let mutable cost = 0
                    let add (o: int option) =
                        match o with
                        | Some x -> cost <- cost + x
                        | None -> ok <- false
                    match recvT with
                    | Some rt when c.IsExtension -> add (this.ConvCost rt (sub c.SelfType))
                    | _ -> ()
                    pairs |> List.iteri (fun i (p, s) ->
                        let pt = sub p.PType
                        match s with
                        | SArg a ->
                            match a.Arg with
                            | PBound e -> add (this.ConvCost e.T pt)
                            | _ when lazyTypes.ContainsKey i -> add (this.ConvCost lazyTypes.[i].T pt)
                            | POut _ -> if not p.IsOut then ok <- false
                            | PRef e -> if not p.IsRef then ok <- false
                            | _ -> ()
                        | SVariadic items ->
                            let el = this.ElemOfVariadic pt
                            for it in items do
                                match it.Arg with
                                | PBound e when it.IsSplat -> add (this.ConvCost e.T pt)
                                | PBound e -> add (this.ConvCost e.T el)
                                | _ -> ()
                            cost <- cost + 1
                        | SDefault _ -> cost <- cost + 1
                        | SFromHash (h, _, _) -> add (this.ConvCost (Binder.HashValueType h.T) pt)
                        | _ -> ())
                    if ok then Some (cost, vars |> Array.map Option.get |> List.ofArray, slots) else None

    /// Builds the argument expressions for the chosen candidate.
    member this.BindArgs (ctx: Ctx) (c: Cand) (vars: ResolvedType list) (slots: Slot list) (sp: SourceSpan) : BExpr list =
        let va = vars |> List.map Some |> Array.ofList
        let sub = substVars va
        List.zip c.Params slots |> List.map (fun (p, s) ->
            let pt = sub p.PType
            match s with
            | SArg a ->
                match a.Arg with
                | POut (name, osp) ->
                    let l = this.DeclareLocal ctx name pt osp
                    mk (BAddrOf (mk (BLocal l) pt osp)) pt osp
                | PRef e -> mk (BAddrOf e) pt e.Span
                | _ -> this.Coerce (this.BindLazy ctx a pt true) pt
            | SVariadic items ->
                match items with
                | [ { Arg = PBound e; IsSplat = true } ] -> this.Coerce e pt
                | _ ->
                    let el = this.ElemOfVariadic pt
                    let parts =
                        items |> List.map (fun it ->
                            match it.Arg with
                            | PBound e when it.IsSplat -> Splat e
                            | _ -> Item (this.Coerce (this.BindLazy ctx it el true) el))
                    match pt with
                    | TArr _ when parts |> List.forall (function Item _ -> true | _ -> false) ->
                        mk (BNewArray (el, parts |> List.map (function Item e -> e | Splat e -> e))) pt sp
                    | TArr _ ->
                        let l = mk (BNewList (el, parts)) (tArray el) sp
                        let toArray = typedefof<List<_>>.GetMethod("ToArray")
                        mk (BCall (Some l, MNet (toArray, tArray el, []), [], false)) pt sp
                    | _ -> mk (BNewList (el, parts)) pt sp
            | SKwHash items ->
                let vt = match pt with TNet (_, [_; v]) -> v | _ -> tObject
                mk (BNewDict (tSymbol, vt, items |> List.map (fun (k, a) ->
                        mk (BSymbol k) tSymbol sp, this.Coerce (this.BindLazy ctx a vt true) vt))) pt sp
            | SDefault d -> this.DefaultArg ctx d pt sp
            | SFromHash (h, key, d) ->
                let ht = h.T
                let keyE = mk (BSymbol key) tSymbol sp
                let getItem = typedefof<Dictionary<_, _>>.GetMethod("get_Item")
                let value = this.Coerce (mk (BCall (Some h, MNet (getItem, ht, []), [keyE], true)) (Binder.HashValueType ht) sp) pt
                match d with
                | NoDefault -> value
                | _ ->
                    let contains = typedefof<Dictionary<_, _>>.GetMethod("ContainsKey")
                    mk (BIf (mk (BCall (Some h, MNet (contains, ht, []), [keyE], true)) tBool sp, value, this.DefaultArg ctx d pt sp)) pt sp
            | SNull -> mk (BConst null) pt sp)

    member this.DefaultArg (ctx: Ctx) (d: DefaultSpec) (pt: ResolvedType) (sp: SourceSpan) : BExpr =
        match d with
        | NetDefault null | NoDefault -> if isValueType pt && not (isNullable pt) then mk BDefault pt sp else mk (BConst null) pt sp
        | NetDefault v ->
            let v = if v.GetType().IsEnum then Convert.ChangeType(v, Enum.GetUnderlyingType(v.GetType())) else v
            mk (BConst v) pt sp
        | UserDefault e -> this.Coerce (this.Bind ctx e (Some pt)) pt

    static member HashValueType (t: ResolvedType) =
        match stripNullable t with
        | TNet (d, [_; v]) when d = typedefof<Dictionary<_, _>> -> v
        | _ -> TError

    /// Picks the best applicable candidate. Returns None when none applies.
    member this.Pick (ctx: Ctx) (cands: Cand list) (recvT: ResolvedType option) (args: ArgSpec list) (typeArgs: ResolvedType list) =
        let results =
            cands |> List.choose (fun c ->
                match this.TryCand ctx c recvT args typeArgs with
                | Some (cost, vars, slots) -> Some (c, cost, vars, slots)
                | None -> None)
        match results with
        | [] -> None
        | _ ->
            let key (c: Cand, cost: int, _, _) =
                let constraints = c.VarKinds |> Array.sumBy List.length
                ((if this.IsPreferred c then 0 else 1), cost, (if c.NVars > 0 then 1 else 0), (if c.IsExtension then 1 else 0), -constraints)
            Some (results |> List.minBy key)

    /// Produces the bound call for a chosen candidate.
    member this.MakeCall (ctx: Ctx) (c: Cand) (vars: ResolvedType list) (slots: Slot list) (recv: BExpr option) (sp: SourceSpan) : BExpr =
        let args = this.BindArgs ctx c vars slots sp
        let va = vars |> List.map Some |> Array.ofList
        let ret =
            let r = substVars va c.Ret
            if c.RetGenericNullable && isReferenceType r && not (isNullable r) then TNullable r else r
        let ret = match ret with TNullable (TNullable x) -> TNullable x | r -> r
        match c.Kind with
        | CField fr ->
            if c.IsStatic then mk (BField (None, fr)) ret sp
            else
                match recv with
                | Some r when isValueType r.T -> mk (BStructField (r, fr)) ret sp
                | _ -> mk (BField (recv, fr)) ret sp
        | CMethod (MUser (ms, da, _)) when ms.IsStructuralTemplate ->
            // Untyped parameters: specialise the method for these argument types
            let argTypes =
                List.zip ms.Params args |> List.map (fun (p, a) ->
                    if isError p.Type then (match a.T with TNil -> tObject | t -> t) else p.Type)
            let spec =
                match ms.Specializations |> Seq.tryFind (fun (ts, _) -> ts = argTypes) with
                | Some (_, s) -> s
                | None ->
                    let s = MethodSym(ms.Name, ms.Owner)
                    s.Decl <- ms.Decl
                    s.Span <- ms.Span
                    s.Visibility <- ms.Visibility
                    s.IsStatic <- ms.IsStatic
                    s.IsAsync <- ms.IsAsync
                    s.Attributes <- ms.Attributes
                    s.TypeEnv <- ms.TypeEnv
                    s.GenericParams <- ms.GenericParams
                    s.ExtensionOf <- ms.ExtensionOf
                    s.Params <- List.map2 (fun (p: ParamSym) t -> { p with Type = t }) ms.Params argTypes
                    s.ReturnInferred <- ms.ReturnInferred
                    s.ReturnType <- ms.ReturnType
                    s.ILName <- ms.ILName + "$" + string (ms.Specializations.Count + 1)
                    ms.Specializations.Add((argTypes, s))
                    ms.Owner.Methods.Add s
                    s
            let c2 = this.CandOfUser spec da
            let args = List.map2 (fun (a: BExpr) t -> this.Coerce a t) args (c2.Params |> List.map (fun p -> p.PType))
            let ret = c2.Ret
            let mref = MUser (spec, da, vars)
            let call =
                if c.IsStatic then mk (BCall (None, mref, args, false)) ret sp
                else mk (BCall (recv, mref, args, false)) ret sp
            match ret with
            | TNil -> mk (BSeq [ { call with T = TVoid }; mk (BConst null) TNil sp ]) TNil sp
            | _ -> call
        | CMethod mref ->
            let mref =
                match mref with
                | MUser (ms, da, _) when da |> List.exists containsVars ->
                    // type arguments of the class inferred from constructor arguments
                    MUser (ms, da |> List.map (substVars va), [])
                | MUser (ms, da, _) -> MUser (ms, da, vars)
                | MNet (m, dt, _) -> MNet (m, dt, vars)
            let isCtor = match mref with MUser (ms, _, _) -> ms.IsCtor | MNet (m, _, _) -> m.IsConstructor
            if isCtor then mk (BNew (Some mref, args)) ret sp
            else
                let call =
                    if c.IsExtension then
                        let self = recv |> Option.map (fun r -> this.Coerce r (substVars va c.SelfType))
                        mk (BCall (None, mref, Option.toList self @ args, false)) ret sp
                    elif c.IsStatic then mk (BCall (None, mref, args, false)) ret sp
                    else mk (BCall (recv, mref, args, c.Virtual)) ret sp
                match ret with
                | TNil -> mk (BSeq [ { call with T = TVoid }; mk (BConst null) TNil sp ]) TNil sp
                | _ -> call
        | _ -> mk BNop TError sp

    /// Resolves and binds a call among candidate tiers; reports an error when nothing applies.
    member this.CallTiers (ctx: Ctx) (tiers: Cand list list) (recv: BExpr option) (args: ArgSpec list) (typeArgs: ResolvedType list)
                          (name: string) (recvDesc: string) (sp: SourceSpan) : BExpr =
        let recvT = recv |> Option.map (fun r -> r.T)
        let tiers = tiers |> List.filter (fun t -> not t.IsEmpty)
        let rec go (ts: Cand list list) =
            match ts with
            | [] -> None
            | t :: rest ->
                match this.Pick ctx t recvT args typeArgs with
                | Some r -> Some r
                | None -> go rest
        match go tiers with
        | Some (c, _, vars, slots) -> this.MakeCall ctx c vars slots recv sp
        | None ->
            let all = List.concat tiers
            match all with
            | [] ->
                this.Error (MethodNotFound (recvDesc, name, sp))
                this.BindArgsForErrors ctx args
                mk BNop TError sp
            | [c] when (this.MatchSlots c args).IsSome ->
                // Report the specific mismatch
                let slots = (this.MatchSlots c args).Value
                let vars = Array.create c.NVars (Some TError) |> Array.map Option.get |> List.ofArray
                let vars =
                    if c.NVars = 0 then []
                    else
                        let va : ResolvedType option array = Array.create c.NVars None
                        if typeArgs.Length = c.NVars then typeArgs |> List.iteri (fun i t -> va.[i] <- Some t)
                        match recvT with
                        | Some rt when c.IsExtension -> unify va c.SelfType rt |> ignore
                        | _ -> ()
                        List.zip c.Params slots |> List.iter (fun (p, s) ->
                            match s with
                            | SArg { Arg = PBound e } -> unify va p.PType e.T |> ignore
                            | _ -> ())
                        va |> Array.map (fun v -> defaultArg v TError) |> List.ofArray
                let before = this.ErrorCount
                let r = this.MakeCall ctx c vars slots recv sp
                if this.ErrorCount = before then
                    // nothing specific to report: say what failed
                    this.Err sp ("Cannot call '" + name + "' on '" + recvDesc + "' with these arguments")
                    mk BNop TError sp
                else r
            | _ ->
                let argDesc =
                    args |> List.map (fun a ->
                        match a.Arg with
                        | PBound e -> displayName e.T
                        | PBlock _ | PBlockPass _ -> "&block"
                        | _ -> "_")
                    |> String.concat ", "
                this.Err sp ("No overload of '" + name + "' on '" + recvDesc + "' takes (" + argDesc + ")")
                mk BNop TError sp

    member this.BindArgsForErrors (ctx: Ctx) (args: ArgSpec list) =
        for a in args do
            match a.Arg with
            | PLazy e -> this.Quietly (fun () -> this.Bind ctx e None) |> ignore
            | _ -> ()

    // -----------------------------------------------------------------------
    // Locals, self and scopes
    // -----------------------------------------------------------------------

    member this.RootScope (ctx: Ctx) =
        let mutable s = ctx.Scope
        while not s.IsFuncRoot do s <- s.Parent
        s

    member this.DeclareLocal (ctx: Ctx) (name: string) (t: ResolvedType) (sp: SourceSpan) : LocalSym =
        let l = LocalSym(name, t, ctx.Func)
        ctx.Func.Locals.Add l
        (this.RootScope ctx).Vars.[name] <- l
        l

    member this.Temp (ctx: Ctx) (t: ResolvedType) : LocalSym =
        let l = LocalSym("$tmp", t, ctx.Func)
        ctx.Func.Locals.Add l
        l

    member this.FindLocal (ctx: Ctx) (name: string) : LocalSym option =
        let mutable s = ctx.Scope
        let mutable result = None
        while result.IsNone && not (isNull s) do
            // child scopes hold only `var` declarations
            match s.Vars.TryGetValue name with
            | true, l -> result <- Some l
            | _ -> ()
            s <- s.Parent
        result

    member this.NarrowedType (ctx: Ctx) (l: LocalSym) =
        let mutable s = ctx.Scope
        let mutable t = None
        while t.IsNone && not (isNull s) do
            match s.Narrowed.TryGetValue l with
            | true, nt -> t <- Some nt
            | _ -> ()
            s <- s.Parent
        defaultArg t l.Type

    member this.UseLocal (ctx: Ctx) (l: LocalSym) (sp: SourceSpan) : BExpr =
        if not (obj.ReferenceEquals(l.Owner, ctx.Func)) then l.IsCaptured <- true
        let raw = mk (BLocal l) l.Type sp
        let nt = this.NarrowedType ctx l
        if nt = l.Type then raw
        else
            match l.Type, nt with
            | TNullable inner, t when inner = t ->
                if isValueType inner then mk (BConv (raw, CUnwrapNullable)) nt sp else this.Retype raw nt
            | _ -> this.CastTo raw nt

    member this.Narrow (scope: Scope) (facts: (LocalSym * ResolvedType) list) =
        for l, t in facts do scope.Narrowed.[l] <- t

    member this.MethodFunc (ctx: Ctx) =
        let mutable f = ctx.Func
        while not (isNull f) && f.IsLambda do f <- f.Parent
        f

    member this.SelfExpr (ctx: Ctx) (sp: SourceSpan) : BExpr =
        let mf = this.MethodFunc ctx
        if isNull mf || isNull mf.Self then
            this.Err sp "'self' is not available in a class method or top-level method"
            mk BNop TError sp
        else
            if not (obj.ReferenceEquals(mf, ctx.Func)) then mf.Self.IsCaptured <- true
            mk (BLocal mf.Self) ctx.SelfType sp

    member this.HasSelf (ctx: Ctx) =
        let mf = this.MethodFunc ctx
        not (isNull mf) && not (isNull mf.Self)

    member this.ChildCtx (ctx: Ctx) =
        { ctx with Scope = Scope(ctx.Scope, ctx.Func, false) }

    // -----------------------------------------------------------------------
    // Statements and conditions
    // -----------------------------------------------------------------------

    static member IsJump (e: Expr) =
        match e with
        | Return _ | Break _ | Next _ | Raise _ | Retry _ -> true
        | _ -> false

    member this.BindStmts (ctx: Ctx) (exprs: Expr list) (expected: ResolvedType option) (sp: SourceSpan) : BExpr =
        let isVoid = expected = Some TVoid
        match exprs with
        | [] -> if isVoid then nop sp else mk (BConst null) TNil sp
        | _ ->
            let n = exprs.Length
            let items =
                exprs |> List.mapi (fun i e ->
                    let last = i = n - 1
                    let b = this.Bind ctx e (if last then expected else Some TVoid)
                    // A guard (`return x if x.nil?`) narrows what follows
                    match e with
                    | PostfixIf (j, c, _) when Binder.IsJump j -> this.Narrow ctx.Scope (snd (this.CondFacts ctx c))
                    | PostfixUnless (j, c, _) when Binder.IsJump j -> this.Narrow ctx.Scope (fst (this.CondFacts ctx c))
                    | If (c, [j], [], None, _) when Binder.IsJump j -> this.Narrow ctx.Scope (snd (this.CondFacts ctx c))
                    | Unless (c, [j], None, _) when Binder.IsJump j -> this.Narrow ctx.Scope (fst (this.CondFacts ctx c))
                    | _ -> ()
                    b)
            let lastT = (List.last items).T
            let t = if isVoid then TVoid else lastT
            match items with
            | [single] when not isVoid -> single
            | _ -> mk (BSeq items) t sp

    /// Narrowing facts of a condition: (when true, when false).
    member this.CondFacts (ctx: Ctx) (cond: Expr) : (LocalSym * ResolvedType) list * (LocalSym * ResolvedType) list =
        let localOf (e: Expr) =
            match e with
            | LocalRef (n, _) ->
                match this.FindLocal ctx n with
                | Some l -> Some l
                | None -> None
            | _ -> None
        let nonNil (e: Expr) =
            match localOf e with
            | Some l ->
                match this.NarrowedType ctx l with
                | TNullable inner -> [l, inner]
                | _ -> []
            | None -> []
        match cond with
        | LocalRef _ -> nonNil cond, []
        | BinaryOp ("!=", x, NilLiteral _, _) | BinaryOp ("!=", NilLiteral _, x, _) -> nonNil x, []
        | BinaryOp ("==", x, NilLiteral _, _) | BinaryOp ("==", NilLiteral _, x, _) -> [], nonNil x
        | Call (Some x, "nil?", _, [], None, _) -> [], nonNil x
        | Call (Some x, ("is_a?" | "kind_of?"), _, [PosArg t], None, _) ->
            match localOf x, this.TryTypeExpr ctx t with
            | Some l, Some ty -> [l, ty], []
            | _ -> [], []
        | UnaryOp (("!" | "not"), x, _) -> let a, b = this.CondFacts ctx x in b, a
        | BinaryOp (("&&" | "and"), a, b, _) -> fst (this.CondFacts ctx a) @ fst (this.CondFacts ctx b), []
        | BinaryOp (("||" | "or"), a, b, _) -> [], snd (this.CondFacts ctx a) @ snd (this.CondFacts ctx b)
        | _ -> [], []

    member this.BindCond (ctx: Ctx) (cond: Expr) : BExpr =
        let b = this.Bind ctx cond None
        this.CondOf b

    member this.CondOf (b: BExpr) : BExpr =
        match b.T with
        | t when t = tBool -> b
        | TError | TNever -> b
        | TNullable t when t = tBool ->
            // only nil and false are falsy
            let m = typedefof<Nullable<_>>.GetMethod("GetValueOrDefault", [||])
            mk (BCall (Some b, MNet (m, TNet (typedefof<Nullable<_>>, [tBool]), []), [], false)) tBool b.Span
        | TNullable _ | TNil -> mk (BIsNull (b, false)) tBool b.Span
        | t when not nullSafety && isReferenceType t -> mk (BIsNull (b, false)) tBool b.Span
        | t ->
            this.Error (NotBoolCondition (displayName t, b.Span))
            b

    /// The type two branches meet at.
    member this.Join (a: ResolvedType) (b: ResolvedType) : ResolvedType =
        if a = b then a
        else
        match a, b with
        | TError, _ | _, TError -> TError
        | TNever, x | x, TNever -> x
        | TVoid, _ | _, TVoid -> TVoid
        | TNil, TNullable x | TNullable x, TNil -> TNullable x
        | TNil, x | x, TNil -> TNullable x
        | TNullable x, y | y, TNullable x ->
            match this.Join x y with
            | TNullable j -> TNullable j
            | j -> TNullable j
        | _ ->
            match promote a b with
            | Some p when isNumeric a && isNumeric b -> p
            | _ ->
                if (this.ConvCost a b).IsSome && b <> tObject then b
                elif (this.ConvCost b a).IsSome && a <> tObject then a
                else
                    match allSupertypes a |> List.tryFind (fun s -> (this.ConvCost b s).IsSome) with
                    | Some s -> s
                    | None -> tObject

    member this.BindIf (ctx: Ctx) (cond: Expr) (thenB: Expr list) (elseB: (unit -> Ctx -> ResolvedType option -> BExpr) option)
                       (negate: bool) (expected: ResolvedType option) (sp: SourceSpan) : BExpr =
        let c = this.BindCond ctx cond
        let c = if negate then mk (BNot c) tBool c.Span else c
        let tFacts, fFacts = this.CondFacts ctx cond
        let tFacts, fFacts = if negate then fFacts, tFacts else tFacts, fFacts
        let tctx = this.ChildCtx ctx
        this.Narrow tctx.Scope tFacts
        let fctx = this.ChildCtx ctx
        this.Narrow fctx.Scope fFacts
        let isVoid = expected = Some TVoid
        let hint = match expected with Some TVoid -> None | e -> e
        let thenE = this.BindStmts tctx thenB (if isVoid then Some TVoid else hint) sp
        let elseE =
            match elseB with
            | Some f -> f () fctx (if isVoid then Some TVoid else hint)
            | None -> if isVoid then nop sp else mk (BConst null) TNil sp
        // Facts true in both branches' exits: when one branch always jumps, the other's facts hold after
        if thenE.T = TNever then this.Narrow ctx.Scope fFacts
        if elseE.T = TNever && elseB.IsSome then this.Narrow ctx.Scope tFacts
        if isVoid then mk (BIf (c, thenE, elseE)) TVoid sp
        else
            let t =
                match hint with
                | Some h when not (isError h) -> h
                | _ -> this.Join thenE.T elseE.T
            let t = if t = TNil && thenE.T = TNil && elseE.T = TNil then TNil else t
            mk (BIf (c, this.Coerce thenE t, this.Coerce elseE t)) t sp

    member this.WithLoop (ctx: Ctx) =
        let li = { Id = this.NewId () }
        li, { (this.ChildCtx ctx) with Loop = Some li }

    member this.BindReturnValue (ctx: Ctx) (value: Expr option) (sp: SourceSpan) : BExpr option =
        let mf = this.MethodFunc ctx
        let target = if ctx.Func.IsLambda && (match ctx.Func.Kind with FLambda li -> not li.IsBlock | _ -> false) then ctx.Func else mf
        let rt = target.ReturnType
        match value with
        | None -> None
        | Some v ->
            let b = this.Bind ctx v (match rt with TVoid | TNil | TError -> None | t -> Some t)
            match rt with
            | TVoid | TNil -> Some b
            | TError ->
                target.ReturnType <- b.T
                Some b
            | t -> Some (this.Coerce b t)

    member this.WrapAsync (ms: MethodSym) (v: BExpr option) (sp: SourceSpan) : BExpr =
        this.WrapAsyncAs ms.ReturnType v sp

    /// Wraps a result in a completed task of type `retT` (Task or Task[T]).
    member this.WrapAsyncAs (retT: ResolvedType) (v: BExpr option) (sp: SourceSpan) : BExpr =
        match retT with
        | TNet (task, [t]) when task = typedefof<Threading.Tasks.Task<_>> ->
            let fromResult = typeof<Threading.Tasks.Task>.GetMethod("FromResult")
            let v = match v with Some v -> this.Coerce v t | None -> mk BDefault t sp
            mk (BCall (None, MNet (fromResult, net typeof<Threading.Tasks.Task>, [t]), [v], false)) retT sp
        | _ ->
            let completed = typeof<Threading.Tasks.Task>.GetProperty("CompletedTask").GetGetMethod()
            let call = mk (BCall (None, MNet (completed, net typeof<Threading.Tasks.Task>, []), [], false)) retT sp
            match v with
            | Some v -> mk (BSeq [v; call]) retT sp
            | None -> call

    member this.BindJump (ctx: Ctx) (e: Expr) : BExpr =
        match e with
        | Return (value, sp) ->
            let inBlock = match ctx.Func.Kind with FLambda li -> li.IsBlock | _ -> false
            let v = this.BindReturnValue ctx value sp
            let mf = this.MethodFunc ctx
            let v =
                match mf.Kind with
                | FMethod ms when ms.IsAsync && (inBlock || not ctx.Func.IsLambda) -> Some (this.WrapAsync ms v sp)
                | _ -> v
            if inBlock then
                if mf.NonLocalReturnId = 0 then mf.NonLocalReturnId <- this.NewId ()
                mk (BNonLocalReturn (mf.NonLocalReturnId, v |> Option.map (fun v -> this.ConvNode v tObject))) TNever sp
            else mk (BReturn v) TNever sp
        | Next (value, sp) ->
            match ctx.Loop with
            | Some li -> mk (BContinue li) TNever sp
            | None ->
                if ctx.Func.IsLambda then
                    let rt = ctx.Func.ReturnType
                    let v =
                        match value with
                        | Some v ->
                            let b = this.Bind ctx v (match rt with TVoid | TError -> None | t -> Some t)
                            match rt with
                            | TVoid -> Some b
                            | TError -> ctx.Func.ReturnType <- b.T; Some b
                            | t -> Some (this.Coerce b t)
                        | None -> if rt = TVoid || rt = TError then None else Some (mk BDefault rt sp)
                    mk (BReturn v) TNever sp
                else
                    this.Err sp "'next' outside a loop or block"
                    mk BNop TNever sp
        | Break (value, sp) ->
            match ctx.Loop with
            | Some li -> mk (BBreak li) TNever sp
            | None ->
                match ctx.BreakTarget with
                | Some (id, flag) ->
                    flag.Value <- true
                    let v = value |> Option.map (fun v -> this.ConvNode (this.Bind ctx v None) tObject)
                    mk (BNonLocalBreak (id, v)) TNever sp
                | None ->
                    this.Err sp "'break' outside a loop or block"
                    mk BNop TNever sp
        | Retry sp -> mk BRetry TNever sp
        | _ -> mk BNop TNever (exprSpan e)

    // -----------------------------------------------------------------------
    // Expressions
    // -----------------------------------------------------------------------

    member this.IntConst (v: int64) (hint: ResolvedType option) (sp: SourceSpan) : BExpr =
        match hint |> Option.map stripNullable with
        | Some (TNet (t, [])) when numericTypes.Contains t && t <> typeof<char> ->
            let value : obj =
                if t = typeof<int64> then box v
                elif t = typeof<double> then box (float v)
                elif t = typeof<single> then box (float32 v)
                elif t = typeof<decimal> then box (decimal v)
                elif t = typeof<byte> then box (byte v)
                elif t = typeof<sbyte> then box (sbyte v)
                elif t = typeof<int16> then box (int16 v)
                elif t = typeof<uint16> then box (uint16 v)
                elif t = typeof<uint32> then box (uint32 v)
                elif t = typeof<uint64> then box (uint64 v)
                else box (int v)
            mk (BConst value) (net t) sp
        | _ ->
            if v >= int64 Int32.MinValue && v <= int64 Int32.MaxValue then mk (BConst (box (int v))) tInt sp
            else mk (BConst (box v)) tLong sp

    member this.SuffixedConst (value: string) (suffix: string) (sp: SourceSpan) : BExpr =
        let v = value.Replace("_", "")
        let inv = Globalization.CultureInfo.InvariantCulture
        try
            match suffix.ToLowerInvariant() with
            | "u" -> mk (BConst (box (UInt32.Parse(v, inv)))) tUInt sp
            | "l" -> mk (BConst (box (Int64.Parse(v, inv)))) tLong sp
            | "ul" | "lu" -> mk (BConst (box (UInt64.Parse(v, inv)))) tULong sp
            | "f" -> mk (BConst (box (Single.Parse(v, inv)))) tSingle sp
            | "d" -> mk (BConst (box (Double.Parse(v, inv)))) tFloat sp
            | "m" -> mk (BConst (box (Decimal.Parse(v, Globalization.NumberStyles.Float, inv)))) tDecimal sp
            | _ -> this.Err sp ("Unknown numeric suffix '" + suffix + "'"); mk BNop TError sp
        with _ ->
            this.Err sp ("Invalid numeric literal '" + value + suffix + "'")
            mk BNop TError sp

    /// Converts a value to a string for interpolation.
    member this.ToStringExpr (ctx: Ctx) (b: BExpr) : BExpr =
        match b.T with
        | t when t = tString -> b
        | TError -> b
        | _ ->
            let tos = typeof<Amethyst.Kernel>.GetMethod("ToS")
            mk (BCall (None, MNet (tos, net typeof<Amethyst.Kernel>, []), [this.ConvNode b tObject], false)) tString b.Span

    member this.Concat (parts: BExpr list) (sp: SourceSpan) : BExpr =
        match parts with
        | [] -> mk (BConst (box "")) tString sp
        | [p] -> p
        | _ when parts.Length <= 4 ->
            let m = typeof<string>.GetMethod("Concat", Array.create parts.Length typeof<string>)
            mk (BCall (None, MNet (m, tString, []), parts, false)) tString sp
        | _ ->
            let m = typeof<string>.GetMethod("Concat", [| typeof<string[]> |])
            mk (BCall (None, MNet (m, tString, []), [mk (BNewArray (tString, parts)) (TArr tString) sp], false)) tString sp

    member this.BindString (ctx: Ctx) (parts: StringPart list) (sp: SourceSpan) : BExpr =
        let bound =
            parts |> List.choose (fun p ->
                match p with
                | TextPart "" -> None
                | TextPart t -> Some (mk (BConst (box t)) tString sp)
                | InterpPart exprs ->
                    let b = this.BindStmts (this.ChildCtx ctx) exprs None sp
                    Some (this.ToStringExpr ctx b))
        match bound with
        | [] -> mk (BConst (box "")) tString sp
        | _ -> this.Concat bound sp

    member this.ElemHint (hint: ResolvedType option) =
        match hint |> Option.map stripNullable with
        | Some t ->
            match t with
            | TNet (d, [e]) when d = typedefof<List<_>> -> Some e
            | _ -> elementType t
        | None -> None

    member this.BindArray (ctx: Ctx) (elemT: ResolvedType option) (items: Expr list) (hint: ResolvedType option) (sp: SourceSpan) : BExpr =
        let elemT = match elemT with Some t -> Some t | None -> this.ElemHint hint
        let bound = items |> List.map (fun i -> this.Bind ctx i elemT)
        let et =
            match elemT with
            | Some t -> t
            | None ->
                match bound with
                | [] ->
                    this.Err sp "Cannot infer the element type of an empty array; write `[] of T`"
                    TError
                | b :: rest -> rest |> List.fold (fun acc x -> this.Join acc x.T) b.T
        mk (BNewList (et, bound |> List.map (fun b -> Item (this.Coerce b et)))) (tArray et) sp

    member this.BindHash (ctx: Ctx) (kv: (ResolvedType * ResolvedType) option) (entries: (Expr * Expr) list) (hint: ResolvedType option) (sp: SourceSpan) : BExpr =
        let kv =
            match kv with
            | Some x -> Some x
            | None ->
                match hint |> Option.map stripNullable with
                | Some (TNet (d, [k; v])) when d = typedefof<Dictionary<_, _>> -> Some (k, v)
                | _ -> None
        let bound = entries |> List.map (fun (k, v) -> this.Bind ctx k (Option.map fst kv), this.Bind ctx v (Option.map snd kv))
        let kt, vt =
            match kv with
            | Some x -> x
            | None ->
                match bound with
                | [] ->
                    this.Err sp "Cannot infer the types of an empty hash; write `{} of K => V`"
                    TError, TError
                | (k, v) :: rest ->
                    rest |> List.fold (fun (ka, va) (k2, v2) -> this.Join ka k2.T, this.Join va v2.T) (k.T, v.T)
        mk (BNewDict (kt, vt, bound |> List.map (fun (k, v) -> this.Coerce k kt, this.Coerce v vt))) (tHash kt vt) sp

    member this.NewTuple (items: BExpr list) (sp: SourceSpan) : BExpr =
        let t = tTuple (items |> List.map (fun i -> i.T))
        let def = match t with TNet (d, _) -> d | _ -> null
        let ctor = def.GetConstructors() |> Array.find (fun c -> c.GetParameters().Length = items.Length)
        mk (BNew (Some (MNet (ctor, t, [])), items)) t sp

    member this.BindRange (ctx: Ctx) (lo: Expr) (hi: Expr) (excl: bool) (sp: SourceSpan) : BExpr =
        let isHat = function UnaryOp ("^", _, _) -> true | _ -> false
        if isHat lo || isHat hi then
            let idx (e: Expr) = this.Coerce (this.Bind ctx e (Some (net typeof<Index>))) (net typeof<Index>)
            let l, h = idx lo, idx hi
            // With `^` the range is a System.Range: the end is exclusive either way (`1..^1` drops the last)
            ignore excl
            let ctor = typeof<System.Range>.GetConstructor([| typeof<Index>; typeof<Index> |])
            mk (BNew (Some (MNet (ctor, net typeof<System.Range>, [])), [l; h])) (net typeof<System.Range>) sp
        else
            let l = this.Coerce (this.Bind ctx lo (Some tInt)) tInt
            let h = this.Coerce (this.Bind ctx hi (Some tInt)) tInt
            let ctor = typeof<Amethyst.Runtime.Range>.GetConstructor([| typeof<int>; typeof<int>; typeof<bool> |])
            mk (BNew (Some (MNet (ctor, tRange, [])), [l; h; mk (BConst (box excl)) tBool sp])) tRange sp

    /// A type named by an expression (`Circle`, `Stack[String]`, `System::Text::StringBuilder`).
    member this.TryTypeExpr (ctx: Ctx) (e: Expr) : ResolvedType option =
        let quiet (f: unit -> ResolvedType) =
            match this.Quietly f with
            | t, false when not (isError t) -> Some t
            | _ -> None
        match e with
        | LocalRef (n, _) when isConstName n && (this.FindLocal ctx n).IsNone && (this.FindConstField ctx n).IsNone ->
            quiet (fun () -> this.ResolveType ctx (Named (n, [])))
        | Call (None, n, targs, [], None, _) when isConstName n ->
            quiet (fun () -> this.ResolveType ctx (Named (n, targs)))
        | ScopedRef (path, targs, _) ->
            let rargs = targs |> List.map (this.ResolveType ctx)
            match path with
            | [n] -> quiet (fun () -> this.ResolveType ctx (Named (n, targs)))
            | _ -> this.ResolvePath ctx.Namespace path rargs
        | _ -> None

    member this.FieldIn (t: ResolvedType) (name: string) (isStatic: bool) : (FieldSym * ResolvedType list) option =
        match t with
        | TUser (u, args) ->
            match u.Fields |> Seq.tryFind (fun f -> f.Name = name && f.IsStatic = isStatic) with
            | Some f -> Some (f, args)
            | None ->
                match u.BaseType with
                | Some b -> this.FieldIn (userSubst u args b) name isStatic
                | None -> None
        | _ -> None

    member this.StaticInitFor (u: UserType) : MethodSym =
        match staticInits.TryGetValue u with
        | true, m -> m
        | _ ->
            let m = MethodSym(".cctor", u)
            m.ILName <- ".cctor"
            m.IsStatic <- true
            m.ReturnType <- TVoid
            m.BindState <- 2
            let fi = FuncInfo(FMethod m, null)
            m.Body <- box { Func = fi; Body = mk (BSeq []) TVoid u.Span }
            staticInits.[u] <- m
            m

    /// Binds a static field's initializer (into the type's static constructor) the first time it is needed.
    member this.EnsureStaticField (f: FieldSym) =
        match fieldState.TryGetValue f with
        | true, _ -> ()
        | _ ->
            fieldState.[f] <- 1
            match f.Initializer with
            | Some init ->
                let u = f.Owner
                let cctor = this.StaticInitFor u
                let bf = cctor.Body :?> BoundFunc
                let ctx = { Func = bf.Func; Method = cctor; Type = u; TypeEnv = this.TypeEnvOf u
                            Scope = Scope(null, bf.Func, true); Loop = None; BreakTarget = None; Receivers = []
                            IsStatic = true; Namespace = u.Namespace; SelfType = this.SelfTypeOf u; PendingBreak = None }
                let v = this.Bind ctx init (if isError f.Type then None else Some f.Type)
                if isError f.Type then f.Type <- v.T
                let set = mk (BSetField (None, FUser (f, []), this.Coerce v f.Type)) TVoid v.Span
                // binding the initializer may have added the fields it reads: take the body as it is now
                let bf = cctor.Body :?> BoundFunc
                let items = match bf.Body.K with BSeq xs -> xs | _ -> []
                cctor.Body <- box { bf with Body = mk (BSeq (items @ [set])) TVoid bf.Body.Span }
            | None -> ()
            fieldState.[f] <- 2

    member this.FindConstField (ctx: Ctx) (name: string) : FieldSym option =
        let inType =
            if isNull ctx.Type then None
            else
                let rec walk (u: UserType) =
                    match u.Fields |> Seq.tryFind (fun f -> f.Name = name && f.IsStatic) with
                    | Some f -> Some f
                    | None ->
                        match u.BaseType with
                        | Some (TUser (b, _)) -> walk b
                        | _ -> None
                walk ctx.Type
        match inType with
        | Some f -> Some f
        | None ->
            let nss =
                [ let parts = if ctx.Namespace = "" then [||] else ctx.Namespace.Split('.')
                  for i in parts.Length .. -1 .. 0 do yield String.Join(".", parts, 0, i) ]
            nss |> List.tryPick (fun ns ->
                match modules.TryGetValue ns with
                | true, m -> m.Fields |> Seq.tryFind (fun f -> f.Name = name && f.IsStatic)
                | _ -> None)

    member this.ReadField (ctx: Ctx) (recv: BExpr option) (f: FieldSym) (args: ResolvedType list) (sp: SourceSpan) : BExpr =
        if f.IsStatic then this.EnsureStaticField f
        elif isError f.Type then
            // The type comes from an assignment in a constructor
            for m in List.ofSeq f.Owner.Methods do
                if m.IsCtor then this.BindMethod m
        let t = userSubst f.Owner args f.Type
        mk (BField ((if f.IsStatic then None else recv), FUser (f, args))) t sp

    member this.BindLocalRef (ctx: Ctx) (name: string) (hint: ResolvedType option) (sp: SourceSpan) : BExpr =
        match this.FindLocal ctx name with
        | Some l -> this.UseLocal ctx l sp
        | None ->
            if isConstName name then
                match this.FindConstField ctx name with
                | Some f -> this.ReadField ctx None f [] sp
                | None ->
                    match this.TryTypeExpr ctx (LocalRef (name, sp)) with
                    | Some t ->
                        this.Err sp ("Type '" + displayName t + "' used as a value")
                        mk BNop TError sp
                    | None ->
                        this.Error (UndefinedVariable (name, sp))
                        mk BNop TError sp
            else
                this.BindCall ctx None name [] [] None sp hint (Some (fun () ->
                    this.Error (UndefinedVariable (name, sp))
                    mk BNop TError sp))

    member this.BindIvar (ctx: Ctx) (name: string) (sp: SourceSpan) : BExpr =
        let hasSelf = this.HasSelf ctx
        let selfT = if hasSelf then ctx.SelfType else TUser (ctx.Type, [])
        match this.FieldIn (if isNull ctx.Type then TError else TUser (ctx.Type, ctx.Type.GenericParams |> List.map TParam)) name (not hasSelf) with
        | Some (f, args) ->
            let recv = if f.IsStatic then None else Some (this.SelfExpr ctx sp)
            this.ReadField ctx recv f args sp
        | None ->
            ignore selfT
            this.Error (UndefinedVariable ("@" + name, sp))
            mk BNop TError sp

    member this.AssignIvar (ctx: Ctx) (name: string) (value: Expr) (sp: SourceSpan) : BExpr =
        let hasSelf = this.HasSelf ctx
        let selfT = if isNull ctx.Type then TError else TUser (ctx.Type, ctx.Type.GenericParams |> List.map TParam)
        match this.FieldIn selfT name (not hasSelf) with
        | Some (f, args) ->
            let ft = userSubst f.Owner args f.Type
            let v = this.Bind ctx value (if isError ft then None else Some ft)
            if isError f.Type then f.Type <- v.T
            let ft = userSubst f.Owner args f.Type
            let recv = if f.IsStatic then None else Some (this.SelfExpr ctx sp)
            mk (BSetField (recv, FUser (f, args), this.Coerce v ft)) ft sp
        | None ->
            if isNull ctx.Type then
                this.Err sp "Instance variables need a class"
                mk BNop TError sp
            else
                let v = this.Bind ctx value None
                let t = match v.T with TNil -> TNullable tObject | t -> t
                let f = this.DeclareField ctx.Type name t (not hasSelf)
                let args = ctx.Type.GenericParams |> List.map TParam
                let recv = if f.IsStatic then None else Some (this.SelfExpr ctx sp)
                mk (BSetField (recv, FUser (f, args), this.Coerce v t)) t sp

    member this.BindAssign (ctx: Ctx) (target: AssignTarget) (value: Expr) (sp: SourceSpan) : BExpr =
        match target with
        | LocalTarget n ->
            match this.FindLocal ctx n with
            | Some l ->
                let v = this.Bind ctx value (Some l.Type)
                if not (obj.ReferenceEquals(l.Owner, ctx.Func)) then l.IsCaptured <- true
                ctx.Scope.Narrowed.[l] <- l.Type
                mk (BSetLocal (l, this.Coerce v l.Type)) l.Type sp
            | None ->
                let v = this.Bind ctx value None
                let t =
                    match v.T with
                    | TNil ->
                        this.Err sp ("Cannot infer the type of '" + n + "' from nil; declare it as `" + n + ": T? = nil`")
                        TError
                    | TVoid ->
                        this.Err sp ("'" + n + "' is assigned a value of type Void")
                        TError
                    | TNever -> TError
                    | t -> t
                let l = this.DeclareLocal ctx n t sp
                mk (BSetLocal (l, this.Coerce v t)) t sp
        | InstanceVarTarget n -> this.AssignIvar ctx (n.TrimStart('@')) value sp
        | PropertyTarget (r, n) ->
            this.BindCall ctx (Some r) (n + "=") [] [PosArg value] None sp None None
        | IndexTarget (r, i) ->
            this.BindCall ctx (Some r) "[]=" [] [PosArg i; PosArg value] None sp None None

    member this.TargetExpr (target: AssignTarget) (sp: SourceSpan) : Expr =
        match target with
        | LocalTarget n -> LocalRef (n, sp)
        | InstanceVarTarget n -> InstanceVar (n, sp)
        | PropertyTarget (r, n) -> Call (Some r, n, [], [], None, sp)
        | IndexTarget (r, i) -> Index (r, i, sp)

    // --- Destructuring ---

    member this.AssignTo (ctx: Ctx) (target: DestructureTarget) (value: BExpr) (fresh: bool) : BExpr =
        let sp = value.Span
        match target with
        | Discard -> mk (BSeq [value]) TVoid sp
        | SplatTarget inner -> this.AssignTo ctx inner value fresh
        | TupleTarget items -> this.Destructure ctx items value fresh
        | BindTarget (n, annot) ->
            let declared = match annot with Inferred -> None | a -> Some (this.ResolveType ctx a)
            let existing = if fresh || declared.IsSome then None else this.FindLocal ctx n
            match existing with
            | Some l ->
                if not (obj.ReferenceEquals(l.Owner, ctx.Func)) then l.IsCaptured <- true
                ctx.Scope.Narrowed.[l] <- l.Type
                mk (BSeq [mk (BSetLocal (l, this.Coerce value l.Type)) l.Type sp]) TVoid sp
            | None ->
                let t = defaultArg declared value.T
                let l = this.DeclareLocal ctx n t sp
                mk (BSeq [mk (BSetLocal (l, this.Coerce value t)) t sp]) TVoid sp

    member this.ElementAt (ctx: Ctx) (src: BExpr) (i: int) (n: int) (splat: int option) : BExpr =
        let sp = src.Span
        match src.T with
        | TNet (def, args) when isTupleDef def ->
            if i < args.Length then
                mk (BStructField (src, FNet (def.GetField("Item" + string (i + 1)), src.T))) args.[i] sp
            else
                this.Err sp "Too many targets for this tuple"
                mk BNop TError sp
        | TNet (def, [k; v]) when def = typedefof<KeyValuePair<_, _>> ->
            this.CallMember ctx src (if i = 0 then "key" else "value") [] sp
        | t ->
            let count () = this.CallMember ctx src "count" [] sp
            let intC (x: int) = mk (BConst (box x)) tInt sp
            let sub (a: BExpr) (b: int) = mk (BBinOp ("-", a, intC b)) tInt sp
            match splat with
            | Some s when s = i ->
                // the elements the other targets leave
                let list = this.Coerce src (match elementType t with Some e -> tArray e | None -> t)
                let len = sub (count ()) (n - 1)
                this.CallMember ctx list "get_range" [intC i; len] sp
            | Some s when i > s -> this.CallMember ctx src "[]" [sub (count ()) (n - i)] sp
            | _ -> this.CallMember ctx src "[]" [intC i] sp

    member this.Destructure (ctx: Ctx) (targets: DestructureTarget list) (value: BExpr) (fresh: bool) : BExpr =
        let sp = value.Span
        // a class can take part by defining `deconstruct`
        let value =
            match value.T with
            | TUser _ when not (this.MemberCands value.T "deconstruct" false).IsEmpty -> this.CallMember ctx value "deconstruct" [] sp
            | _ -> value
        let tmp = this.Temp ctx value.T
        let n = targets.Length
        let splat = targets |> List.tryFindIndex (function SplatTarget _ -> true | _ -> false)
        let src = mk (BLocal tmp) value.T sp
        let assigns = targets |> List.mapi (fun i t ->
                        match t with
                        | Discard -> nop sp
                        | _ -> this.AssignTo ctx t (this.ElementAt ctx src i n splat) fresh)
        mk (BSeq (mk (BSeq [mk (BSetLocal (tmp, value)) value.T sp]) TVoid sp :: assigns)) TVoid sp

    member this.BindMultiAssign (ctx: Ctx) (targets: DestructureTarget list) (value: Expr) (fresh: bool) (sp: SourceSpan) : BExpr =
        match value with
        | TupleLiteral (items, _) when items.Length = targets.Length ->
            // parallel assignment: evaluate everything first
            let bound = items |> List.map (fun i -> this.Bind ctx i None)
            let temps = bound |> List.map (fun b -> this.Temp ctx b.T, b)
            let sets = temps |> List.map (fun (t, b) -> mk (BSeq [mk (BSetLocal (t, b)) b.T sp]) TVoid sp)
            let assigns = List.zip targets temps |> List.map (fun (tg, (t, b)) -> this.AssignTo ctx tg (mk (BLocal t) b.T sp) fresh)
            mk (BSeq (sets @ assigns)) TVoid sp
        | _ -> this.Destructure ctx targets (this.Bind ctx value None) fresh

    /// Calls a member on an already-bound receiver with already-bound arguments.
    member this.CallMember (ctx: Ctx) (recv: BExpr) (name: string) (args: BExpr list) (sp: SourceSpan) : BExpr =
        let specs = args |> List.map (fun a -> { Label = None; Arg = PBound a; IsSplat = false; IsBlock = false; ASpan = a.Span })
        this.CallOn ctx recv name specs [] sp

    member this.CallOn (ctx: Ctx) (recv: BExpr) (name: string) (specs: ArgSpec list) (typeArgs: ResolvedType list) (sp: SourceSpan) : BExpr =
        let t = recv.T
        let inst = this.MemberCands t name false
        let ext = this.LibraryExtCands name
        let preferred, ext = ext |> List.partition this.IsPreferred
        let tiers = [preferred; inst; ext]
        let r = this.CallTiers ctx tiers (Some recv) specs typeArgs name (displayName t) sp
        r

    // -----------------------------------------------------------------------
    // The expression dispatcher
    // -----------------------------------------------------------------------

    member this.Bind (ctx: Ctx) (e: Expr) (expected: ResolvedType option) : BExpr =
        let hint = match expected with Some TVoid -> None | x -> x
        match e with
        | IntLiteral (v, sp) -> this.IntConst v hint sp
        | FloatLiteral (v, sp) ->
            match hint |> Option.map stripNullable with
            | Some t when t = tSingle -> mk (BConst (box (float32 v))) tSingle sp
            | Some t when t = tDecimal -> mk (BConst (box (decimal v))) tDecimal sp
            | _ -> mk (BConst (box v)) tFloat sp
        | SuffixedLiteral (v, s, sp) -> this.SuffixedConst v s sp
        | StringLiteral (parts, sp) -> this.BindString ctx parts sp
        | CharLiteral (c, sp) -> mk (BConst (box c)) tChar sp
        | SymbolLiteral (n, sp) -> mk (BSymbol n) tSymbol sp
        | BoolLiteral (b, sp) -> mk (BConst (box b)) tBool sp
        | NilLiteral sp -> mk (BConst null) TNil sp
        | RegexLiteral (pat, flags, sp) ->
            let opts =
                flags |> Seq.fold (fun acc c ->
                    acc ||| (match c with
                             | 'i' -> Text.RegularExpressions.RegexOptions.IgnoreCase
                             | 'm' -> Text.RegularExpressions.RegexOptions.Multiline
                             | 's' -> Text.RegularExpressions.RegexOptions.Singleline
                             | 'x' -> Text.RegularExpressions.RegexOptions.IgnorePatternWhitespace
                             | _ -> Text.RegularExpressions.RegexOptions.None)) Text.RegularExpressions.RegexOptions.None
            let ctor = typeof<Text.RegularExpressions.Regex>.GetConstructor([| typeof<string>; typeof<Text.RegularExpressions.RegexOptions> |])
            mk (BNew (Some (MNet (ctor, tRegex, [])), [mk (BConst (box pat)) tString sp; mk (BConst (box (int opts))) (net typeof<Text.RegularExpressions.RegexOptions>) sp])) tRegex sp
        | LocalRef (n, sp) -> this.BindLocalRef ctx n hint sp
        | InstanceVar (n, sp) -> this.BindIvar ctx (n.TrimStart('@')) sp
        | SelfRef sp -> this.SelfExpr ctx sp
        | SuperRef sp ->
            let s = this.SelfExpr ctx sp
            match ctx.Type.BaseType with
            | Some b -> this.Retype s b
            | None -> this.Retype s tObject
        | ScopedRef (path, targs, sp) -> this.BindScoped ctx path targs sp
        | MemberShorthand (n, sp) ->
            this.Err sp "`.name` shorthand is only allowed in a `when` clause"
            mk BNop TError sp
        | ArrayLiteral (items, sp) -> this.BindArray ctx None items hint sp
        | ArrayOf (t, items, sp) -> this.BindArray ctx (Some (this.ResolveType ctx t)) items None sp
        | HashLiteral (entries, sp) -> this.BindHash ctx None entries hint sp
        | HashOf (k, v, entries, sp) -> this.BindHash ctx (Some (this.ResolveType ctx k, this.ResolveType ctx v)) entries None sp
        | TupleLiteral (items, sp) ->
            let hints =
                match hint |> Option.map stripNullable with
                | Some (TNet (d, args)) when isTupleDef d && args.Length = items.Length -> args |> List.map Some
                | _ -> items |> List.map (fun _ -> None)
            this.NewTuple (List.map2 (fun i h -> this.Bind ctx i h) items hints) sp
        | RangeLiteral (lo, hi, excl, sp) -> this.BindRange ctx lo hi excl sp
        | BinaryOp (op, l, r, sp) -> this.BindBinary ctx op l r hint sp
        | UnaryOp (op, x, sp) -> this.BindUnary ctx op x hint sp
        | Ternary (c, a, b, sp) ->
            this.BindIf ctx c [a] (Some (fun () c2 h -> this.Bind c2 b h)) false expected sp
        | Call (recv, name, targs, args, block, sp) ->
            let typeArgs = targs |> List.map (this.ResolveType ctx)
            this.BindCall ctx recv name typeArgs args block sp hint None
        | SafeNavCall (recv, name, args, sp) ->
            let r = this.Bind ctx recv None
            match r.T with
            | TNullable inner ->
                let tmp = this.Temp ctx r.T
                let un = if isValueType inner then mk (BConv (mk (BLocal tmp) r.T sp, CUnwrapNullable)) inner sp
                         else mk (BConv (mk (BLocal tmp) r.T sp, CNone)) inner sp
                let call = this.BindCallOnBound ctx un name [] args None sp
                let rt =
                    match call.T with
                    | TVoid -> TVoid
                    | TNullable x -> TNullable x
                    | TNil -> TNil
                    | t -> TNullable t
                let ifNil = if rt = TVoid then nop sp else this.ConvNode (mk (BConst null) TNil sp) rt
                let ifSome = if rt = TVoid then call else this.Coerce call rt
                mk (BLet (tmp, r, mk (BIf (mk (BIsNull (mk (BLocal tmp) r.T sp, true)) tBool sp, ifNil, ifSome)) rt sp)) rt sp
            | _ -> this.BindCallOnBound ctx r name [] args None sp
        | Index (recv, idx, sp) -> this.BindCall ctx (Some recv) "[]" [] [PosArg idx] None sp hint None
        | SafeIndex (recv, idx, sp) -> this.Bind ctx (SafeNavCall (recv, "[]", [PosArg idx], sp)) expected
        | Expr.Assign (target, value, sp) -> this.BindAssign ctx target value sp
        | OpAssign (op, target, value, sp) ->
            let op = op.TrimEnd('=')
            let cur = this.TargetExpr target sp
            this.BindAssign ctx target (BinaryOp (op, cur, value, sp)) sp
        | MultiAssign (targets, value, sp) -> this.BindMultiAssign ctx targets value false sp
        | VarMultiAssign (targets, value, sp) -> this.BindMultiAssign ctx targets value true sp
        | HashDestructure (pairs, value, sp) ->
            let v = this.Bind ctx value None
            // `deconstruct_keys(*keys)` gives a hash of the requested keys
            let v =
                match v.T with
                | TUser _ when not (this.MemberCands v.T "deconstruct_keys" false).IsEmpty ->
                    this.CallMember ctx v "deconstruct_keys" (pairs |> List.map (fun (k, _) -> mk (BSymbol k) tSymbol sp)) sp
                | _ -> v
            let tmp = this.Temp ctx v.T
            let src = mk (BLocal tmp) v.T sp
            let assigns =
                pairs |> List.map (fun (key, local) ->
                    let item =
                        match v.T with
                        | TNet (d, [k; _]) when d = typedefof<Dictionary<_, _>> ->
                            this.CallMember ctx src "[]" [mk (BSymbol key) tSymbol sp] sp
                        | _ -> this.CallMember ctx src key [] sp
                    this.AssignTo ctx (BindTarget (local, Inferred)) item false)
            mk (BSeq (mk (BSeq [mk (BSetLocal (tmp, v)) v.T sp]) TVoid sp :: assigns)) TVoid sp
        | TypedLocal (n, t, value, sp) ->
            let rt = this.ResolveType ctx t
            let v =
                match value with
                | Some v -> this.Coerce (this.Bind ctx v (Some rt)) rt
                | None -> if isValueType rt && not (isNullable rt) then mk BDefault rt sp else mk (BConst null) rt sp
            let l = this.DeclareLocal ctx n rt sp
            mk (BSetLocal (l, v)) rt sp
        | VarDecl (n, t, value, sp) ->
            let rt = match t with Inferred -> None | t -> Some (this.ResolveType ctx t)
            let v = this.Bind ctx value rt
            let rt = defaultArg rt v.T
            // `var` declares a new variable in the current block, shadowing any outer one
            let l = LocalSym(n, rt, ctx.Func)
            ctx.Func.Locals.Add l
            ctx.Scope.Vars.[n] <- l
            mk (BSetLocal (l, this.Coerce v rt)) rt sp
        | If (c, thenB, elsifs, elseB, sp) ->
            let rec build (c: Expr) (thenB: Expr list) (elsifs: (Expr * Expr list) list) (ctx: Ctx) (exp: ResolvedType option) =
                let elseF =
                    match elsifs with
                    | (c2, b2) :: rest -> Some (fun () (c3: Ctx) h -> build c2 b2 rest c3 h)
                    | [] ->
                        match elseB with
                        | Some eb -> Some (fun () (c3: Ctx) h -> this.BindStmts c3 eb h sp)
                        | None -> None
                this.BindIf ctx c thenB elseF false exp sp
            build c thenB elsifs ctx expected
        | Unless (c, body, elseB, sp) ->
            let elseF = elseB |> Option.map (fun eb -> fun () (c3: Ctx) h -> this.BindStmts c3 eb h sp)
            this.BindIf ctx c body elseF true expected sp
        | PostfixIf (body, c, sp) -> this.BindIf ctx c [body] None false (Some TVoid) sp
        | PostfixUnless (body, c, sp) -> this.BindIf ctx c [body] None true (Some TVoid) sp
        | Case (subject, whens, elseB, sp) -> this.BindCase ctx subject whens elseB expected sp
        | While (c, body, sp) | Until (c, body, sp) ->
            let li, lctx = this.WithLoop ctx
            let cond = this.BindCond lctx c
            let cond = match e with Until _ -> mk (BNot cond) tBool cond.Span | _ -> cond
            let tFacts, fFacts = this.CondFacts ctx c
            this.Narrow lctx.Scope (match e with Until _ -> fFacts | _ -> tFacts)
            let b = this.BindStmts lctx body (Some TVoid) sp
            mk (BLoop (Some cond, b, None, li, true)) TVoid sp
        | Loop (body, sp) ->
            let li, lctx = this.WithLoop ctx
            let b = this.BindStmts lctx body (Some TVoid) sp
            mk (BLoop (None, b, None, li, true)) TVoid sp
        | ForIn (targets, iterable, body, sp) -> this.BindFor ctx targets iterable body sp
        | ForC (init, cond, step, body, sp) ->
            let i = this.Bind ctx init (Some TVoid)
            let li, lctx = this.WithLoop ctx
            let c = this.BindCond lctx cond
            let b = this.BindStmts lctx body (Some TVoid) sp
            let s = this.Bind lctx step (Some TVoid)
            mk (BSeq [i; mk (BLoop (Some c, b, Some s, li, true)) TVoid sp]) TVoid sp
        | Return _ | Next _ | Break _ | Retry _ -> this.BindJump ctx e
        | Raise (exn, sp) -> this.BindRaise ctx exn sp
        | BeginRescue (body, rescues, elseB, ensureB, sp) -> this.BindTry ctx body rescues elseB ensureB expected sp
        | InlineRescue (body, fallback, sp) ->
            this.BindTry ctx [body] [ { ExceptionType = None; Binding = None; Body = [fallback]; Span = sp } ] None None expected sp
        | Lambda (isAsync, ps, ret, body, sp) ->
            let targets = ps |> List.map (fun p -> BindTarget (p.Name, p.TypeAnnot))
            let retT = match ret with Inferred -> None | t -> Some (this.ResolveType ctx t)
            this.BindLambda ctx targets body hint retT false isAsync true sp
        | BlockPass (bp, sp) -> this.BindBlockPass ctx bp hint true sp
        | Await (inner, sp) ->
            // the nearest async lambda or method; a block belongs to the function around it
            let rec asyncHere (f: FuncInfo) =
                if isNull f then false
                else
                    match f.Kind with
                    | FLambda li -> li.IsAsync || (li.IsBlock && asyncHere f.Parent)
                    | FMethod ms -> not (isNull ms) && ms.IsAsync
            if not (asyncHere ctx.Func) then this.Error (AwaitOutsideAsync sp)
            let t = this.Bind ctx inner None
            match t.T with
            | TNet (task, [r]) when task = typedefof<Threading.Tasks.Task<_>> -> mk (BAwait t) r sp
            | TNet (task, []) when task = typeof<Threading.Tasks.Task> -> mk (BAwait t) TVoid sp
            | TError -> t
            | other ->
                this.Err sp ("'await' needs a Task, got '" + displayName other + "'")
                mk BNop TError sp

    member this.BindScoped (ctx: Ctx) (path: string list) (targs: TypeRef list) (sp: SourceSpan) : BExpr =
        match path with
        | [n] when targs.IsEmpty -> this.BindLocalRef ctx n None sp
        | _ ->
            let rargs = targs |> List.map (this.ResolveType ctx)
            let owner, last = List.take (path.Length - 1) path, List.last path
            // Type::Member
            match (if owner.IsEmpty then None else this.TryTypeExpr ctx (ScopedRef (owner, [], sp))) with
            | Some t when targs.IsEmpty -> this.StaticMember ctx t last [] None [] sp
            | _ ->
                // Namespace::CONSTANT
                let ns = this.NamespaceOfPath owner
                match modules.TryGetValue ns with
                | true, m when m.Fields |> Seq.exists (fun f -> f.Name = last) ->
                    let f = m.Fields |> Seq.find (fun f -> f.Name = last)
                    this.ReadField ctx None f [] sp
                | _ ->
                    match this.TryTypeExpr ctx (ScopedRef (path, targs, sp)) with
                    | Some t ->
                        this.Err sp ("Type '" + displayName t + "' used as a value")
                        mk BNop TError sp
                    | None ->
                        this.Err sp ("Unknown name '" + String.Join("::", path) + "'")
                        mk BNop TError sp

    /// `Type.name` / `Type::name`: enum cases, constants, class methods and `new`.
    member this.StaticMember (ctx: Ctx) (t: ResolvedType) (name: string) (args: CallArg list) (block: Block option)
                             (typeArgs: ResolvedType list) (sp: SourceSpan) : BExpr =
        let specs () = this.ArgSpecs ctx args block
        let enumCase (u: UserType) =
            u.EnumCases |> Seq.tryFind (fun (n, _) -> n = name || toSnakeCase n = name)
        match t with
        | _ when name = "new" -> this.NewObject ctx t (specs ()) typeArgs true sp
        | TUser (u, _) when u.Kind = KEnum && (enumCase u).IsSome && args.IsEmpty ->
            let _, v = (enumCase u).Value
            mk (BConst (Convert.ChangeType(v, u.EnumUnderlying))) t sp
        | TUser (u, uargs) when u.Kind = KEnum && enumCompanions.ContainsKey u
                                && (this.UserMethodsNamed enumCompanions.[u] name true |> List.isEmpty |> not) ->
            let comp = enumCompanions.[u]
            this.CallTiers ctx [this.MemberCands (TUser (comp, [])) name true] None (specs ()) typeArgs name u.Name sp
        | TUser (u, uargs) ->
            let field =
                u.Fields |> Seq.tryFind (fun f -> f.IsStatic && (f.Name = name || toSnakeCase f.Name = name)) 
            match field with
            | Some f when args.IsEmpty -> this.ReadField ctx None f [] sp
            | _ ->
                this.CallTiers ctx [this.MemberCands t name true] None (specs ()) typeArgs name u.Name sp
        | TNet _ ->
            this.CallTiers ctx [this.MemberCands t name true] None (specs ()) typeArgs name (displayName t) sp
        | _ ->
            this.Error (MethodNotFound (displayName t, name, sp))
            mk BNop TError sp

    member this.NewObject (ctx: Ctx) (t: ResolvedType) (specs: ArgSpec list) (typeArgs: ResolvedType list) (allowCustom: bool) (sp: SourceSpan) : BExpr =
        match t with
        | TUser (u, uargs) ->
            let custom = this.UserMethodsNamed u "new" true
            let insideCustom = match ctx.Method with null -> false | m -> obj.ReferenceEquals(m.Owner, u) && m.Name = "new" && m.IsStatic
            if allowCustom && not custom.IsEmpty && not insideCustom then
                this.CallTiers ctx [custom |> List.map (fun m -> this.CandOfUser m uargs)] None specs typeArgs "new" u.Name sp
            elif u.IsAbstract || u.Kind = KProtocol || u.Kind = KMixin then
                this.Error (AbstractInstantiation (u.Name, sp))
                mk BNop TError sp
            elif u.Kind = KStruct && specs.IsEmpty then mk (BNew (None, [])) t sp
            else
                let ctors = u.Methods |> Seq.filter (fun m -> m.IsCtor) |> List.ofSeq
                let cands =
                    if uargs.IsEmpty && not u.GenericParams.IsEmpty then
                        // infer the type arguments from the constructor's arguments
                        let vars = u.GenericParams |> List.mapi (fun i _ -> TVar i)
                        ctors |> List.map (fun m ->
                            let c = this.CandOfUser m vars
                            { c with NVars = vars.Length
                                     VarKinds = u.GenericParams |> List.map (fun g -> g.Kinds) |> Array.ofList
                                     VarBounds = u.GenericParams |> List.map (fun g -> g.Bounds) |> Array.ofList })
                    else ctors |> List.map (fun m -> this.CandOfUser m uargs)
                this.CallTiers ctx [cands] None specs (if uargs.IsEmpty then typeArgs else []) "new" u.Name sp
        | TNet (def, _) ->
            if def.IsValueType && specs.IsEmpty then mk (BNew (None, [])) t sp
            elif def.IsAbstract then
                this.Error (AbstractInstantiation (displayName t, sp))
                mk BNop TError sp
            else
                let cands =
                    def.GetConstructors() |> Array.map (fun c -> this.CandOfNet (c :> MethodBase) t false) |> List.ofArray
                this.CallTiers ctx [cands] None specs [] "new" (displayName t) sp
        | TParam p ->
            if not (List.contains "new" p.Kinds) && not (List.contains "struct" p.Kinds) then
                this.Err sp ("'" + p.Name + "' needs a `new` constraint to be constructed")
            mk (BNew (None, [])) t sp
        | TError -> mk BNop TError sp
        | _ ->
            this.Err sp ("Cannot construct '" + displayName t + "'")
            mk BNop TError sp

    member this.ArgSpecs (ctx: Ctx) (args: CallArg list) (block: Block option) : ArgSpec list =
        let isLazy (e: Expr) =
            match e with
            | Lambda _ -> true
            | ArrayLiteral ([], _) | HashLiteral ([], _) -> true
            | _ -> false
        let spec label arg splat isBlock sp = { Label = label; Arg = arg; IsSplat = splat; IsBlock = isBlock; ASpan = sp }
        let fromArg (a: CallArg) =
            match a with
            // a delegate held in a variable or computed by an expression has its own type: bind it now
            | PosArg (BlockPass (PassVariable n, sp)) -> spec None (PBound (this.BindLocalRef ctx n None sp)) false true sp
            | PosArg (BlockPass (PassExpr e, sp)) when not (isLazy e) -> spec None (PBound (this.Bind ctx e None)) false true sp
            | PosArg (BlockPass (bp, sp)) -> spec None (PBlockPass (bp, sp)) false true sp
            | PosArg e -> spec None (if isLazy e then PLazy e else PBound (this.Bind ctx e None)) false false (exprSpan e)
            | KwArg (l, e) -> spec (Some l) (if isLazy e then PLazy e else PBound (this.Bind ctx e None)) false false (exprSpan e)
            | SplatArg e -> spec None (PBound (this.Bind ctx e None)) true false (exprSpan e)
            | DoubleSplatArg e -> spec (Some "**") (PBound (this.Bind ctx e None)) true false (exprSpan e)
            | OutArg (n, sp) -> spec None (POut (n, sp)) false false sp
            | RefArg e -> spec None (PRef (this.Bind ctx e None)) false false (exprSpan e)
        let specs = args |> List.map fromArg
        match block with
        | Some b -> specs @ [ spec None (PBlock b) false true b.Span ]
        | None -> specs

    // -----------------------------------------------------------------------
    // Calls
    // -----------------------------------------------------------------------

    member this.StaticCandsOf (u: UserType) (name: string) : Cand list =
        if isNull u then []
        else
            match this.UserMethodsNamed u name true with
            | [] ->
                match u.BaseType with
                | Some (TUser (b, _)) -> this.StaticCandsOf b name
                | _ -> []
            | l -> l |> List.map (fun m -> this.CandOfUser m [])

    member this.ModuleCands (ctx: Ctx) (name: string) : Cand list =
        let parts = if ctx.Namespace = "" then [||] else ctx.Namespace.Split('.')
        [ for i in parts.Length .. -1 .. 0 do
            let ns = String.Join(".", parts, 0, i)
            match modules.TryGetValue ns with
            | true, m when not (obj.ReferenceEquals(m, ctx.Type)) ->
                yield! this.UserMethodsNamed m name true |> List.map (fun ms -> this.CandOfUser ms [])
            | _ -> () ]

    member this.BindCall (ctx: Ctx) (recv: Expr option) (name: string) (typeArgs: ResolvedType list) (args: CallArg list)
                         (block: Block option) (sp: SourceSpan) (hint: ResolvedType option) (fallback: (unit -> BExpr) option) : BExpr =
        let pending = if block.IsSome then Some (this.NewId (), ref false) else None
        let cctx = { ctx with PendingBreak = pending }
        let result = this.BindCallInner cctx recv name typeArgs args block sp hint fallback
        match pending with
        | Some (id, flag) when flag.Value -> mk (BCatchBreak (id, result)) result.T sp
        | _ -> result

    member this.BindYield (ctx: Ctx) (args: CallArg list) (sp: SourceSpan) : BExpr =
        let mf = this.MethodFunc ctx
        let blockParam =
            match mf.Kind with
            | FMethod ms when not (isNull ms) -> ms.Params |> List.tryFind (fun p -> p.Kind = BlockParam)
            | _ -> None
        match blockParam |> Option.bind (fun p -> this.FindLocal ctx p.Name) with
        | Some l ->
            match l.Type with
            | TFunc (ps, r, recv) ->
                let expected = Option.toList recv @ ps
                let argEs = args |> List.choose (function PosArg e -> Some e | _ -> None)
                if argEs.Length <> expected.Length then
                    this.Err sp ("The block takes " + string expected.Length + " argument(s), yield passes " + string argEs.Length)
                let bound = List.zip (List.truncate expected.Length argEs) (List.truncate argEs.Length expected)
                            |> List.map (fun (a, t) -> this.Coerce (this.Bind ctx a (Some t)) t)
                mk (BInvoke (this.UseLocal ctx l sp, bound)) r sp
            | _ ->
                this.Err sp "'yield' needs a typed &block parameter"
                mk BNop TError sp
        | None ->
            this.Err sp "'yield' is only allowed in a method with a &block parameter"
            mk BNop TError sp

    member this.BindCallInner (ctx: Ctx) (recv: Expr option) (name: string) (typeArgs: ResolvedType list) (args: CallArg list)
                              (block: Block option) (sp: SourceSpan) (hint: ResolvedType option) (fallback: (unit -> BExpr) option) : BExpr =
        match recv with
        | None ->
            match name, block with
            | "yield", _ -> this.BindYield ctx args sp
            | ("lambda" | "proc"), Some b ->
                this.BindLambda ctx b.Params b.Body hint None false false true sp
            | "loop", Some b -> this.Bind ctx (Loop (b.Body, sp)) None
            | _ ->
            match this.FindLocal ctx name with
            | Some l when (match l.Type with TFunc _ -> true | _ -> false) ->
                this.Invoke ctx (this.UseLocal ctx l sp) args sp
            | _ ->
            let specs = this.ArgSpecs ctx args block
            let recvCall =
                ctx.Receivers |> List.tryPick (fun r ->
                    match this.MemberCands r.Type name false with
                    | [] -> None
                    | cands -> Some (r, cands))
            match recvCall with
            | Some (r, cands) ->
                this.CallTiers ctx [cands] (Some (this.UseLocal ctx r sp)) specs typeArgs name (displayName r.Type) sp
            | None ->
                let hasSelf = this.HasSelf ctx
                let inst = if hasSelf then this.MemberCands ctx.SelfType name false else []
                let stat = this.StaticCandsOf ctx.Type name
                let selfExt = if hasSelf then this.LibraryExtCands name |> List.filter (fun c -> match c.Kind with CMethod (MUser _) -> true | _ -> false) else []
                let modCands = this.ModuleCands ctx name
                let kernel = this.KernelCands name
                if inst.IsEmpty && stat.IsEmpty && selfExt.IsEmpty && modCands.IsEmpty && kernel.IsEmpty then
                    match fallback with
                    | Some f -> f ()
                    | None ->
                        this.Error (MethodNotFound ((if isNull ctx.Type || ctx.Type.Kind = KModule then "main" else ctx.Type.Name), name, sp))
                        this.BindArgsForErrors ctx specs
                        mk BNop TError sp
                else
                    let selfRecv = if hasSelf && not (inst.IsEmpty && selfExt.IsEmpty) then Some (this.SelfExpr ctx sp) else None
                    this.CallTiers ctx [inst @ stat; modCands; selfExt; kernel] selfRecv specs typeArgs name
                                   (if isNull ctx.Type then "main" else ctx.Type.Name) sp
        | Some (SuperRef ssp) -> this.BindSuperCall ctx name typeArgs args block sp
        | Some r ->
            let typeRecv =
                match r with
                | LocalRef (n, _) when isConstName n -> this.TryTypeExpr ctx r
                | ScopedRef _ -> this.TryTypeExpr ctx r
                | Call (None, n, _, [], None, _) when isConstName n -> this.TryTypeExpr ctx r
                | _ -> None
            match typeRecv with
            | Some t -> this.StaticMember ctx t name args block typeArgs sp
            | None ->
                let br = this.Bind ctx r None
                this.BindCallOnBound ctx br name typeArgs args block sp

    member this.Invoke (ctx: Ctx) (f: BExpr) (args: CallArg list) (sp: SourceSpan) : BExpr =
        match f.T with
        | TFunc (ps, r, recv) ->
            let expected = Option.toList recv @ ps
            let argEs = args |> List.choose (function PosArg e -> Some e | _ -> None)
            if argEs.Length <> expected.Length then
                this.Err sp ("Expected " + string expected.Length + " argument(s), got " + string argEs.Length)
            let bound = List.zip (List.truncate expected.Length argEs) (List.truncate argEs.Length expected)
                        |> List.map (fun (a, t) -> this.Coerce (this.Bind ctx a (Some t)) t)
            mk (BInvoke (f, bound)) r sp
        | _ ->
            this.Err sp ("'" + displayName f.T + "' is not callable")
            mk BNop TError sp

    member this.BindCallOnBound (ctx: Ctx) (br: BExpr) (name: string) (typeArgs: ResolvedType list) (args: CallArg list)
                                (block: Block option) (sp: SourceSpan) : BExpr =
        let typeArg () =
            match args with
            | [PosArg te] ->
                match this.TryTypeExpr ctx te with
                | Some t -> Some t
                | None -> this.Err sp ("'" + name + "' needs a type"); None
            | _ -> this.Err sp ("'" + name + "' needs a type"); None
        match name, br.T with
        | _, TError -> this.BindArgsForErrors ctx (this.ArgSpecs ctx args block); mk BNop TError sp
        | "nil?", _ when args.IsEmpty -> mk (BIsNull (br, true)) tBool sp
        | ("is_a?" | "kind_of?" | "instance_of?"), _ ->
            match typeArg () with
            | Some t -> mk (BIsInst (br, t)) tBool sp
            | None -> mk BNop TError sp
        | "as", _ ->
            match typeArg () with
            | Some t -> this.CastTo br t
            | None -> mk BNop TError sp
        | "as?", _ ->
            match typeArg () with
            | Some t -> mk (BIsInst (br, t)) (TNullable t) sp
            | None -> mk BNop TError sp
        | "call", TFunc _ -> this.Invoke ctx br args sp
        // an operator called like a method (`score&.+ 2`) on a primitive
        | op, t when (isNumeric t || t = tBool || t = tString) && opNames.ContainsKey op && op <> "[]" && op <> "[]=" ->
            match args with
            | [PosArg a] -> this.BinaryOn ctx op br (this.Bind ctx a (Some t)) sp
            | _ ->
                this.Err sp ("Operator '" + op + "' takes one argument")
                mk BNop TError sp
        | ("to_s" | "inspect"), (TNullable _ | TNil) when args.IsEmpty ->
            let m = typeof<Amethyst.Kernel>.GetMethod(if name = "to_s" then "ToS" else "Inspect")
            mk (BCall (None, MNet (m, net typeof<Amethyst.Kernel>, []), [this.ConvNode br tObject], false)) tString sp
        | _ ->
            let nilSafe = ["=="; "!="; "equals"; "hash"; "get_type"; "class"; "send"; "responds_to?"]
            let br =
                match br.T with
                | TNullable inner when not (List.contains name nilSafe) ->
                    if nullSafety then this.Error (NullableAccess (name, sp))
                    if isValueType inner then mk (BConv (br, CUnwrapNullable)) inner sp else this.Retype br inner
                | _ -> br
            let specs = this.ArgSpecs ctx args block
            let dynamicTarget =
                match br.T with
                | TUser (u, _) when u.DynamicMessages
                                    && (this.MemberCands br.T name false).IsEmpty
                                    && (this.LibraryExtCands name).IsEmpty ->
                    this.AllMethodsOf u |> List.tryFind (fun m -> m.Name = "method_missing")
                | _ -> None
            match dynamicTarget with
            | Some mm ->
                let argVals = specs |> List.choose (fun s -> match s.Arg with PBound e -> Some (this.ConvNode e tObject) | _ -> None)
                let argList = mk (BNewList (tObject, argVals |> List.map Item)) (tArray tObject) sp
                let c = this.CandOfUser mm []
                let call = mk (BCall (Some br, MUser (mm, [], []), [mk (BSymbol name) tSymbol sp; argList], true)) c.Ret sp
                call
            | None -> this.CallOn ctx br name specs typeArgs sp

    member this.BindSuperCall (ctx: Ctx) (name: string) (typeArgs: ResolvedType list) (args: CallArg list) (block: Block option) (sp: SourceSpan) : BExpr =
        let specs = this.ArgSpecs ctx args block
        match name with
        | "initialize" -> this.BaseCtorCall ctx specs sp
        | "new" when not (this.HasSelf ctx) -> this.NewObject ctx (this.SelfTypeOf ctx.Type) specs [] false sp
        | _ ->
            let baseT = match ctx.Type.BaseType with Some b -> b | None -> tObject
            let self = this.Retype (this.SelfExpr ctx sp) baseT
            let call = this.CallTiers ctx [this.MemberCands baseT name false] (Some self) specs typeArgs name (displayName baseT) sp
            let rec toBase (e: BExpr) =
                match e.K with
                | BCall (Some _, mref, a, _) -> { e with K = BBaseCall (mref, a) }
                | BSeq [c; n] -> { e with K = BSeq [toBase c; n] }
                | _ -> e
            toBase call

    member this.BaseCtorCall (ctx: Ctx) (specs: ArgSpec list) (sp: SourceSpan) : BExpr =
        let u = ctx.Type
        let baseT = match u.BaseType with Some b -> b | None -> tObject
        let cands =
            match baseT with
            | TUser (bu, bargs) ->
                bu.Methods |> Seq.filter (fun m -> m.IsCtor) |> Seq.map (fun m -> this.CandOfUser m bargs) |> List.ofSeq
            | TNet _ -> this.NetCtors baseT |> List.map (fun c -> this.CandOfNet (c :> MethodBase) baseT false)
            | _ -> []
        match this.Pick ctx cands None specs [] with
        | Some (c, _, vars, slots) ->
            let args = this.BindArgs ctx c vars slots sp
            match c.Kind with
            | CMethod mref -> mk (BBaseCall (mref, args)) TVoid sp
            | _ -> nop sp
        | None ->
            this.Err sp ("No constructor of '" + displayName baseT + "' matches these arguments")
            nop sp

    // -----------------------------------------------------------------------
    // Operators
    // -----------------------------------------------------------------------

    member this.Coalesce (ctx: Ctx) (a: BExpr) (r: Expr) (sp: SourceSpan) : BExpr =
        let inner = match a.T with TNullable i -> i | _ -> TError
        let b = this.Bind ctx r (if isError inner then None else Some inner)
        let t = if isError inner then b.T else this.Join inner b.T
        let tmp = this.Temp ctx a.T
        let read = mk (BLocal tmp) a.T sp
        let some = if isError inner then read else this.Coerce (if isValueType inner then mk (BConv (read, CUnwrapNullable)) inner sp else this.Retype read inner) t
        mk (BLet (tmp, a, mk (BIf (mk (BIsNull (read, true)) tBool sp, this.Coerce b t, some)) t sp)) t sp

    member this.EqualsExpr (ctx: Ctx) (a: BExpr) (b: BExpr) (sp: SourceSpan) : BExpr =
        let isPrimEq (t: ResolvedType) = t = tBool || t = tChar || isEnum t
        match a.T, b.T with
        | TNil, _ -> mk (BIsNull (b, true)) tBool sp
        | _, TNil -> mk (BIsNull (a, true)) tBool sp
        | x, y when isNumeric x && isNumeric y && (promote x y).IsSome ->
            let t = (promote x y).Value
            if t = tDecimal then
                let m = typeof<decimal>.GetMethod("op_Equality")
                mk (BCall (None, MNet (m, tDecimal, []), [this.ConvNode a t; this.ConvNode b t], false)) tBool sp
            else mk (BCompare ("==", this.ConvNode a t, this.ConvNode b t)) tBool sp
        | x, y when x = y && isPrimEq x -> mk (BCompare ("==", a, b)) tBool sp
        | TUser (u, _), _ when not (this.MemberCands a.T "==" false).IsEmpty ->
            this.CallMember ctx a "==" [b] sp
        | x, y when x = tString && y = tString ->
            let m = typeof<string>.GetMethod("op_Equality", [| typeof<string>; typeof<string> |])
            mk (BCall (None, MNet (m, tString, []), [a; b], false)) tBool sp
        | _ ->
            let m = typeof<obj>.GetMethod("Equals", [| typeof<obj>; typeof<obj> |])
            mk (BCall (None, MNet (m, tObject, []), [this.ConvNode a tObject; this.ConvNode b tObject], false)) tBool sp

    member this.BindBinary (ctx: Ctx) (op: string) (l: Expr) (r: Expr) (hint: ResolvedType option) (sp: SourceSpan) : BExpr =
        match op with
        | "&&" | "and" ->
            let a = this.BindCond ctx l
            let rctx = this.ChildCtx ctx
            this.Narrow rctx.Scope (fst (this.CondFacts ctx l))
            let b = this.Bind rctx r None
            // `ready and launch`: a Void right-hand side makes it a conditional statement
            if b.T = TVoid then mk (BIf (a, b, nop sp)) TVoid sp
            else mk (BAnd (a, this.CondOf b)) tBool sp
        | "||" | "or" | "??" ->
            let a = this.Bind ctx l None
            match a.T with
            | TNullable _ -> this.Coalesce ctx a r sp
            | _ when op = "??" -> a
            | _ ->
                let a = this.CondOf a
                let rctx = this.ChildCtx ctx
                this.Narrow rctx.Scope (snd (this.CondFacts ctx l))
                let b = this.Bind rctx r None
                if b.T = TVoid then mk (BIf (a, nop sp, b)) TVoid sp
                else mk (BOr (a, this.CondOf b)) tBool sp
        | "==" | "!=" ->
            let eq =
                match l, r with
                | NilLiteral _, x | x, NilLiteral _ -> mk (BIsNull (this.Bind ctx x None, true)) tBool sp
                | _ ->
                    let a = this.Bind ctx l None
                    let b = this.Bind ctx r (Some a.T)
                    this.EqualsExpr ctx a b sp
            if op = "!=" then mk (BNot eq) tBool sp else eq
        | _ ->
            let a = this.Bind ctx l None
            let b = this.Bind ctx r (if isNumeric a.T then None else None)
            this.BinaryOn ctx op a b sp

    member this.BinaryOn (ctx: Ctx) (op: string) (a: BExpr) (b: BExpr) (sp: SourceSpan) : BExpr =
        let unwrapNum (x: BExpr) =
            match x.T with
            | TNullable i when isNumeric i ->
                if nullSafety then this.Error (NullableAccess (displayName x.T, x.Span))
                mk (BConv (x, CUnwrapNullable)) i x.Span
            | _ -> x
        let a, b = unwrapNum a, unwrapNum b
        let numOps = ["+"; "-"; "*"; "/"; "%"]
        let cmpOps = ["<"; ">"; "<="; ">="]
        match a.T, b.T with
        | TError, _ | _, TError -> mk BNop TError sp
        | x, y when List.contains op numOps && isNumeric x && isNumeric y && (promote x y).IsSome ->
            let t = (promote x y).Value
            if t = tDecimal then
                let m = typeof<decimal>.GetMethod(netOpNames.[op], [| typeof<decimal>; typeof<decimal> |])
                mk (BCall (None, MNet (m, tDecimal, []), [this.ConvNode a t; this.ConvNode b t], false)) t sp
            else mk (BBinOp (op, this.ConvNode a t, this.ConvNode b t)) t sp
        | x, y when op = "**" && isNumeric x && isNumeric y ->
            let pow = typeof<Math>.GetMethod("Pow")
            let call = mk (BCall (None, MNet (pow, net typeof<Math>, []), [this.ConvNode a tFloat; this.ConvNode b tFloat], false)) tFloat sp
            match promote x y with
            | Some t when isIntegral t -> mk (BConv (call, CNumeric)) t sp
            | _ -> call
        | x, y when List.contains op cmpOps && ((isNumeric x && isNumeric y && (promote x y).IsSome) || (x = tChar && y = tChar)) ->
            let t = if x = tChar && y = tChar then tChar else (promote x y).Value
            if t = tDecimal then
                let m = typeof<decimal>.GetMethod(netOpNames.[op], [| typeof<decimal>; typeof<decimal> |])
                mk (BCall (None, MNet (m, tDecimal, []), [this.ConvNode a t; this.ConvNode b t], false)) tBool sp
            else mk (BCompare (op, this.ConvNode a t, this.ConvNode b t)) tBool sp
        | x, y when (op = "&" || op = "|" || op = "^") && x = tBool && y = tBool -> mk (BBinOp (op, a, b)) tBool sp
        | x, y when (op = "&" || op = "|" || op = "^") && isEnum x && x = y -> mk (BBinOp (op, a, b)) x sp
        | x, y when (op = "&" || op = "|" || op = "^") && isIntegral x && isIntegral y && (promote x y).IsSome ->
            let t = (promote x y).Value
            mk (BBinOp (op, this.ConvNode a t, this.ConvNode b t)) t sp
        | x, y when (op = "<<" || op = ">>") && isIntegral x && isIntegral y ->
            let t = match promote x x with Some t -> t | None -> x
            mk (BBinOp (op, this.ConvNode a t, this.Coerce b tInt)) t sp
        | x, y when op = "+" && x = tString && (y = tString || y = tChar) ->
            this.Concat [a; this.ToStringExpr ctx b] sp
        | _ ->
            let specB = [ { Label = None; Arg = PBound b; IsSplat = false; IsBlock = false; ASpan = b.Span } ]
            let userOps = this.MemberCands a.T op false
            match this.Pick ctx userOps (Some a.T) specB [] with
            | Some (c, _, vars, slots) -> this.MakeCall ctx c vars slots (Some a) sp
            | None ->
                let netOps =
                    match netOpNames.TryGetValue op with
                    | true, opName ->
                        [a.T; b.T] |> List.distinct |> List.collect (fun t ->
                            match t with
                            | TNet (def, _) ->
                                def.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
                                |> Array.filter (fun m -> m.Name = opName && m.GetParameters().Length = 2)
                                |> Array.map (fun m -> this.CandOfNet (m :> MethodBase) t false) |> List.ofArray
                            | _ -> [])
                    | _ -> []
                let specAB = { Label = None; Arg = PBound a; IsSplat = false; IsBlock = false; ASpan = a.Span } :: specB
                match this.Pick ctx netOps None specAB [] with
                | Some (c, _, vars, slots) -> this.MakeCall ctx c vars slots None sp
                | None ->
                    match this.Pick ctx (this.LibraryExtCands op) (Some a.T) specB [] with
                    | Some (c, _, vars, slots) -> this.MakeCall ctx c vars slots (Some a) sp
                    | None ->
                        if op = "<<" && not (this.MemberCands a.T "add" false).IsEmpty then
                            let tmp = this.Temp ctx a.T
                            let read = mk (BLocal tmp) a.T sp
                            let add = this.CallMember ctx read "add" [b] sp
                            mk (BLet (tmp, a, mk (BSeq [add; read]) a.T sp)) a.T sp
                        elif List.contains op cmpOps && not (this.MemberCands a.T "compare_to" false).IsEmpty then
                            let cmp = this.CallMember ctx a "compare_to" [b] sp
                            mk (BCompare (op, cmp, mk (BConst (box 0)) tInt sp)) tBool sp
                        elif op = "<=>" && not (this.MemberCands a.T "compare_to" false).IsEmpty then
                            this.CallMember ctx a "compare_to" [b] sp
                        else
                            this.Err sp ("Operator '" + op + "' is not defined for '" + displayName a.T + "' and '" + displayName b.T + "'")
                            mk BNop TError sp

    member this.BindUnary (ctx: Ctx) (op: string) (x: Expr) (hint: ResolvedType option) (sp: SourceSpan) : BExpr =
        match op, x with
        | "-", IntLiteral (v, isp) -> this.IntConst (-v) hint sp
        | "-", FloatLiteral (v, _) -> this.Bind ctx (FloatLiteral (-v, sp)) hint
        | _ ->
        match op with
        | "!" | "not" -> mk (BNot (this.BindCond ctx x)) tBool sp
        | "^" ->
            let v = this.Coerce (this.Bind ctx x (Some tInt)) tInt
            let ctor = typeof<Index>.GetConstructor([| typeof<int>; typeof<bool> |])
            mk (BNew (Some (MNet (ctor, net typeof<Index>, [])), [v; mk (BConst (box true)) tBool sp])) (net typeof<Index>) sp
        | _ ->
            let b = this.Bind ctx x hint
            match op, b.T with
            | "+", t when isNumeric t -> b
            | "-", t when isNumeric t ->
                let t = match promote t t with Some p -> p | None -> t
                if t = tDecimal then
                    let m = typeof<decimal>.GetMethod("op_UnaryNegation")
                    mk (BCall (None, MNet (m, tDecimal, []), [b], false)) t sp
                else mk (BUnOp ("-", this.ConvNode b t)) t sp
            | "~", t when isIntegral t || isEnum t ->
                let t2 = if isEnum t then t else (match promote t t with Some p -> p | None -> t)
                mk (BUnOp ("~", this.ConvNode b t2)) t2 sp
            | _, TError -> b
            | _ ->
                match this.MemberCands b.T (op + "@") false @ this.MemberCands b.T op false with
                | [] ->
                    this.Err sp ("Operator '" + op + "' is not defined for '" + displayName b.T + "'")
                    mk BNop TError sp
                | cands -> this.CallTiers ctx [cands] (Some b) [] [] op (displayName b.T) sp

    // -----------------------------------------------------------------------
    // Lambdas and blocks
    // -----------------------------------------------------------------------

    member this.BindLambda (ctx: Ctx) (targets: DestructureTarget list) (body: Expr list) (expected: ResolvedType option)
                           (retAnnot: ResolvedType option) (isBlock: bool) (isAsync: bool) (register: bool) (sp: SourceSpan) : BExpr =
        let expPs, expRet, expRecv =
            match expected |> Option.map stripNullable with
            | Some (TFunc (ps, r, recv)) -> Some ps, Some r, recv
            | _ -> None, None, None
        let fi = FuncInfo(FMethod null, ctx.Func)
        let li = { Id = this.NewId (); Params = []; ReturnType = TError; DelegateType = TError; Body = nop sp
                   Func = fi; IsBlock = isBlock; IsAsync = isAsync }
        fi.Kind <- FLambda li
        let scope = Scope(ctx.Scope, fi, true)
        let recvLocal =
            expRecv |> Option.map (fun t ->
                let l = LocalSym("$recv", t, fi)
                fi.Locals.Add l
                l)
        let lctx = { ctx with Func = fi; Scope = scope; Loop = None
                              BreakTarget = (if isBlock then ctx.PendingBreak else None); PendingBreak = None
                              Receivers = Option.toList recvLocal @ ctx.Receivers }
        let declType (t: DestructureTarget) =
            match t with
            | BindTarget (_, a) when a <> Inferred -> Some (this.ResolveType ctx a)
            | _ -> None
        let prologue = ResizeArray<BExpr>()
        let newParam (name: string) (t: ResolvedType) =
            let l = LocalSym(name, t, fi)
            fi.Locals.Add l
            if not (name.StartsWith "$") then scope.Vars.[name] <- l
            l
        let ps =
            match expPs with
            | Some [single] when targets.Length > 1 ->
                let p = newParam "$arg" single
                prologue.Add(this.Destructure lctx targets (mk (BLocal p) single sp) true)
                [p]
            | _ ->
                let n = match expPs with Some ps -> max ps.Length 0 | None -> targets.Length
                [ for i in 0 .. n - 1 do
                    let target = if i < targets.Length then Some targets.[i] else None
                    let t =
                        match target |> Option.bind declType with
                        | Some t -> t
                        | None ->
                            match expPs with
                            | Some ps when i < ps.Length -> ps.[i]
                            | _ ->
                                let pname = match target with Some (BindTarget (n, _)) -> n | _ -> "_"
                                this.Err sp ("Cannot infer the type of block parameter '" + pname + "'; annotate it")
                                TError
                    match target with
                    | Some (BindTarget (name, _)) -> yield newParam name t
                    | Some (TupleTarget items) ->
                        let p = newParam ("$p" + string i) t
                        prologue.Add(this.Destructure lctx items (mk (BLocal p) t sp) true)
                        yield p
                    | _ -> yield newParam ("$p" + string i) t ]
        let allParams = Option.toList recvLocal @ ps
        allParams |> List.iteri (fun i p -> p.ParamIndex <- i)
        let ret =
            match retAnnot with
            | Some r -> r
            | None ->
                match expRet with
                | Some r when not (containsVars r) && not (isError r) -> r
                | _ -> TError
        let ret = match ret with TNil -> TVoid | r -> r
        fi.ReturnType <- ret
        let bodyE =
            match ret with
            | TVoid -> this.BindStmts lctx body (Some TVoid) sp
            | TError ->
                let b = this.BindStmts lctx body None sp
                if not (isError fi.ReturnType) then this.Coerce b fi.ReturnType
                else
                    fi.ReturnType <- (match b.T with TNil | TNever -> TVoid | t -> t)
                    b
            | r -> this.Coerce (this.BindStmts lctx body (Some r) sp) r
        let ret = fi.ReturnType
        // an async lambda returns a task of its written return type
        let ret, bodyE =
            if not isAsync then ret, bodyE
            else
                let taskT =
                    match ret with
                    | TVoid | TNil -> net typeof<Threading.Tasks.Task>
                    | TNet (t, [_]) when t = typedefof<Threading.Tasks.Task<_>> -> ret
                    | TNet (t, []) when t = typeof<Threading.Tasks.Task> -> ret
                    | r -> TNet (typedefof<Threading.Tasks.Task<_>>, [r])
                if taskT = ret then ret, bodyE
                else
                    fi.ReturnType <- taskT
                    taskT, this.WrapAsyncAs taskT (Some bodyE) sp
        let bodyE = if prologue.Count = 0 then bodyE else mk (BSeq (List.ofSeq prologue @ [bodyE])) bodyE.T sp
        li.Body <- bodyE
        li.ReturnType <- ret
        let dt = TFunc (ps |> List.map (fun p -> p.Type), ret, expRecv)
        li.DelegateType <- dt
        let li = { li with Params = allParams }
        fi.Kind <- FLambda li
        if register then ctx.Func.Lambdas.Add li
        mk (BLambda li) dt sp

    member this.BindBlockPass (ctx: Ctx) (bp: BlockPassExpr) (expected: ResolvedType option) (register: bool) (sp: SourceSpan) : BExpr =
        match bp with
        | PassVariable n ->
            let v = this.BindLocalRef ctx n None sp
            match expected with
            | Some t -> this.Coerce v t
            | None -> v
        | PassSymbol n ->
            this.BindLambda ctx [BindTarget ("it$", Inferred)] [Call (Some (LocalRef ("it$", sp)), n, [], [], None, sp)]
                            expected None false false register sp
        | PassMethod (recvE, n) ->
            let k = match expected with Some (TFunc (ps, _, _)) -> ps.Length | _ -> 1
            let names = [ for i in 0 .. k - 1 -> "a$" + string i ]
            let call = Call (recvE, n, [], names |> List.map (fun x -> PosArg (LocalRef (x, sp))), None, sp)
            this.BindLambda ctx (names |> List.map (fun x -> BindTarget (x, Inferred))) [call] expected None false false register sp
        | PassExpr e ->
            let v = this.Bind ctx e expected
            match expected with
            | Some t -> this.Coerce v t
            | None -> v

    // -----------------------------------------------------------------------
    // case / when, for
    // -----------------------------------------------------------------------

    member this.CaseTest (ctx: Ctx) (subj: BExpr) (p: Expr) : BExpr * ResolvedType option =
        let sp = exprSpan p
        let st = stripNullable subj.T
        match p with
        | MemberShorthand (n, _) ->
            let enumCase =
                match st with
                | TUser (u, _) when u.Kind = KEnum ->
                    u.EnumCases |> Seq.tryFind (fun (c, _) -> c = n || toSnakeCase c = n)
                    |> Option.map (fun (_, v) -> mk (BConst (Convert.ChangeType(v, u.EnumUnderlying))) st sp)
                | TUser (u, _) when u.Kind = KComplexEnum ->
                    u.Fields |> Seq.tryFind (fun f -> f.IsStatic && (f.Name = n || toSnakeCase f.Name = n))
                    |> Option.map (fun f -> this.ReadField ctx None f [] sp)
                | TNet (t, []) when t.IsEnum ->
                    Enum.GetNames(t) |> Array.tryFind (fun c -> c = n || toSnakeCase c = n)
                    |> Option.map (fun c -> mk (BConst (Convert.ChangeType(Enum.Parse(t, c), Enum.GetUnderlyingType t))) st sp)
                | _ -> None
            match enumCase with
            | Some v -> (if isValueType st then mk (BCompare ("==", this.Coerce subj st, v)) tBool sp else this.EqualsExpr ctx subj v sp), None
            | None -> this.CondOf (this.CallMember ctx subj n [] sp), None
        | RangeLiteral _ when not (isNumeric st || st = tChar) ->
            // a subject of another type (`Any`): Ruby's `===` at run time
            let r = this.Bind ctx p None
            let ce = typeof<Amethyst.Kernel>.GetMethod("CaseEquals")
            mk (BCall (None, MNet (ce, net typeof<Amethyst.Kernel>, []), [this.ConvNode r (TNullable tObject); this.ConvNode subj (TNullable tObject)], false)) tBool sp, None
        | RangeLiteral (lo, hi, excl, _) ->
            let l = this.Bind ctx lo (Some st)
            let h = this.Bind ctx hi (Some st)
            let s = this.Coerce subj st
            let tmp = this.Temp ctx st
            let read = mk (BLocal tmp) st sp
            let ge = this.BinaryOn ctx ">=" read l sp
            let le = this.BinaryOn ctx (if excl then "<" else "<=") read h sp
            mk (BLet (tmp, s, mk (BAnd (ge, le)) tBool sp)) tBool sp, None
        | NilLiteral _ -> mk (BIsNull (subj, true)) tBool sp, None
        | RegexLiteral _ ->
            let rx = this.Bind ctx p None
            this.CallMember ctx rx "is_match" [this.Coerce subj tString] sp, None
        | _ ->
            match this.TryTypeExpr ctx p with
            | Some t when (match p with LocalRef _ | ScopedRef _ | Call _ -> true | _ -> false) ->
                mk (BIsInst (subj, t)) tBool sp, Some t
            | _ ->
                let v = this.Bind ctx p (Some st)
                this.EqualsExpr ctx subj v sp, None

    member this.BindCase (ctx: Ctx) (subject: Expr option) (whens: WhenClause list) (elseB: Expr list option)
                         (expected: ResolvedType option) (sp: SourceSpan) : BExpr =
        let isVoid = expected = Some TVoid
        let hint = match expected with Some TVoid -> None | e -> e
        let setup, subjLocal, readSubj =
            match subject with
            | Some (LocalRef (n, lsp)) when (this.FindLocal ctx n).IsSome ->
                let l = (this.FindLocal ctx n).Value
                None, Some l, (fun () -> this.UseLocal ctx l lsp)
            | Some s ->
                let b = this.Bind ctx s None
                let tmp = this.Temp ctx b.T
                Some (mk (BSeq [mk (BSetLocal (tmp, b)) b.T sp]) TVoid sp), None, (fun () -> mk (BLocal tmp) b.T sp)
            | None -> None, None, (fun () -> mk BNop TError sp)
        let branches =
            whens |> List.map (fun w ->
                let wctx = this.ChildCtx ctx
                let tests =
                    w.Patterns |> List.map (fun p ->
                        match subject with
                        | Some _ -> this.CaseTest ctx (readSubj ()) p
                        | None -> this.BindCond ctx p, None)
                let cond =
                    match tests with
                    | [] -> mk (BConst (box true)) tBool w.Span
                    | (c, _) :: rest -> rest |> List.fold (fun acc (c2, _) -> mk (BOr (acc, c2)) tBool w.Span) c
                match tests, subjLocal with
                | [ (_, Some t) ], Some l -> this.Narrow wctx.Scope [l, t]
                | _ -> ()
                cond, this.BindStmts wctx w.Body (if isVoid then Some TVoid else hint) w.Span)
        let elseE =
            match elseB with
            | Some eb -> this.BindStmts (this.ChildCtx ctx) eb (if isVoid then Some TVoid else hint) sp
            | None ->
                // A case over every member of an enum needs no else branch
                let exhaustive =
                    match subject with
                    | Some _ ->
                        match stripNullable (readSubj ()).T with
                        | TUser (u, _) when u.Kind = KEnum && not u.IsFlags ->
                            let covered = whens |> List.sumBy (fun w -> w.Patterns.Length)
                            covered >= u.EnumCases.Count
                        | _ -> false
                    | None -> false
                if isVoid then nop sp
                elif exhaustive then
                    let ctor = typeof<InvalidOperationException>.GetConstructor([| typeof<string> |])
                    mk (BThrow (mk (BNew (Some (MNet (ctor, net typeof<InvalidOperationException>, [])), [mk (BConst (box "No case matched")) tString sp])) (net typeof<InvalidOperationException>) sp)) TNever sp
                else mk (BConst null) TNil sp
        let t =
            if isVoid then TVoid
            else
                match hint with
                | Some h when not (isError h) -> h
                | _ ->
                    let all = (branches |> List.map snd) @ [elseE]
                    let elseT = if elseB.IsNone && elseE.T <> TNever then None else Some elseE.T
                    let joined = (branches |> List.map (fun (_, b) -> b.T)) |> List.fold (fun acc x -> match acc with None -> Some x | Some a -> Some (this.Join a x)) None
                    match joined, elseT with
                    | Some j, Some e -> this.Join j e
                    | Some j, None -> this.Join j TNil
                    | None, Some e -> e
                    | None, None -> TNil
        let conv (b: BExpr) = if isVoid then b else this.Coerce b t
        let chain = List.foldBack (fun (c, b) acc -> mk (BIf (c, conv b, acc)) t sp) branches (conv elseE)
        match setup with
        | Some s -> mk (BSeq [s; chain]) t sp
        | None -> chain

    member this.BindFor (ctx: Ctx) (targets: DestructureTarget list) (iterable: Expr) (body: Expr list) (sp: SourceSpan) : BExpr =
        let isHat = function UnaryOp ("^", _, _) -> true | _ -> false
        match iterable with
        | RangeLiteral (lo, hi, excl, _) when not (isHat lo || isHat hi) ->
            let l = this.Bind ctx lo None
            let h = this.Bind ctx hi None
            let t =
                if l.T = tChar && h.T = tChar then tChar
                else match promote l.T h.T with Some t when isIntegral t -> t | _ -> tInt
            let name = match targets with [BindTarget (n, _)] -> n | _ -> "$i"
            let i = match this.FindLocal ctx name with
                    | Some x when x.Type = t -> x
                    | _ -> this.DeclareLocal ctx name t sp
            let hiTmp = this.Temp ctx t
            let li, lctx = this.WithLoop ctx
            let readI = mk (BLocal i) t sp
            let cond = mk (BCompare ((if excl then "<" else "<="), readI, mk (BLocal hiTmp) t sp)) tBool sp
            let one = this.ConvNode (mk (BConst (box 1)) tInt sp) (if t = tChar then tInt else t)
            let inc =
                if t = tChar then mk (BConv (mk (BBinOp ("+", mk (BConv (readI, CNumeric)) tInt sp, one)) tInt sp, CNumeric)) tChar sp
                else mk (BBinOp ("+", readI, one)) t sp
            let step = mk (BSeq [mk (BSetLocal (i, inc)) t sp]) TVoid sp
            let b = this.BindStmts lctx body (Some TVoid) sp
            mk (BSeq [ mk (BSeq [mk (BSetLocal (i, this.ConvNode l t)) t sp]) TVoid sp
                       mk (BSeq [mk (BSetLocal (hiTmp, this.ConvNode h t)) t sp]) TVoid sp
                       mk (BLoop (Some cond, b, Some step, li, true)) TVoid sp ]) TVoid sp
        | _ ->
            let it = this.Bind ctx iterable None
            match elementType (stripNullable it.T) with
            | None ->
                if not (isError it.T) then this.Err sp ("'" + displayName it.T + "' is not enumerable")
                mk BNop TError sp
            | Some et ->
                let ienum = TNet (typedefof<IEnumerable<_>>, [et])
                let ienumr = TNet (typedefof<IEnumerator<_>>, [et])
                let src = this.Coerce it ienum
                let getEnum = typedefof<IEnumerable<_>>.GetMethod("GetEnumerator")
                let en = this.Temp ctx ienumr
                let readEn = mk (BLocal en) ienumr sp
                let moveNext = typeof<Collections.IEnumerator>.GetMethod("MoveNext")
                let current = typedefof<IEnumerator<_>>.GetProperty("Current").GetGetMethod()
                let li, lctx = this.WithLoop ctx
                let cond = mk (BCall (Some (this.Retype readEn (net typeof<Collections.IEnumerator>)),
                                      MNet (moveNext, net typeof<Collections.IEnumerator>, []), [], true)) tBool sp
                let cur = mk (BCall (Some readEn, MNet (current, ienumr, []), [], true)) et sp
                let assign =
                    match targets with
                    | [t] -> this.AssignTo lctx t cur false
                    | _ -> this.Destructure lctx targets cur false
                let b = this.BindStmts lctx body (Some TVoid) sp
                mk (BSeq [ mk (BSeq [mk (BSetLocal (en, mk (BCall (Some src, MNet (getEnum, ienum, []), [], true)) ienumr sp)) ienumr sp]) TVoid sp
                           mk (BLoop (Some cond, mk (BSeq [assign; b]) TVoid sp, None, li, true)) TVoid sp ]) TVoid sp

    // -----------------------------------------------------------------------
    // Exceptions
    // -----------------------------------------------------------------------

    member this.BindRaise (ctx: Ctx) (exn: Expr) (sp: SourceSpan) : BExpr =
        match exn with
        | NilLiteral _ -> mk BRethrow TNever sp
        | _ ->
            let b = this.Bind ctx exn None
            match b.T with
            | TError -> mk (BThrow b) TNever sp
            | t when t = tString ->
                let ctor = typeof<Amethyst.Runtime.RuntimeException>.GetConstructor([| typeof<string> |])
                let rt = net typeof<Amethyst.Runtime.RuntimeException>
                mk (BThrow (mk (BNew (Some (MNet (ctor, rt, [])), [b])) rt sp)) TNever sp
            | t when (this.ConvCost t tException).IsSome -> mk (BThrow (this.Coerce b tException)) TNever sp
            | t ->
                this.Err sp ("Only exceptions and strings can be raised, not '" + displayName t + "'")
                mk BNop TNever sp

    static member ContainsRetry (exprs: Expr list) : bool =
        exprs |> List.exists (fun e ->
            match e with
            | Retry _ -> true
            | PostfixIf (b, _, _) | PostfixUnless (b, _, _) -> Binder.ContainsRetry [b]
            | If (_, t, elifs, e, _) -> Binder.ContainsRetry t || elifs |> List.exists (snd >> Binder.ContainsRetry) || (e |> Option.exists Binder.ContainsRetry)
            | Unless (_, b, e, _) -> Binder.ContainsRetry b || (e |> Option.exists Binder.ContainsRetry)
            | Case (_, ws, e, _) -> ws |> List.exists (fun w -> Binder.ContainsRetry w.Body) || (e |> Option.exists Binder.ContainsRetry)
            | _ -> false)

    member this.BindTry (ctx: Ctx) (body: Expr list) (rescues: RescueClause list) (elseB: Expr list option)
                        (ensureB: Expr list option) (expected: ResolvedType option) (sp: SourceSpan) : BExpr =
        let isVoid = expected = Some TVoid
        let hint = match expected with Some TVoid -> None | e -> e
        let valueExp = if isVoid then Some TVoid else hint
        let bodyE = this.BindStmts (this.ChildCtx ctx) body (if elseB.IsSome then Some TVoid else valueExp) sp
        let elseE = elseB |> Option.map (fun eb -> this.BindStmts (this.ChildCtx ctx) eb valueExp sp)
        let catches =
            rescues |> List.map (fun r ->
                let et = match r.ExceptionType with Some t -> this.ResolveType ctx t | None -> tException
                let rctx = this.ChildCtx ctx
                let binding =
                    match r.Binding with
                    | Some n -> this.DeclareLocal rctx n et r.Span
                    | None -> this.Temp rctx et
                { ExnType = et; Binding = binding; Body = this.BindStmts rctx r.Body valueExp r.Span })
        let ensure = ensureB |> Option.map (fun eb -> this.BindStmts (this.ChildCtx ctx) eb (Some TVoid) sp)
        let retry = rescues |> List.exists (fun r -> Binder.ContainsRetry r.Body)
        let mainE = match elseE with Some e -> e | None -> bodyE
        let t =
            if isVoid then TVoid
            else
                match hint with
                | Some h when not (isError h) -> h
                | _ -> catches |> List.fold (fun acc c -> this.Join acc c.Body.T) mainE.T
        let conv (b: BExpr) = if isVoid then b else this.Coerce b t
        let bodyE, elseE =
            match elseE with
            | Some e -> bodyE, Some (conv e)
            | None -> conv bodyE, None
        mk (BTry (bodyE, catches |> List.map (fun c -> { c with Body = conv c.Body }), elseE, ensure, retry)) t sp

    // -----------------------------------------------------------------------
    // Method bodies
    // -----------------------------------------------------------------------

    member this.BindMethod (ms: MethodSym) =
        if ms.BindState = 0 then
            ms.BindState <- 1
            try
                match ms.Decl with
                | Some d when d.Body.IsNone -> ()
                | _ -> this.BindMethodBody ms
            finally
                ms.BindState <- 2

    member this.BindMethodBody (ms: MethodSym) =
        let owner = ms.Owner
        let fi = FuncInfo(FMethod ms, null)
        let hasSelf = not ms.IsStatic || ms.ExtensionOf.IsSome
        let selfT = match ms.ExtensionOf with Some t -> t | None -> this.SelfTypeOf owner
        if hasSelf then
            let s = LocalSym("self", selfT, fi)
            s.IsSelf <- true
            s.ParamIndex <- 0
            fi.Self <- s
        let scope = Scope(null, fi, true)
        let ctx = { Func = fi; Method = ms; Type = owner; TypeEnv = ms.TypeEnv; Scope = scope; Loop = None; BreakTarget = None
                    Receivers = []; IsStatic = not hasSelf; Namespace = owner.Namespace; SelfType = selfT; PendingBreak = None }
        let offset = if hasSelf then 1 else 0
        let paramLocals =
            ms.Params |> List.mapi (fun i p ->
                let t = if isError p.Type then tObject else p.Type
                let l = LocalSym(p.Name, t, fi)
                l.ParamIndex <- i + offset
                fi.Locals.Add l
                scope.Vars.[p.Name] <- l
                l)
        let written =
            if ms.IsAsync then
                match ms.ReturnType with
                | TNet (task, [t]) when task = typedefof<Threading.Tasks.Task<_>> -> t
                | TNet (task, []) when task = typeof<Threading.Tasks.Task> -> TVoid
                | t -> t
            else ms.ReturnType
        fi.ReturnType <- (if ms.ReturnInferred then TError else match written with TNil -> TVoid | t -> t)
        let sp = ms.Span
        let prologue = ResizeArray<BExpr>()
        if ms.IsCtor then
            let self = mk (BLocal fi.Self) selfT sp
            let args = owner.GenericParams |> List.map TParam
            for f in List.ofSeq owner.Fields do
                match f.Initializer with
                | Some init when not f.IsStatic ->
                    let v = this.Bind ctx init (if isError f.Type then None else Some f.Type)
                    if isError f.Type then f.Type <- v.T
                    prologue.Add(mk (BSetField (Some self, FUser (f, args), this.Coerce v f.Type)) TVoid sp)
                | _ -> ()
            let callsSuper =
                match ms.Decl with
                | Some { Body = Some stmts } ->
                    stmts |> List.exists (function Call (Some (SuperRef _), "initialize", _, _, _, _) -> true | _ -> false)
                | _ -> false
            if (owner.Kind = KClass || owner.Kind = KComplexEnum) && not callsSuper then
                let forward = ms.Implements |> Seq.tryHead
                match forward with
                | Some mref when ms.Decl.IsNone ->
                    prologue.Add(mk (BBaseCall (mref, paramLocals |> List.map (fun l -> mk (BLocal l) l.Type sp))) TVoid sp)
                | _ -> prologue.Add(this.BaseCtorCall ctx [] sp)
            for p, l in List.zip ms.Params paramLocals do
                if p.IvarShorthand then
                    match this.FieldIn (TUser (owner, args)) p.Name false with
                    | Some (f, fargs) ->
                        if isError f.Type then f.Type <- l.Type
                        prologue.Add(mk (BSetField (Some self, FUser (f, fargs), this.Coerce (mk (BLocal l) l.Type sp) f.Type)) TVoid sp)
                    | None -> ()
        let expected =
            if ms.IsCtor || written = TVoid || written = TNil then Some TVoid
            elif ms.ReturnInferred then None
            else Some written
        let body =
            match ms.Decl with
            | Some { Body = Some stmts } -> this.BindStmts ctx stmts expected sp
            | _ -> nop sp
        let body =
            if ms.ReturnInferred then
                let t = if not (isError fi.ReturnType) then fi.ReturnType else body.T
                let t = match t with TNever -> TVoid | t -> t
                ms.ReturnType <- (if ms.IsAsync then (match t with TVoid | TNil -> net typeof<Threading.Tasks.Task> | t -> TNet (typedefof<Threading.Tasks.Task<_>>, [t])) else t)
                fi.ReturnType <- (match t with TNil -> TVoid | t -> t)
                if fi.ReturnType = TVoid then body else this.Coerce body fi.ReturnType
            else
                match expected with
                | Some TVoid -> body
                | Some t -> this.Coerce body t
                | None -> body
        let body =
            if ms.IsAsync then
                fi.ReturnType <- ms.ReturnType
                this.WrapAsync ms (Some body) sp
            else body
        let full =
            if prologue.Count = 0 then body
            else mk (BSeq (List.ofSeq prologue @ [body])) body.T sp
        ms.Body <- box { Func = fi; Body = full }

    // -----------------------------------------------------------------------
    // Driver
    // -----------------------------------------------------------------------

    member this.Run () : CheckResult =
        this.Collect "" program.Declarations
        this.Headers ()
        this.Members ()
        // Complex enum cases are static fields constructed in the static constructor
        for u in List.ofSeq types do
            if u.Kind = KComplexEnum then
                for name, args in u.ComplexCases do
                    let sp = u.Span
                    let init = Call (Some (LocalRef (u.Name, sp)), "new", [], args |> List.map PosArg, None, sp)
                    u.Fields.Add { Name = name; ILName = name; Type = TUser (u, []); Owner = u; IsStatic = true; IsConst = true
                                   Initializer = Some init; Visibility = Public; Attributes = [] }
        this.FinishTypes ()
        for u in List.ofSeq types do
            for m in List.ofSeq u.Methods do
                if m.IsCtor then this.BindMethod m
        for u in List.ofSeq types do
            for m in List.ofSeq u.Methods do
                if not m.IsStructuralTemplate then this.BindMethod m
        // Structural templates live on only as their specialisations
        for u in List.ofSeq types do
            u.Methods.RemoveAll(fun m -> m.IsStructuralTemplate) |> ignore
        for u in List.ofSeq types do
            for f in List.ofSeq u.Fields do
                if f.IsStatic then this.EnsureStaticField f
        // Entry point: top-level statements, then `main`
        let mainMethod =
            modules.Values |> Seq.collect (fun m -> m.Methods) |> Seq.tryFind (fun m -> m.Name = "main" && m.Params.IsEmpty)
        if topStatements.Count > 0 then
            let ns = snd topStatements.[0]
            let md = this.ModuleFor ns
            let sp = exprSpan (fst topStatements.[0])
            let stmts = (topStatements |> Seq.map fst |> List.ofSeq)
                        @ (match mainMethod with Some _ -> [Call (None, "main", [], [], None, sp)] | None -> [])
            let def = { Name = "__script"; TypeParams = []; Params = []; ReturnType = Named ("Void", []); Body = Some stmts
                        IsStatic = true; IsAsync = false; IsAbstract = false; Visibility = Private; Attributes = []; Span = sp }
            let ms = this.DeclareMethod md Map.empty def Private
            ms.ILName <- "Main"
            md.Methods.Add ms
            this.BindMethod ms
            entryPoint <- Some ms
        else
            match mainMethod with
            | Some m -> entryPoint <- Some m
            | None -> ()
        for kv in List.ofSeq staticInits do kv.Key.Methods.Add kv.Value
        let attrs = Dictionary<obj, AttrData list>(HashIdentity.Reference)
        let resolveAll (key: obj) (owner: UserType) (list: Attribute list) =
            // `@[Property]` and `@[Alias]` are read by the compiler (a method exposed as a property), not emitted
            let r = list |> List.filter (fun a -> a.Name <> "Property" && a.Name <> "Alias") |> List.choose (this.ResolveAttribute owner)
            if not r.IsEmpty then attrs.[key] <- r
        for u in List.ofSeq types do
            resolveAll u u u.Attributes
            for m in u.Methods do resolveAll m u m.Attributes
            for p in u.Properties do resolveAll p u p.Attributes
            for f in u.Fields do resolveAll f u f.Attributes
        { Diagnostics = List.ofSeq diags; Types = List.ofSeq types; EntryPoint = entryPoint; Attributes = attrs }

    /// The constant an attribute argument evaluates to.
    member this.AttrConst (e: BExpr) : obj option =
        match e.K with
        | BConst v -> Some v
        | BSymbol n -> Some (box n)
        | BTypeOf t -> Some (box t)
        | BConv (x, _) -> this.AttrConst x
        | BUnOp ("-", x) ->
            match this.AttrConst x with
            | Some (:? int as i) -> Some (box (-i))
            | Some (:? int64 as i) -> Some (box (-i))
            | Some (:? double as d) -> Some (box (-d))
            | _ -> None
        | _ -> None

    member this.ResolveAttribute (owner: UserType) (a: Attribute) : AttrData option =
        let ns = owner.Namespace
        let find (n: string) =
            match this.FindUserType ns n with
            | Some u -> Some (TUser (u, []))
            | None -> this.FindNetType ns n 0 |> Option.map (fun t -> net t)
        let path = a.Name.Replace("::", ".")
        let t =
            let last = a.Name.Split([| "::" |], StringSplitOptions.None) |> Array.last
            if a.Name.Contains "::" then
                let parts = a.Name.Split([| "::" |], StringSplitOptions.None) |> List.ofArray
                let withSuffix = (List.take (parts.Length - 1) parts) @ [last + "Attribute"]
                match this.Quietly (fun () -> this.ResolvePath ns withSuffix []) with
                | Some t, _ -> Some t
                | _ -> fst (this.Quietly (fun () -> this.ResolvePath ns parts []))
            else
                match find (last + "Attribute") with
                | Some t -> Some t
                | None -> find last
        ignore path
        match t with
        | None ->
            this.Err a.Span ("Unknown attribute '" + a.Name + "'")
            None
        | Some t ->
            let fi = FuncInfo(FMethod (MethodSym("<attribute>", owner)), null)
            let ctx = { Func = fi; Method = null; Type = owner; TypeEnv = Map.empty; Scope = Scope(null, fi, true); Loop = None
                        BreakTarget = None; Receivers = []; IsStatic = true; Namespace = ns; SelfType = TUser (owner, [])
                        PendingBreak = None }
            // Named arguments go to the constructor's keyword parameters when it has them, else to properties
            let attempt (named: (string * Expr) list) =
                let args = (a.Args |> List.map PosArg) @ (named |> List.map KwArg)
                match this.Quietly (fun () -> this.NewObject ctx t (this.ArgSpecs ctx args None) [] false a.Span) with
                | { K = BNew (Some m, bargs) }, false -> Some (m, bargs)
                | _ -> None
            let ctorCall, props =
                match attempt a.NamedArgs with
                | Some r -> Some r, []
                | None -> attempt [], a.NamedArgs
            match ctorCall with
            | None ->
                // report the real error
                this.NewObject ctx t (this.ArgSpecs ctx ((a.Args |> List.map PosArg) @ (a.NamedArgs |> List.map KwArg)) None) [] false a.Span |> ignore
                None
            | Some (m, bargs) ->
                let ptypes =
                    match m with
                    | MUser (ms, _, _) -> ms.Params |> List.map (fun p -> p.Type)
                    | MNet (mb, _, _) -> mb.GetParameters() |> Array.map (fun p -> fromClrClosed p.ParameterType) |> List.ofArray
                let args =
                    List.zip ptypes bargs |> List.choose (fun (pt, b) ->
                        match this.AttrConst b with
                        | Some v -> Some (pt, v)
                        | None ->
                            this.Err a.Span "Attribute arguments must be constants"
                            None)
                let named =
                    props |> List.choose (fun (n, e) ->
                        let pascal = toPascalCase n
                        let target =
                            match t with
                            | TUser (u, _) ->
                                u.Properties |> Seq.tryFind (fun p -> p.Name = n) |> Option.map (fun p -> p.ILName, false, p.Type)
                            | TNet (ty, _) ->
                                match ty.GetProperty(pascal) with
                                | null ->
                                    match ty.GetField(pascal) with
                                    | null -> None
                                    | f -> Some (f.Name, true, fromClrClosed f.FieldType)
                                | p -> Some (p.Name, false, fromClrClosed p.PropertyType)
                            | _ -> None
                        match target with
                        | None ->
                            this.Err a.Span ("Attribute '" + a.Name + "' has no property '" + n + "'")
                            None
                        | Some (il, isField, pt) ->
                            let b = this.Coerce (this.Bind ctx e (Some pt)) pt
                            match this.AttrConst b with
                            | Some v -> Some (il, isField, pt, v)
                            | None ->
                                this.Err a.Span "Attribute arguments must be constants"
                                None)
                Some { Ctor = m; AttrType = t; Args = args; Named = named }

/// Type-checks a program, producing the bound tree for every method.
let check (program: Program) (nullSafety: bool) : CheckResult =
    Binder(program, nullSafety).Run()
