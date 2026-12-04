module Amethyst.Compiler.Emitter.IlEmitter

open System
open System.Collections.Generic
open Mono.Cecil
open Mono.Cecil.Cil
open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.CompilerOptions
open Amethyst.Compiler.Parser.Ast
open Amethyst.Compiler.TypeChecker.Types
open Amethyst.Compiler.TypeChecker.Bound
open Amethyst.Compiler.TypeChecker.NetInterop
open Amethyst.Compiler.TypeChecker.TypeChecker
open Amethyst.Compiler.Emitter.EmitError

// ---------------------------------------------------------------------------
// IL emitter
//
// Translates the bound tree into IL with Mono.Cecil. Every typing decision was
// made by the checker; this pass only lays out types, methods and closures.
//
// Closures: a function (method or lambda) whose locals are captured, or that
// creates lambdas, gets an environment class nested in the declaring type. The
// function's captured locals live in fields of its environment; each lambda is
// an instance method of the environment of the function it appears in, and an
// environment links to the one of the enclosing function through `$parent`.
// ---------------------------------------------------------------------------

type EmitResult = {
    Assembly    : AssemblyDefinition
    Diagnostics : Diagnostic list
}

exception EmitFailure of EmitError

type private EnvInfo = {
    Def : TypeDefinition
    Fields : Dictionary<LocalSym, FieldDefinition>
    Parent : FieldDefinition option
    /// The environment's own copies of the root method's generic parameters
    Generics : GenericParam list
}

type private FnCtx = {
    Func : FuncInfo
    Method : MethodDefinition
    IL : ILProcessor
    Locals : Dictionary<LocalSym, VariableDefinition>
    Env : VariableDefinition option
    RetLocal : VariableDefinition option
    RetLabel : Instruction
    Loops : Dictionary<int, Instruction * Instruction>
    mutable RetryLabels : Instruction list
    /// Generic parameter mapping in force (environment methods use their own copies)
    GM : GenericParam -> TypeReference
    /// The generic parameters environment classes of this method carry
    RootGenerics : GenericParam list
    Owner : TypeDefinition
    IsLambda : bool
    SelfIsStructRef : bool
}

let private isVoidLike (t: ResolvedType) = match t with TVoid | TNever -> true | _ -> false

let private funcAsNet (t: ResolvedType) =
    match t with
    | TFunc (ps, r, recv) ->
        let all = Option.toList recv @ ps
        match r with
        | TVoid | TNil -> if all.IsEmpty then TNet (typeof<Action>, []) else TNet (actionDef all.Length, all)
        | _ -> TNet (funcDef all.Length, all @ [r])
    | t -> t

type private Emitter(check: CheckResult, options: CompilerOptions) =
    let diags = ResizeArray<Diagnostic>()
    let hasEntry = check.EntryPoint.IsSome
    let asmName = AssemblyNameDefinition(options.AssemblyName, Version(0, 1, 0, 0))
    let asm = AssemblyDefinition.CreateAssembly(asmName, options.AssemblyName + ".dll", (if hasEntry then ModuleKind.Console else ModuleKind.Dll))
    let md = asm.MainModule
    let typeDefs = Dictionary<UserType, TypeDefinition>(HashIdentity.Reference)
    let methodDefs = Dictionary<MethodSym, MethodDefinition>(HashIdentity.Reference)
    let fieldDefs = Dictionary<FieldSym, FieldDefinition>(HashIdentity.Reference)
    let declGps = Dictionary<GenericParam, GenericParameter>(HashIdentity.Reference)
    let envs = Dictionary<FuncInfo, EnvInfo>(HashIdentity.Reference)
    let lambdaDefs = Dictionary<int, MethodDefinition>()
    let mutable envCounter = 0

    member _.Asm = asm
    member _.Diags = diags

    member _.Fail (e: EmitError) = raise (EmitFailure e)

    member this.Imp (t: Type) : TypeReference = md.ImportReference(t)

    // --- attribute classes store symbols as strings ---

    member this.IsAttrClass (u: UserType) : bool =
        let rec walk (b: ResolvedType option) =
            match b with
            | Some (TUser (bu, _)) -> walk bu.BaseType
            | Some (TNet (t, _)) -> typeof<System.Attribute>.IsAssignableFrom t
            | _ -> false
        not (isNull u) && walk u.BaseType

    static member IsSymbolType (t: ResolvedType) =
        match stripNullable t with
        | TNet (s, []) -> s = typeof<Amethyst.Runtime.Symbol>
        | _ -> false

    /// The type a member of `u` has in IL.
    member this.Repr (u: UserType) (t: ResolvedType) =
        if Emitter.IsSymbolType t && this.IsAttrClass u then tString else t

    member this.SymbolToName (il: ILProcessor) =
        il.Emit(OpCodes.Call, md.ImportReference(typeof<Amethyst.Runtime.Symbol>.GetMethod("NameOf")))

    member this.NameToSymbol (il: ILProcessor) =
        il.Emit(OpCodes.Call, md.ImportReference(typeof<Amethyst.Runtime.Symbol>.GetMethod("FromName")))

    /// Whether parameter `i` of a method of an attribute class holds a symbol as a string.
    member this.ParamIsSymbolName (ms: MethodSym) (i: int) =
        this.IsAttrClass ms.Owner && i >= 0 && i < ms.Params.Length && Emitter.IsSymbolType ms.Params.[i].Type

    /// Arguments to a method of an attribute class pass symbols as names.
    member this.ReprArgs (m: MethodRef) (args: BExpr list) : BExpr list =
        match m with
        | MUser (ms, _, _) when this.IsAttrClass ms.Owner ->
            let nameOf = typeof<Amethyst.Runtime.Symbol>.GetMethod("NameOf")
            args |> List.mapi (fun i a ->
                if this.ParamIsSymbolName ms i then
                    { K = BCall (None, MNet (nameOf, net typeof<Amethyst.Runtime.Symbol>, []), [a], false); T = TNullable tString; Span = a.Span }
                else a)
        | _ -> args

    member this.ReturnsSymbolName (m: MethodRef) =
        match m with
        | MUser (ms, _, _) -> Emitter.IsSymbolType ms.ReturnType && this.IsAttrClass ms.Owner
        | _ -> false

    /// The method a parameter local belongs to, and its index, when it holds a symbol as a name.
    member this.ParamLocalIsSymbolName (l: LocalSym) =
        l.ParamIndex >= 0 && not (isNull l.Owner) &&
        match l.Owner.Kind with
        | FMethod ms -> this.ParamIsSymbolName ms (if ms.IsStatic then l.ParamIndex else l.ParamIndex - 1)
        | _ -> false

    member this.FieldIsSymbolName (fr: FieldRef) =
        match fr with
        | FUser (f, _) -> Emitter.IsSymbolType f.Type && this.IsAttrClass f.Owner
        | _ -> false

    member this.DeclGM (p: GenericParam) : TypeReference =
        match declGps.TryGetValue p with
        | true, g -> g :> TypeReference
        | _ -> this.Fail (Unsupported ("Generic parameter '" + p.Name + "' outside its declaration", zeroSpan ""))

    // -----------------------------------------------------------------------
    // Types
    // -----------------------------------------------------------------------

    member this.TypeRef (gm: GenericParam -> TypeReference) (t: ResolvedType) : TypeReference =
        let recur = this.TypeRef gm
        match t with
        | TNet (ty, []) -> this.Canon (this.Imp ty)
        | TNet (def, args) ->
            let git = GenericInstanceType(this.Imp def)
            for a in args do git.GenericArguments.Add(recur a)
            git :> TypeReference
        | TUser (u, []) -> typeDefs.[u] :> TypeReference
        | TUser (u, args) ->
            let git = GenericInstanceType(typeDefs.[u])
            for a in args do git.GenericArguments.Add(recur a)
            git :> TypeReference
        | TParam p -> gm p
        | TFunc _ -> recur (funcAsNet t)
        | TNullable inner ->
            if isValueType inner then
                let git = GenericInstanceType(this.Imp typedefof<Nullable<_>>)
                git.GenericArguments.Add(recur inner)
                git :> TypeReference
            else recur inner
        | TArr e -> ArrayType(recur e) :> TypeReference
        | TNil | TError -> this.Imp typeof<obj>
        | TVoid | TNever -> this.Imp typeof<Void>
        | TVar _ -> this.Fail (Unsupported ("An uninferred type variable", zeroSpan ""))

    /// Rehosts a method reference on a generic instance of its declaring type.
    member this.Rehost (m: MethodReference) (declaring: TypeReference) : MethodReference =
        let r = MethodReference(m.Name, m.ReturnType, declaring)
        r.HasThis <- m.HasThis
        r.ExplicitThis <- m.ExplicitThis
        r.CallingConvention <- m.CallingConvention
        for p in m.Parameters do r.Parameters.Add(ParameterDefinition(p.ParameterType))
        for g in m.GenericParameters do r.GenericParameters.Add(GenericParameter(g.Name, r))
        r

    member this.WithMethodArgs (gm: GenericParam -> TypeReference) (r: MethodReference) (margs: ResolvedType list) : MethodReference =
        if margs.IsEmpty then r
        else
            let gim = GenericInstanceMethod(r)
            for a in margs do gim.GenericArguments.Add(this.TypeRef gm a)
            gim :> MethodReference

    member this.MethodRef (gm: GenericParam -> TypeReference) (mref: MethodRef) : MethodReference =
        match mref with
        | MNet (m, declType, margs) ->
            let imported = md.ImportReference(m)
            let baseRef =
                match declType with
                | TNet (_, args) when not args.IsEmpty -> this.Rehost imported (this.TypeRef gm declType)
                | _ -> imported
            this.WithMethodArgs gm baseRef margs
        | MUser (ms, declArgs, margs) ->
            let mdef =
                match methodDefs.TryGetValue ms with
                | true, d -> d
                | _ -> this.Fail (Unsupported ("A reference to '" + ms.Name + "' (no definition)", ms.Span))
            let owner = ms.Owner
            let baseRef =
                if owner.GenericParams.IsEmpty then mdef :> MethodReference
                else
                    let args = if declArgs.IsEmpty then owner.GenericParams |> List.map TParam else declArgs
                    this.Rehost mdef (this.TypeRef gm (TUser (owner, args)))
            this.WithMethodArgs gm baseRef margs

    member this.FieldRef (gm: GenericParam -> TypeReference) (fr: FieldRef) : FieldReference =
        match fr with
        | FNet (fi, declType) ->
            let imported = md.ImportReference(fi)
            match declType with
            | TNet (_, args) when not args.IsEmpty ->
                let fdef = fi.Module.ResolveField(fi.MetadataToken)
                let openRef = md.ImportReference(fdef)
                FieldReference(openRef.Name, openRef.FieldType, this.TypeRef gm declType)
            | _ -> imported
        | FUser (f, args) ->
            let fdef = fieldDefs.[f]
            if f.Owner.GenericParams.IsEmpty then fdef :> FieldReference
            else
                let args = if args.IsEmpty then f.Owner.GenericParams |> List.map TParam else args
                FieldReference(fdef.Name, fdef.FieldType, this.TypeRef gm (TUser (f.Owner, args)))

    // -----------------------------------------------------------------------
    // Declarations
    // -----------------------------------------------------------------------

    member this.AddGenericParams (owner: IGenericParameterProvider) (gps: GenericParam list) =
        for g in gps do
            let gp = GenericParameter(g.Name, owner)
            owner.GenericParameters.Add gp
            declGps.[g] <- gp
        for g in gps do
            let gp = declGps.[g]
            if List.contains "class" g.Kinds then gp.Attributes <- gp.Attributes ||| GenericParameterAttributes.ReferenceTypeConstraint
            if List.contains "struct" g.Kinds then
                gp.Attributes <- gp.Attributes ||| GenericParameterAttributes.NotNullableValueTypeConstraint ||| GenericParameterAttributes.DefaultConstructorConstraint
                gp.Constraints.Add(GenericParameterConstraint(this.Imp typeof<ValueType>))
            if List.contains "new" g.Kinds then gp.Attributes <- gp.Attributes ||| GenericParameterAttributes.DefaultConstructorConstraint

    member this.AddConstraints (gps: GenericParam list) =
        for g in gps do
            let gp = declGps.[g]
            for b in g.Bounds do
                if b <> tObject then gp.Constraints.Add(GenericParameterConstraint(this.TypeRef this.DeclGM b))

    member this.Visibility (v: Visibility) : MethodAttributes =
        match v with
        | Public -> MethodAttributes.Public
        | Private -> MethodAttributes.Assembly
        | Protected -> MethodAttributes.Family
        | Internal -> MethodAttributes.Assembly

    member this.DeclareTypes () =
        for u in check.Types do
            let attrs =
                match u.Kind with
                | KClass ->
                    TypeAttributes.Class ||| TypeAttributes.BeforeFieldInit
                    ||| (if u.IsAbstract || u.Methods |> Seq.exists (fun m -> m.IsAbstract && not m.IsStatic) then TypeAttributes.Abstract else TypeAttributes.Class)
                | KStruct -> TypeAttributes.SequentialLayout ||| TypeAttributes.Sealed ||| TypeAttributes.BeforeFieldInit
                | KEnum -> TypeAttributes.Sealed
                | KComplexEnum -> TypeAttributes.Sealed ||| TypeAttributes.BeforeFieldInit
                | KProtocol -> TypeAttributes.Interface ||| TypeAttributes.Abstract
                | KMixin | KModule -> TypeAttributes.Abstract ||| TypeAttributes.Sealed ||| TypeAttributes.BeforeFieldInit
            let vis = if u.Visibility = Private || u.Visibility = Internal then TypeAttributes.NotPublic else TypeAttributes.Public
            let name = if u.Kind = KProtocol then "I" + u.Name else u.Name
            let name = if u.GenericParams.IsEmpty then name else name + "`" + string u.GenericParams.Length
            let td = TypeDefinition(u.Namespace, name, attrs ||| vis)
            md.Types.Add td
            typeDefs.[u] <- td
            this.AddGenericParams td u.GenericParams
        for u in check.Types do
            let td = typeDefs.[u]
            this.AddConstraints u.GenericParams
            td.BaseType <-
                match u.Kind with
                | KProtocol -> null
                | KStruct -> this.Imp typeof<ValueType>
                | KEnum -> this.Imp typeof<Enum>
                | _ ->
                    match u.BaseType with
                    | Some b -> this.TypeRef this.DeclGM b
                    | None -> this.Imp typeof<obj>
            for i in u.Interfaces |> List.distinct do
                td.Interfaces.Add(InterfaceImplementation(this.TypeRef this.DeclGM i))
            if u.Kind = KEnum then
                let ut = this.Imp u.EnumUnderlying
                td.Fields.Add(FieldDefinition("value__", FieldAttributes.Public ||| FieldAttributes.SpecialName ||| FieldAttributes.RTSpecialName, ut))
                for name, v in u.EnumCases do
                    let f = FieldDefinition(name, FieldAttributes.Public ||| FieldAttributes.Static ||| FieldAttributes.Literal ||| FieldAttributes.HasDefault, td)
                    f.Constant <- Convert.ChangeType(v, u.EnumUnderlying)
                    td.Fields.Add f
                if u.IsFlags || u.Attributes |> List.exists (fun a -> a.Name = "Flags") then
                    td.CustomAttributes.Add(CustomAttribute(md.ImportReference(typeof<FlagsAttribute>.GetConstructor([||]))))

    member this.DeclareMembers () =
        for u in check.Types do
            let td = typeDefs.[u]
            for f in u.Fields do
                let attrs =
                    (if f.IsStatic then FieldAttributes.Static else FieldAttributes.Private)
                    ||| (if f.IsStatic && f.IsConst then FieldAttributes.Public ||| FieldAttributes.InitOnly
                         elif f.IsStatic then FieldAttributes.Assembly
                         else FieldAttributes.Assembly)
                let attrs = if f.IsStatic then attrs &&& ~~~FieldAttributes.Private else attrs &&& ~~~FieldAttributes.Private
                let fd = FieldDefinition(f.ILName, attrs, this.TypeRef this.DeclGM (this.Repr u f.Type))
                td.Fields.Add fd
                fieldDefs.[f] <- fd
            for ms in u.Methods do
                let isIface = u.Kind = KProtocol
                let isStatic = ms.IsStatic
                let mutable attrs = this.Visibility ms.Visibility ||| MethodAttributes.HideBySig
                if isIface && not isStatic then attrs <- MethodAttributes.Public ||| MethodAttributes.HideBySig
                if ms.IsCtor then attrs <- attrs ||| MethodAttributes.SpecialName ||| MethodAttributes.RTSpecialName
                if ms.ILName = ".cctor" then
                    attrs <- MethodAttributes.Private ||| MethodAttributes.HideBySig ||| MethodAttributes.SpecialName ||| MethodAttributes.RTSpecialName
                if isStatic then attrs <- attrs ||| MethodAttributes.Static
                match ms.Kind with
                | MkGetter _ | MkSetter _ -> attrs <- attrs ||| MethodAttributes.SpecialName
                | _ -> ()
                if not isStatic && not ms.IsCtor then
                    if isIface then
                        attrs <- attrs ||| MethodAttributes.Virtual ||| MethodAttributes.NewSlot
                        if ms.IsAbstract then attrs <- attrs ||| MethodAttributes.Abstract
                    elif ms.IsVirtual || ms.IsAbstract then
                        attrs <- attrs ||| MethodAttributes.Virtual
                        let overridesClass =
                            ms.Implements |> Seq.exists (fun r ->
                                match r with
                                | MUser (b, _, _) -> b.Owner.Kind <> KProtocol
                                | MNet (b, _, _) -> not b.DeclaringType.IsInterface)
                        if not overridesClass then attrs <- attrs ||| MethodAttributes.NewSlot
                        if ms.IsAbstract then attrs <- attrs ||| MethodAttributes.Abstract
                        if u.Kind = KStruct then attrs <- attrs ||| MethodAttributes.Final
                let mdef = MethodDefinition(ms.ILName, attrs, this.Imp typeof<Void>)
                td.Methods.Add mdef
                methodDefs.[ms] <- mdef
                this.AddGenericParams mdef ms.GenericParams
                this.AddConstraints ms.GenericParams
                let ret = this.Repr u ms.ReturnType
                mdef.ReturnType <- (match ret with TNil | TVoid | TNever | TError when not ms.ReturnInferred || true -> (if ret = TError then this.Imp typeof<obj> else this.Imp typeof<Void>) | t -> this.TypeRef this.DeclGM t)
                match ms.ExtensionOf with
                | Some t when ms.IsStatic -> mdef.Parameters.Add(ParameterDefinition("self", ParameterAttributes.None, this.TypeRef this.DeclGM t))
                | _ -> ()
                for p in ms.Params do
                    let pt = if isError p.Type then tObject else this.Repr u p.Type
                    mdef.Parameters.Add(ParameterDefinition(p.Name, ParameterAttributes.None, this.TypeRef this.DeclGM pt))
            for p in u.Properties do
                let pd = PropertyDefinition(p.ILName, PropertyAttributes.None, this.TypeRef this.DeclGM (this.Repr u p.Type))
                if not (isNull p.Getter) && methodDefs.ContainsKey p.Getter then pd.GetMethod <- methodDefs.[p.Getter]
                if not (isNull p.Setter) && methodDefs.ContainsKey p.Setter then pd.SetMethod <- methodDefs.[p.Setter]
                if not (isNull pd.GetMethod) || not (isNull pd.SetMethod) then td.Properties.Add pd

    // -----------------------------------------------------------------------
    // Environments (closures)
    // -----------------------------------------------------------------------

    member this.NeedsEnv (f: FuncInfo) =
        f.Lambdas.Count > 0 || f.Locals |> Seq.exists (fun l -> l.IsCaptured) || (not (isNull f.Self) && f.Self.IsCaptured)

    member this.EnvTypeRef (ctx: FnCtx) (env: EnvInfo) : TypeReference =
        if env.Generics.IsEmpty then env.Def :> TypeReference
        else
            let git = GenericInstanceType(env.Def)
            for g in ctx.RootGenerics do git.GenericArguments.Add(ctx.GM g)
            git :> TypeReference

    member this.EnvFieldRef (ctx: FnCtx) (env: EnvInfo) (f: FieldDefinition) : FieldReference =
        if env.Generics.IsEmpty then f :> FieldReference
        else FieldReference(f.Name, f.FieldType, this.EnvTypeRef ctx env)

    /// Creates the environment class of `f` (nested in `owner`) and its lambdas' method definitions.
    member this.CreateEnv (f: FuncInfo) (owner: TypeDefinition) (rootGenerics: GenericParam list) (parentEnv: EnvInfo option) : EnvInfo =
        envCounter <- envCounter + 1
        let name = "<>Env" + string envCounter + (if rootGenerics.IsEmpty then "" else "`" + string rootGenerics.Length)
        let td = TypeDefinition("", name, TypeAttributes.NestedAssembly ||| TypeAttributes.Sealed ||| TypeAttributes.BeforeFieldInit ||| TypeAttributes.Class, this.Imp typeof<obj>)
        owner.NestedTypes.Add td
        // own copies of the generic parameters
        let map = Dictionary<GenericParam, TypeReference>(HashIdentity.Reference)
        for g in rootGenerics do
            let gp = GenericParameter(g.Name, td)
            td.GenericParameters.Add gp
            map.[g] <- gp
        let gm (p: GenericParam) = match map.TryGetValue p with | true, r -> r | _ -> this.DeclGM p
        let selfRef (generics: GenericParam list) (def: TypeDefinition) =
            if generics.IsEmpty then def :> TypeReference
            else
                let git = GenericInstanceType(def)
                for g in generics do git.GenericArguments.Add(gm g)
                git :> TypeReference
        let ctor = MethodDefinition(".ctor", MethodAttributes.Public ||| MethodAttributes.HideBySig ||| MethodAttributes.SpecialName ||| MethodAttributes.RTSpecialName, this.Imp typeof<Void>)
        let il = ctor.Body.GetILProcessor()
        il.Emit(OpCodes.Ldarg_0)
        il.Emit(OpCodes.Call, md.ImportReference(typeof<obj>.GetConstructor([||])))
        il.Emit(OpCodes.Ret)
        td.Methods.Add ctor
        let fields = Dictionary<LocalSym, FieldDefinition>(HashIdentity.Reference)
        let captured =
            [ if not (isNull f.Self) && f.Self.IsCaptured then yield f.Self
              yield! f.Locals |> Seq.filter (fun l -> l.IsCaptured) ]
        let mutable i = 0
        for l in captured do
            i <- i + 1
            let fd = FieldDefinition((if l.IsSelf then "$self" else l.Name + "$" + string i), FieldAttributes.Assembly, this.TypeRef gm l.Type)
            td.Fields.Add fd
            fields.[l] <- fd
        let parent =
            match parentEnv with
            | Some p ->
                let fd = FieldDefinition("$parent", FieldAttributes.Assembly, selfRef p.Generics p.Def)
                td.Fields.Add fd
                Some fd
            | None -> None
        let env = { Def = td; Fields = fields; Parent = parent; Generics = rootGenerics }
        envs.[f] <- env
        // lambda method definitions
        for li in f.Lambdas do
            let ret = match li.ReturnType with TNil | TVoid | TNever | TError -> this.Imp typeof<Void> | t -> this.TypeRef gm t
            let ret = if li.ReturnType = TError then this.Imp typeof<obj> else ret
            let m = MethodDefinition("<lambda>" + string li.Id, MethodAttributes.Assembly ||| MethodAttributes.HideBySig, ret)
            for p in li.Params do m.Parameters.Add(ParameterDefinition(p.Name, ParameterAttributes.None, this.TypeRef gm p.Type))
            td.Methods.Add m
            lambdaDefs.[li.Id] <- m
        env

    // -----------------------------------------------------------------------
    // Function bodies
    // -----------------------------------------------------------------------

    member this.LocalVar (ctx: FnCtx) (l: LocalSym) : VariableDefinition =
        match ctx.Locals.TryGetValue l with
        | true, v -> v
        | _ ->
            let v = VariableDefinition(this.TypeRef ctx.GM l.Type)
            ctx.Method.Body.Variables.Add v
            ctx.Locals.[l] <- v
            v

    member this.TempVar (ctx: FnCtx) (t: ResolvedType) : VariableDefinition =
        let v = VariableDefinition(this.TypeRef ctx.GM t)
        ctx.Method.Body.Variables.Add v
        v

    member this.LdArg (ctx: FnCtx) (index: int) =
        let il = ctx.IL
        if ctx.Method.HasThis then
            if index = 0 then il.Emit(OpCodes.Ldarg_0)
            else il.Emit(OpCodes.Ldarg, ctx.Method.Parameters.[index - 1])
        else il.Emit(OpCodes.Ldarg, ctx.Method.Parameters.[index])

    member this.ArgDef (ctx: FnCtx) (index: int) : ParameterDefinition =
        if ctx.Method.HasThis then ctx.Method.Parameters.[index - 1] else ctx.Method.Parameters.[index]

    /// IL argument index of a parameter local in the function that owns it.
    member this.ArgIndex (ctx: FnCtx) (l: LocalSym) =
        if ctx.IsLambda then l.ParamIndex + 1 else l.ParamIndex

    /// Pushes the environment object that holds `owner`'s captured locals.
    member this.LoadEnvOf (ctx: FnCtx) (owner: FuncInfo) =
        let il = ctx.IL
        if obj.ReferenceEquals(owner, ctx.Func) then
            match ctx.Env with
            | Some v -> il.Emit(OpCodes.Ldloc, v)
            | None -> this.Fail (Unsupported ("Internal: no environment in " + ctx.Method.FullName, zeroSpan ""))
        else
            // `this` of a lambda is the environment of the function it appears in
            il.Emit(OpCodes.Ldarg_0)
            let mutable cur = ctx.Func.Parent
            while not (obj.ReferenceEquals(cur, owner)) do
                let env = envs.[cur]
                match env.Parent with
                | Some p -> il.Emit(OpCodes.Ldfld, this.EnvFieldRef ctx env p)
                | None -> this.Fail (Unsupported ("Internal: broken environment chain in " + ctx.Method.FullName, zeroSpan ""))
                cur <- cur.Parent

    member this.IsInEnv (ctx: FnCtx) (l: LocalSym) =
        l.IsCaptured && not (isNull l.Owner) && envs.ContainsKey l.Owner && envs.[l.Owner].Fields.ContainsKey l

    member this.LoadLocal (ctx: FnCtx) (l: LocalSym) =
        let il = ctx.IL
        let ownHere = obj.ReferenceEquals(l.Owner, ctx.Func)
        if l.IsSelf && ownHere then
            il.Emit(OpCodes.Ldarg_0)
            if ctx.SelfIsStructRef then il.Emit(OpCodes.Ldobj, this.TypeRef ctx.GM l.Type)
        elif this.IsInEnv ctx l then
            this.LoadEnvOf ctx l.Owner
            let env = envs.[l.Owner]
            il.Emit(OpCodes.Ldfld, this.EnvFieldRef ctx env env.Fields.[l])
        elif l.ParamIndex >= 0 && ownHere then
            this.LdArg ctx (this.ArgIndex ctx l)
            if l.IsByRef then il.Emit(OpCodes.Ldobj, this.TypeRef ctx.GM l.Type)
            if this.ParamLocalIsSymbolName l then this.NameToSymbol il
        else il.Emit(OpCodes.Ldloc, this.LocalVar ctx l)

    /// Stores the value on the stack into a local.
    member this.StoreLocal (ctx: FnCtx) (l: LocalSym) =
        let il = ctx.IL
        let ownHere = obj.ReferenceEquals(l.Owner, ctx.Func)
        if this.IsInEnv ctx l then
            let tmp = this.TempVar ctx l.Type
            il.Emit(OpCodes.Stloc, tmp)
            this.LoadEnvOf ctx l.Owner
            il.Emit(OpCodes.Ldloc, tmp)
            let env = envs.[l.Owner]
            il.Emit(OpCodes.Stfld, this.EnvFieldRef ctx env env.Fields.[l])
        elif l.ParamIndex >= 0 && ownHere then
            if this.ParamLocalIsSymbolName l then this.SymbolToName il
            il.Emit(OpCodes.Starg, this.ArgDef ctx (this.ArgIndex ctx l))
        else il.Emit(OpCodes.Stloc, this.LocalVar ctx l)

    /// Pushes the address of a local (for calls on value types and out/ref arguments).
    member this.LoadLocalAddress (ctx: FnCtx) (l: LocalSym) =
        let il = ctx.IL
        let ownHere = obj.ReferenceEquals(l.Owner, ctx.Func)
        if l.IsSelf && ownHere && ctx.SelfIsStructRef then il.Emit(OpCodes.Ldarg_0)
        elif this.IsInEnv ctx l then
            this.LoadEnvOf ctx l.Owner
            let env = envs.[l.Owner]
            il.Emit(OpCodes.Ldflda, this.EnvFieldRef ctx env env.Fields.[l])
        elif l.ParamIndex >= 0 && ownHere then il.Emit(OpCodes.Ldarga, this.ArgDef ctx (this.ArgIndex ctx l))
        else il.Emit(OpCodes.Ldloca, this.LocalVar ctx l)

    // --- helpers ---

    member this.Label (ctx: FnCtx) = ctx.IL.Create(OpCodes.Nop)

    member this.Mark (ctx: FnCtx) (lbl: Instruction) = ctx.IL.Append lbl

    member this.Pushes (e: BExpr) = not (isVoidLike e.T)

    member this.EmitVoid (ctx: FnCtx) (e: BExpr) =
        match e.K with
        | BSetLocal _ | BSetField _ when this.Pushes e -> this.Emit ctx { e with T = TVoid }
        | _ ->
        this.Emit ctx e
        if this.Pushes e then ctx.IL.Emit(OpCodes.Pop)

    static member ContainsTry (e: BExpr) : bool =
        let c = Emitter.ContainsTry
        match e.K with
        | BTry _ | BCatchBreak _ -> true
        | BSetLocal (_, v) | BAddrOf v | BConv (v, _) | BNot v | BUnOp (_, v) | BIsNull (v, _) | BIsInst (v, _)
        | BThrow v | BAwait v | BStructField (v, _) -> c v
        | BField (r, _) -> r |> Option.exists c
        | BSetField (r, _, v) -> (r |> Option.exists c) || c v
        | BCall (r, _, args, _) -> (r |> Option.exists c) || List.exists c args
        | BBaseCall (_, args) | BNew (_, args) | BNewArray (_, args) -> List.exists c args
        | BSeq xs -> List.exists c xs
        | BIf (a, b, d) -> c a || c b || c d
        | BLoop (cond, b, s, _, _) -> (cond |> Option.exists c) || c b || (s |> Option.exists c)
        | BReturn v | BNonLocalReturn (_, v) | BNonLocalBreak (_, v) -> v |> Option.exists c
        | BInvoke (f, args) -> c f || List.exists c args
        | BAnd (a, b) | BOr (a, b) | BBinOp (_, a, b) | BCompare (_, a, b) -> c a || c b
        | BLet (_, v, b) -> c v || c b
        | BNewList (_, items) -> items |> List.exists (function Item x | Splat x -> c x)
        | BNewDict (_, _, kvs) -> kvs |> List.exists (fun (k, v) -> c k || c v)
        | _ -> false

    /// Pushes operands left to right; when a later one contains a protected region,
    /// all are evaluated into temporaries first (a try block needs an empty stack).
    member this.EmitOperands (ctx: FnCtx) (ops: BExpr list) (emitOne: BExpr -> unit) =
        if ops |> List.skip (min 1 ops.Length) |> List.exists Emitter.ContainsTry then
            let temps =
                ops |> List.map (fun o ->
                    if this.Pushes o then
                        let ty = match o.T with TNil -> tObject | t -> t
                        // emitOne may push an address; spill the value instead
                        this.Emit ctx o
                        let v = this.TempVar ctx ty
                        ctx.IL.Emit(OpCodes.Stloc, v)
                        Some (o, v)
                    else
                        this.EmitVoid ctx o
                        None)
            for t in temps do
                match t with
                | Some (o, v) ->
                    if this.NeedsAddress o then ctx.IL.Emit(OpCodes.Ldloca, v) else ctx.IL.Emit(OpCodes.Ldloc, v)
                | None -> ()
        else
            for o in ops do emitOne o

    member val private AddressFlags = HashSet<BExpr>(HashIdentity.Reference) with get

    member this.NeedsAddress (e: BExpr) = this.AddressFlags.Contains e

    member this.EmitConst (ctx: FnCtx) (v: obj) (t: ResolvedType) =
        let il = ctx.IL
        match v with
        | null -> il.Emit(OpCodes.Ldnull)
        | :? int as i -> il.Emit(OpCodes.Ldc_I4, i)
        | :? int64 as i -> il.Emit(OpCodes.Ldc_I8, i)
        | :? double as d -> il.Emit(OpCodes.Ldc_R8, d)
        | :? single as f -> il.Emit(OpCodes.Ldc_R4, f)
        | :? bool as b -> il.Emit(OpCodes.Ldc_I4, (if b then 1 else 0))
        | :? char as c -> il.Emit(OpCodes.Ldc_I4, int c)
        | :? string as s -> il.Emit(OpCodes.Ldstr, s)
        | :? byte as b -> il.Emit(OpCodes.Ldc_I4, int b)
        | :? sbyte as b -> il.Emit(OpCodes.Ldc_I4, int b)
        | :? int16 as b -> il.Emit(OpCodes.Ldc_I4, int b)
        | :? uint16 as b -> il.Emit(OpCodes.Ldc_I4, int b)
        | :? uint32 as b -> il.Emit(OpCodes.Ldc_I4, int b)
        | :? uint64 as b -> il.Emit(OpCodes.Ldc_I8, int64 b)
        | :? decimal as d ->
            let bits = Decimal.GetBits d
            il.Emit(OpCodes.Ldc_I4, bits.[0])
            il.Emit(OpCodes.Ldc_I4, bits.[1])
            il.Emit(OpCodes.Ldc_I4, bits.[2])
            il.Emit(OpCodes.Ldc_I4, (if bits.[3] < 0 then 1 else 0))
            il.Emit(OpCodes.Ldc_I4, (bits.[3] >>> 16) &&& 0xFF)
            il.Emit(OpCodes.Newobj, md.ImportReference(typeof<decimal>.GetConstructor([| typeof<int>; typeof<int>; typeof<int>; typeof<bool>; typeof<byte> |])))
        | :? Enum as e -> this.EmitConst ctx (Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType()))) t
        | other -> this.Fail (Unsupported ("A constant of type " + other.GetType().Name, zeroSpan ""))

    member this.EmitDefault (ctx: FnCtx) (t: ResolvedType) =
        match t with
        | _ when isValueType t || (match t with TParam _ -> true | _ -> false) ->
            let v = this.TempVar ctx t
            ctx.IL.Emit(OpCodes.Ldloca, v)
            ctx.IL.Emit(OpCodes.Initobj, this.TypeRef ctx.GM t)
            ctx.IL.Emit(OpCodes.Ldloc, v)
        | _ -> ctx.IL.Emit(OpCodes.Ldnull)

    member this.NumericConv (ctx: FnCtx) (src: ResolvedType) (dst: ResolvedType) =
        let il = ctx.IL
        let s = match src with TNet (t, []) -> t | _ -> typeof<int>
        let d = match dst with TNet (t, []) -> t | _ -> typeof<int>
        if d = typeof<decimal> then
            let m = typeof<decimal>.GetMethods() |> Array.find (fun m -> m.Name = "op_Implicit" && m.GetParameters().[0].ParameterType = s && m.ReturnType = typeof<decimal>)
            il.Emit(OpCodes.Call, md.ImportReference(m))
        elif s = typeof<decimal> then
            let m = typeof<decimal>.GetMethods() |> Array.find (fun m -> m.Name = "op_Explicit" && m.ReturnType = d)
            il.Emit(OpCodes.Call, md.ImportReference(m))
        else
            let unsignedSrc = s = typeof<uint32> || s = typeof<uint64> || s = typeof<byte> || s = typeof<uint16> || s = typeof<char>
            if (d = typeof<double> || d = typeof<single>) && unsignedSrc then il.Emit(OpCodes.Conv_R_Un)
            let op =
                if d = typeof<int> then OpCodes.Conv_I4
                elif d = typeof<int64> then (if unsignedSrc then OpCodes.Conv_U8 else OpCodes.Conv_I8)
                elif d = typeof<double> then OpCodes.Conv_R8
                elif d = typeof<single> then OpCodes.Conv_R4
                elif d = typeof<byte> then OpCodes.Conv_U1
                elif d = typeof<sbyte> then OpCodes.Conv_I1
                elif d = typeof<int16> then OpCodes.Conv_I2
                elif d = typeof<uint16> || d = typeof<char> then OpCodes.Conv_U2
                elif d = typeof<uint32> then OpCodes.Conv_U4
                elif d = typeof<uint64> then OpCodes.Conv_U8
                else OpCodes.Nop
            il.Emit op

    member this.NullableMethod (ctx: FnCtx) (inner: ResolvedType) (name: string) =
        let nt = TNet (typedefof<Nullable<_>>, [inner])
        this.MethodRef ctx.GM (MNet (typedefof<Nullable<_>>.GetMethod(name, [||]), nt, []))

    /// Emits the receiver of an instance call: an address for value types, the reference otherwise.
    member this.EmitReceiver (ctx: FnCtx) (r: BExpr) (declaredOnValueType: bool) =
        if declaredOnValueType then this.EmitAddress ctx r
        else
            this.Emit ctx r
            if isValueType r.T || isOpenGeneric r.T then ctx.IL.Emit(OpCodes.Box, this.TypeRef ctx.GM r.T)

    member this.EmitAddress (ctx: FnCtx) (e: BExpr) =
        let il = ctx.IL
        match e.K with
        | BLocal l -> this.LoadLocalAddress ctx l
        | BField (Some r, fr) when not (isValueType r.T) ->
            this.Emit ctx r
            il.Emit(OpCodes.Ldflda, this.FieldRef ctx.GM fr)
        | BField (None, fr) -> il.Emit(OpCodes.Ldsflda, this.FieldRef ctx.GM fr)
        | _ ->
            this.Emit ctx e
            let v = this.TempVar ctx e.T
            il.Emit(OpCodes.Stloc, v)
            il.Emit(OpCodes.Ldloca, v)

    member this.CallOpcode (m: MethodRef) (recvT: ResolvedType) (virt: bool) =
        let isValueRecv = isValueType recvT
        if isValueRecv then OpCodes.Call
        else
            match m with
            | MUser (ms, _, _) -> if ms.IsStatic then OpCodes.Call else OpCodes.Callvirt
            | MNet (mb, _, _) -> if mb.IsStatic then OpCodes.Call else OpCodes.Callvirt

    member this.MethodIsOnValueType (m: MethodRef) =
        match m with
        | MUser (ms, _, _) -> ms.Owner.IsValueType && not ms.IsStatic
        | MNet (mb, _, _) -> mb.DeclaringType.IsValueType && not mb.IsStatic

    // -----------------------------------------------------------------------
    // Expressions
    // -----------------------------------------------------------------------

    member this.Emit (ctx: FnCtx) (e: BExpr) : unit =
        this.EmitInner ctx e
        if e.T = TNever then
            // a call to a `Never` method returns in IL terms: mark what follows as unreachable
            let body = ctx.Method.Body.Instructions
            let lastOp = if body.Count = 0 then OpCodes.Nop else body.[body.Count - 1].OpCode
            if lastOp <> OpCodes.Throw && lastOp <> OpCodes.Rethrow && lastOp <> OpCodes.Leave && lastOp <> OpCodes.Br then
                ctx.IL.Emit(OpCodes.Ldnull)
                ctx.IL.Emit(OpCodes.Throw)

    member this.EmitInner (ctx: FnCtx) (e: BExpr) : unit =
        let il = ctx.IL
        let gm = ctx.GM
        match e.K with
        | BNop -> if this.Pushes e then this.EmitDefault ctx e.T
        | BConst v ->
            match e.T, v with
            | TNullable inner, null when isValueType inner -> this.EmitDefault ctx e.T
            | _ -> this.EmitConst ctx v e.T
        | BDefault -> this.EmitDefault ctx e.T
        | BSymbol n ->
            il.Emit(OpCodes.Ldstr, n)
            il.Emit(OpCodes.Call, md.ImportReference(typeof<Amethyst.Runtime.Symbol>.GetMethod("For")))
        | BLocal l -> this.LoadLocal ctx l
        | BSetLocal (l, v) ->
            this.Emit ctx v
            if this.Pushes e then il.Emit(OpCodes.Dup)
            this.StoreLocal ctx l
        | BAddrOf x -> this.EmitAddress ctx x
        | BThis -> il.Emit(OpCodes.Ldarg_0)
        | BField (None, FNet (fi, _)) when fi.IsLiteral ->
            this.EmitConst ctx (fi.GetRawConstantValue()) e.T
        | BField (None, fr) ->
            il.Emit(OpCodes.Ldsfld, this.FieldRef gm fr)
            if this.FieldIsSymbolName fr then this.NameToSymbol il
        | BField (Some r, fr) ->
            this.Emit ctx r
            il.Emit(OpCodes.Ldfld, this.FieldRef gm fr)
            if this.FieldIsSymbolName fr then this.NameToSymbol il
        | BStructField (r, fr) ->
            this.Emit ctx r
            il.Emit(OpCodes.Ldfld, this.FieldRef gm fr)
        | BSetField (None, fr, v) ->
            this.Emit ctx v
            if this.Pushes e then il.Emit(OpCodes.Dup)
            if this.FieldIsSymbolName fr then this.SymbolToName il
            il.Emit(OpCodes.Stsfld, this.FieldRef gm fr)
        | BSetField (Some r, fr, v) ->
            let tmp = if this.Pushes e then Some (this.TempVar ctx v.T) else None
            if Emitter.ContainsTry v then
                this.Emit ctx v
                let vt = this.TempVar ctx v.T
                il.Emit(OpCodes.Stloc, vt)
                if isValueType r.T then this.EmitAddress ctx r else this.Emit ctx r
                il.Emit(OpCodes.Ldloc, vt)
            else
                if isValueType r.T then this.EmitAddress ctx r else this.Emit ctx r
                this.Emit ctx v
            match tmp with
            | Some t ->
                il.Emit(OpCodes.Dup)
                il.Emit(OpCodes.Stloc, t)
            | None -> ()
            if this.FieldIsSymbolName fr then this.SymbolToName il
            il.Emit(OpCodes.Stfld, this.FieldRef gm fr)
            match tmp with
            | Some t -> il.Emit(OpCodes.Ldloc, t)
            | None -> ()
        | BCall (recv, m, args, virt) ->
            let args = this.ReprArgs m args
            let mr = this.MethodRef gm m
            match recv with
            | None ->
                this.EmitOperands ctx args (this.Emit ctx)
                il.Emit(OpCodes.Call, mr)
            | Some r when isOpenGeneric r.T || (match r.T with TParam _ -> true | _ -> false) ->
                // constrained call on a type parameter
                this.EmitAddress ctx r
                this.EmitOperands ctx args (this.Emit ctx)
                il.Emit(OpCodes.Constrained, this.TypeRef gm r.T)
                il.Emit(OpCodes.Callvirt, mr)
            | Some r ->
                let onValue = isValueType r.T && this.MethodIsOnValueType m
                if args |> List.exists Emitter.ContainsTry then
                    // spill everything, then call
                    let rv = this.TempVar ctx r.T
                    this.Emit ctx r
                    il.Emit(OpCodes.Stloc, rv)
                    let temps = args |> List.map (fun a -> this.Emit ctx a; let v = this.TempVar ctx (match a.T with TNil -> tObject | t -> t) in il.Emit(OpCodes.Stloc, v); v)
                    if onValue then il.Emit(OpCodes.Ldloca, rv)
                    else
                        il.Emit(OpCodes.Ldloc, rv)
                        if isValueType r.T then il.Emit(OpCodes.Box, this.TypeRef gm r.T)
                    for t in temps do il.Emit(OpCodes.Ldloc, t)
                else
                    this.EmitReceiver ctx r onValue
                    for a in args do this.Emit ctx a
                il.Emit((if onValue then OpCodes.Call else OpCodes.Callvirt), mr)
            if this.ReturnsSymbolName m then this.NameToSymbol il
            if not (this.Pushes e) then
                // a call whose result is discarded by its type (e.g. Void method typed Never)
                let retVoid = mr.ReturnType.FullName = "System.Void"
                if not retVoid then il.Emit(OpCodes.Pop)
        | BBaseCall (m, args) ->
            let args = this.ReprArgs m args
            let mr = this.MethodRef gm m
            let mf = let mutable f = ctx.Func in (while f.IsLambda do f <- f.Parent); f
            this.LoadLocal ctx mf.Self |> ignore
            if ctx.SelfIsStructRef then ()
            this.EmitOperands ctx args (this.Emit ctx)
            il.Emit(OpCodes.Call, mr)
        | BNew (None, _) ->
            match e.T with
            | TParam _ ->
                let m = typeof<Activator>.GetMethods() |> Array.find (fun m -> m.Name = "CreateInstance" && m.IsGenericMethodDefinition && m.GetParameters().Length = 0)
                il.Emit(OpCodes.Call, this.MethodRef gm (MNet (m, net typeof<Activator>, [e.T])))
            | _ -> this.EmitDefault ctx e.T
        | BNew (Some m, args) ->
            let args = this.ReprArgs m args
            this.EmitOperands ctx args (this.Emit ctx)
            il.Emit(OpCodes.Newobj, this.MethodRef gm m)
        | BConv (x, kind) ->
            this.Emit ctx x
            match kind with
            | CNone -> ()
            | CNumeric -> this.NumericConv ctx x.T e.T
            | CBox -> il.Emit(OpCodes.Box, this.TypeRef gm x.T)
            | CUnbox -> il.Emit(OpCodes.Unbox_Any, this.TypeRef gm e.T)
            | CCast -> il.Emit(OpCodes.Castclass, this.TypeRef gm e.T)
            | CWrapNullable ->
                let nt = TNet (typedefof<Nullable<_>>, [x.T])
                let ctor = typedefof<Nullable<_>>.GetConstructors().[0]
                il.Emit(OpCodes.Newobj, this.MethodRef gm (MNet (ctor, nt, [])))
            | CUnwrapNullable ->
                let inner = e.T
                let v = this.TempVar ctx x.T
                il.Emit(OpCodes.Stloc, v)
                il.Emit(OpCodes.Ldloca, v)
                il.Emit(OpCodes.Call, this.NullableMethod ctx inner "get_Value")
        | BSeq items ->
            match items with
            | [] -> if this.Pushes e then this.EmitDefault ctx e.T
            | _ ->
                let n = items.Length
                items |> List.iteri (fun i x ->
                    if i < n - 1 || not (this.Pushes e) then this.EmitVoid ctx x
                    else
                        this.Emit ctx x
                        if not (this.Pushes x) && x.T <> TNever then this.EmitDefault ctx e.T)
        | BIf (c, a, b) ->
            let elseL = this.Label ctx
            let endL = this.Label ctx
            this.EmitCond ctx c elseL
            if this.Pushes e then this.EmitValue ctx a e.T else this.EmitVoid ctx a
            il.Emit(OpCodes.Br, endL)
            this.Mark ctx elseL
            if this.Pushes e then this.EmitValue ctx b e.T else this.EmitVoid ctx b
            this.Mark ctx endL
        | BLoop (cond, body, step, li, _) ->
            let startL = this.Label ctx
            let contL = this.Label ctx
            let breakL = this.Label ctx
            ctx.Loops.[li.Id] <- (breakL, contL)
            this.Mark ctx startL
            match cond with
            | Some c -> this.EmitCond ctx c breakL
            | None -> ()
            this.EmitVoid ctx body
            this.Mark ctx contL
            match step with
            | Some s -> this.EmitVoid ctx s
            | None -> ()
            il.Emit(OpCodes.Br, startL)
            this.Mark ctx breakL
            if this.Pushes e then this.EmitDefault ctx e.T
        | BBreak li -> il.Emit(OpCodes.Leave, fst ctx.Loops.[li.Id])
        | BContinue li -> il.Emit(OpCodes.Leave, snd ctx.Loops.[li.Id])
        | BReturn v ->
            match v, ctx.RetLocal with
            | Some v, Some rl ->
                this.Emit ctx v
                if this.Pushes v then il.Emit(OpCodes.Stloc, rl)
            | Some v, None -> this.EmitVoid ctx v
            | None, Some rl ->
                // `return` without a value from a method with a value: the default
                this.EmitDefault ctx (match ctx.Func.ReturnType with TError -> tObject | t -> t)
                il.Emit(OpCodes.Stloc, rl)
            | None, None -> ()
            il.Emit(OpCodes.Leave, ctx.RetLabel)
        | BThrow x ->
            this.Emit ctx x
            il.Emit(OpCodes.Throw)
        | BRethrow -> il.Emit(OpCodes.Rethrow)
        | BTry (body, catches, elseBody, fin, retry) -> this.EmitTry ctx e body catches elseBody fin retry
        | BRetry ->
            match ctx.RetryLabels with
            | l :: _ -> il.Emit(OpCodes.Leave, l)
            | [] -> this.Fail (Unsupported ("'retry' outside a rescue clause", e.Span))
        | BLambda li ->
            let m = lambdaDefs.[li.Id]
            let env = envs.[ctx.Func]
            match ctx.Env with
            | Some v -> il.Emit(OpCodes.Ldloc, v)
            | None -> this.Fail (Unsupported ("Internal: lambda without environment in " + ctx.Method.FullName, e.Span))
            let mref : MethodReference =
                if env.Generics.IsEmpty then m :> MethodReference
                else this.Rehost m (this.EnvTypeRef ctx env)
            il.Emit(OpCodes.Ldftn, mref)
            let dt = funcAsNet li.DelegateType
            let ctor = match dt with TNet (d, _) -> d.GetConstructors().[0] | _ -> null
            il.Emit(OpCodes.Newobj, this.MethodRef gm (MNet (ctor, dt, [])))
        | BMethodDelegate _ -> this.Fail (Unsupported ("Method delegates", e.Span))
        | BInvoke (f, args) ->
            let dt = funcAsNet f.T
            let invoke = match dt with TNet (d, _) -> d.GetMethod("Invoke") | _ -> null
            this.EmitOperands ctx (f :: args) (this.Emit ctx)
            il.Emit(OpCodes.Callvirt, this.MethodRef gm (MNet (invoke, dt, [])))
        | BIsInst (x, t) ->
            this.Emit ctx x
            if isValueType x.T || isOpenGeneric x.T then il.Emit(OpCodes.Box, this.TypeRef gm x.T)
            match e.T with
            | b when b = tBool ->
                let target = match t with TNullable i -> i | t -> t
                il.Emit(OpCodes.Isinst, this.TypeRef gm target)
                il.Emit(OpCodes.Ldnull)
                il.Emit(OpCodes.Cgt_Un)
            | TNullable inner when isValueType inner ->
                il.Emit(OpCodes.Isinst, this.TypeRef gm inner)
                il.Emit(OpCodes.Unbox_Any, this.TypeRef gm e.T)
            | _ -> il.Emit(OpCodes.Isinst, this.TypeRef gm (stripNullable t))
        | BAnd (a, b) ->
            let falseL = this.Label ctx
            let endL = this.Label ctx
            this.EmitCond ctx a falseL
            this.Emit ctx b
            il.Emit(OpCodes.Br, endL)
            this.Mark ctx falseL
            il.Emit(OpCodes.Ldc_I4_0)
            this.Mark ctx endL
        | BOr (a, b) ->
            let trueL = this.Label ctx
            let endL = this.Label ctx
            this.Emit ctx a
            il.Emit(OpCodes.Brtrue, trueL)
            this.Emit ctx b
            il.Emit(OpCodes.Br, endL)
            this.Mark ctx trueL
            il.Emit(OpCodes.Ldc_I4_1)
            this.Mark ctx endL
        | BNot x ->
            this.Emit ctx x
            il.Emit(OpCodes.Ldc_I4_0)
            il.Emit(OpCodes.Ceq)
        | BBinOp (op, a, b) ->
            this.EmitOperands ctx [a; b] (this.Emit ctx)
            let unsigned = match e.T with TNet (t, []) -> t = typeof<uint32> || t = typeof<uint64> | _ -> false
            let isFloat = e.T = tFloat || e.T = tSingle
            match op with
            | "+" -> il.Emit(OpCodes.Add)
            | "-" -> il.Emit(OpCodes.Sub)
            | "*" -> il.Emit(OpCodes.Mul)
            | "/" ->
                if isFloat then il.Emit(OpCodes.Div)
                elif unsigned then il.Emit(OpCodes.Div_Un)
                else
                    // floored division (Ruby semantics)
                    let flooredDiv = typeof<Amethyst.Kernel>.GetMethod("FloorDiv", [| (match e.T with TNet (t, []) -> t | _ -> typeof<int>); (match e.T with TNet (t, []) -> t | _ -> typeof<int>) |])
                    if isNull flooredDiv then il.Emit(OpCodes.Div) else il.Emit(OpCodes.Call, md.ImportReference(flooredDiv))
            | "%" ->
                if isFloat then il.Emit(OpCodes.Rem)
                elif unsigned then il.Emit(OpCodes.Rem_Un)
                else
                    let flooredMod = typeof<Amethyst.Kernel>.GetMethod("FloorMod", [| (match e.T with TNet (t, []) -> t | _ -> typeof<int>); (match e.T with TNet (t, []) -> t | _ -> typeof<int>) |])
                    if isNull flooredMod then il.Emit(OpCodes.Rem) else il.Emit(OpCodes.Call, md.ImportReference(flooredMod))
            | "&" -> il.Emit(OpCodes.And)
            | "|" -> il.Emit(OpCodes.Or)
            | "^" -> il.Emit(OpCodes.Xor)
            | "<<" -> il.Emit(OpCodes.Shl)
            | ">>" -> il.Emit(if unsigned then OpCodes.Shr_Un else OpCodes.Shr)
            | _ -> this.Fail (Unsupported ("Operator " + op, e.Span))
        | BUnOp (op, x) ->
            this.Emit ctx x
            match op with
            | "-" -> il.Emit(OpCodes.Neg)
            | "~" -> il.Emit(OpCodes.Not)
            | _ -> this.Fail (Unsupported ("Operator " + op, e.Span))
        | BCompare (op, a, b) ->
            this.EmitOperands ctx [a; b] (this.Emit ctx)
            let unsigned = match a.T with TNet (t, []) -> t = typeof<uint32> || t = typeof<uint64> || t = typeof<char> | _ -> false
            let isFloat = a.T = tFloat || a.T = tSingle
            match op with
            | "==" -> il.Emit(OpCodes.Ceq)
            | "!=" -> il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq)
            | "<" -> il.Emit(if unsigned then OpCodes.Clt_Un else OpCodes.Clt)
            | ">" -> il.Emit(if unsigned then OpCodes.Cgt_Un else OpCodes.Cgt)
            | "<=" ->
                il.Emit(if unsigned || isFloat then OpCodes.Cgt_Un else OpCodes.Cgt)
                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq)
            | ">=" ->
                il.Emit(if unsigned || isFloat then OpCodes.Clt_Un else OpCodes.Clt)
                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq)
            | _ -> this.Fail (Unsupported ("Comparison " + op, e.Span))
        | BIsNull (x, isEq) ->
            match x.T with
            | TNil ->
                this.EmitVoid ctx x
                il.Emit(OpCodes.Ldc_I4, (if isEq then 1 else 0))
            | TNullable inner when isValueType inner ->
                this.Emit ctx x
                let v = this.TempVar ctx x.T
                il.Emit(OpCodes.Stloc, v)
                il.Emit(OpCodes.Ldloca, v)
                il.Emit(OpCodes.Call, this.NullableMethod ctx inner "get_HasValue")
                if isEq then
                    il.Emit(OpCodes.Ldc_I4_0)
                    il.Emit(OpCodes.Ceq)
            | t when isValueType t ->
                this.EmitVoid ctx x
                il.Emit(OpCodes.Ldc_I4, (if isEq then 0 else 1))
            | t ->
                this.Emit ctx x
                if isOpenGeneric t || (match t with TParam _ -> true | _ -> false) then il.Emit(OpCodes.Box, this.TypeRef gm t)
                il.Emit(OpCodes.Ldnull)
                il.Emit(if isEq then OpCodes.Ceq else OpCodes.Cgt_Un)
        | BLet (l, v, body) ->
            this.Emit ctx v
            this.StoreLocal ctx l
            this.Emit ctx body
        | BNewList (et, items) ->
            let lt = TNet (typedefof<List<_>>, [et])
            let ctor = typedefof<List<_>>.GetConstructor([||])
            let add = this.MethodRef gm (MNet (typedefof<List<_>>.GetMethod("Add"), lt, []))
            let addRange = this.MethodRef gm (MNet (typedefof<List<_>>.GetMethod("AddRange"), lt, []))
            il.Emit(OpCodes.Newobj, this.MethodRef gm (MNet (ctor, lt, [])))
            let listVar = this.TempVar ctx lt
            il.Emit(OpCodes.Stloc, listVar)
            for it in items do
                match it with
                | Item x ->
                    if Emitter.ContainsTry x then
                        this.Emit ctx x
                        let t = this.TempVar ctx x.T
                        il.Emit(OpCodes.Stloc, t)
                        il.Emit(OpCodes.Ldloc, listVar)
                        il.Emit(OpCodes.Ldloc, t)
                    else
                        il.Emit(OpCodes.Ldloc, listVar)
                        this.Emit ctx x
                    il.Emit(OpCodes.Callvirt, add)
                | Splat x ->
                    il.Emit(OpCodes.Ldloc, listVar)
                    this.Emit ctx x
                    il.Emit(OpCodes.Callvirt, addRange)
            il.Emit(OpCodes.Ldloc, listVar)
        | BNewDict (k, v, entries) ->
            let dt = TNet (typedefof<Dictionary<_, _>>, [k; v])
            let ctor = typedefof<Dictionary<_, _>>.GetConstructor([||])
            let setItem = this.MethodRef gm (MNet (typedefof<Dictionary<_, _>>.GetMethod("set_Item"), dt, []))
            il.Emit(OpCodes.Newobj, this.MethodRef gm (MNet (ctor, dt, [])))
            let dv = this.TempVar ctx dt
            il.Emit(OpCodes.Stloc, dv)
            for key, value in entries do
                if Emitter.ContainsTry key || Emitter.ContainsTry value then
                    this.Emit ctx key
                    let kt = this.TempVar ctx key.T
                    il.Emit(OpCodes.Stloc, kt)
                    this.Emit ctx value
                    let vt = this.TempVar ctx value.T
                    il.Emit(OpCodes.Stloc, vt)
                    il.Emit(OpCodes.Ldloc, dv); il.Emit(OpCodes.Ldloc, kt); il.Emit(OpCodes.Ldloc, vt)
                else
                    il.Emit(OpCodes.Ldloc, dv)
                    this.Emit ctx key
                    this.Emit ctx value
                il.Emit(OpCodes.Callvirt, setItem)
            il.Emit(OpCodes.Ldloc, dv)
        | BNewArray (et, items) ->
            il.Emit(OpCodes.Ldc_I4, items.Length)
            il.Emit(OpCodes.Newarr, this.TypeRef gm et)
            let av = this.TempVar ctx (TArr et)
            il.Emit(OpCodes.Stloc, av)
            items |> List.iteri (fun i x ->
                if Emitter.ContainsTry x then
                    this.Emit ctx x
                    let t = this.TempVar ctx x.T
                    il.Emit(OpCodes.Stloc, t)
                    il.Emit(OpCodes.Ldloc, av); il.Emit(OpCodes.Ldc_I4, i); il.Emit(OpCodes.Ldloc, t)
                else
                    il.Emit(OpCodes.Ldloc, av)
                    il.Emit(OpCodes.Ldc_I4, i)
                    this.Emit ctx x
                il.Emit(OpCodes.Stelem_Any, this.TypeRef gm et))
            il.Emit(OpCodes.Ldloc, av)
        | BTypeOf t ->
            il.Emit(OpCodes.Ldtoken, this.TypeRef gm t)
            il.Emit(OpCodes.Call, md.ImportReference(typeof<Type>.GetMethod("GetTypeFromHandle")))
        | BNonLocalReturn (id, v) | BNonLocalBreak (id, v) ->
            il.Emit(OpCodes.Ldc_I4, id)
            match v with
            | Some v -> this.Emit ctx v
            | None -> il.Emit(OpCodes.Ldnull)
            let ctor =
                match e.K with
                | BNonLocalReturn _ -> typeof<Amethyst.Runtime.ControlFlowReturnException>.GetConstructors().[0]
                | _ -> typeof<Amethyst.Runtime.ControlFlowBreakException>.GetConstructors().[0]
            il.Emit(OpCodes.Newobj, md.ImportReference(ctor))
            il.Emit(OpCodes.Throw)
        | BCatchBreak (id, call) ->
            let resultVar = if this.Pushes e then Some (this.TempVar ctx e.T) else None
            let endL = this.Label ctx
            let tryStart = this.Label ctx
            this.Mark ctx tryStart
            this.Emit ctx call
            match resultVar with
            | Some v -> il.Emit(OpCodes.Stloc, v)
            | None -> if this.Pushes call then il.Emit(OpCodes.Pop)
            il.Emit(OpCodes.Leave, endL)
            let handlerStart = this.Label ctx
            this.Mark ctx handlerStart
            let exT = typeof<Amethyst.Runtime.ControlFlowBreakException>
            let exVar = this.TempVar ctx (net exT)
            il.Emit(OpCodes.Stloc, exVar)
            il.Emit(OpCodes.Ldloc, exVar)
            il.Emit(OpCodes.Callvirt, md.ImportReference(exT.GetProperty("TargetId").GetGetMethod()))
            il.Emit(OpCodes.Ldc_I4, id)
            let mine = this.Label ctx
            il.Emit(OpCodes.Beq, mine)
            il.Emit(OpCodes.Rethrow)
            this.Mark ctx mine
            match resultVar with
            | Some v ->
                il.Emit(OpCodes.Ldloc, exVar)
                il.Emit(OpCodes.Callvirt, md.ImportReference(exT.GetProperty("Value").GetGetMethod()))
                // a break without a value (or with a value of another type) leaves the default
                let tr = this.TypeRef gm e.T
                il.Emit(OpCodes.Isinst, (if isValueType e.T then this.Imp typeof<obj> else tr))
                let noValue = this.Label ctx
                let stored = this.Label ctx
                il.Emit(OpCodes.Dup)
                il.Emit(OpCodes.Brfalse, noValue)
                if isValueType e.T then il.Emit(OpCodes.Unbox_Any, tr)
                il.Emit(OpCodes.Stloc, v)
                il.Emit(OpCodes.Br, stored)
                this.Mark ctx noValue
                il.Emit(OpCodes.Pop)
                this.EmitDefault ctx e.T
                il.Emit(OpCodes.Stloc, v)
                this.Mark ctx stored
            | None -> ()
            il.Emit(OpCodes.Leave, endL)
            let handlerEnd = this.Label ctx
            this.Mark ctx handlerEnd
            let h = ExceptionHandler(ExceptionHandlerType.Catch)
            h.TryStart <- tryStart
            h.TryEnd <- handlerStart
            h.HandlerStart <- handlerStart
            h.HandlerEnd <- handlerEnd
            h.CatchType <- this.Imp exT
            ctx.Method.Body.ExceptionHandlers.Add h
            this.Mark ctx endL
            match resultVar with
            | Some v -> il.Emit(OpCodes.Ldloc, v)
            | None -> ()
        | BAwait t ->
            this.Emit ctx t
            match t.T with
            | TNet (task, [r]) ->
                let getAwaiter = task.GetMethod("GetAwaiter")
                let awaiterT = TNet (typedefof<Runtime.CompilerServices.TaskAwaiter<_>>, [r])
                il.Emit(OpCodes.Callvirt, this.MethodRef gm (MNet (getAwaiter, t.T, [])))
                let v = this.TempVar ctx awaiterT
                il.Emit(OpCodes.Stloc, v)
                il.Emit(OpCodes.Ldloca, v)
                il.Emit(OpCodes.Call, this.MethodRef gm (MNet (typedefof<Runtime.CompilerServices.TaskAwaiter<_>>.GetMethod("GetResult"), awaiterT, [])))
            | _ ->
                let getAwaiter = typeof<Threading.Tasks.Task>.GetMethod("GetAwaiter")
                il.Emit(OpCodes.Callvirt, md.ImportReference(getAwaiter))
                let v = this.TempVar ctx (net typeof<Runtime.CompilerServices.TaskAwaiter>)
                il.Emit(OpCodes.Stloc, v)
                il.Emit(OpCodes.Ldloca, v)
                il.Emit(OpCodes.Call, md.ImportReference(typeof<Runtime.CompilerServices.TaskAwaiter>.GetMethod("GetResult")))

    /// Emits a value converted to `t` when the branch is a different (but compatible) node type.
    member this.EmitValue (ctx: FnCtx) (e: BExpr) (t: ResolvedType) =
        this.Emit ctx e
        if not (this.Pushes e) && e.T <> TNever then this.EmitDefault ctx t

    /// Emits a condition, branching to `falseL` when it is false.
    member this.EmitCond (ctx: FnCtx) (c: BExpr) (falseL: Instruction) =
        this.Emit ctx c
        ctx.IL.Emit(OpCodes.Brfalse, falseL)

    member this.EmitTry (ctx: FnCtx) (e: BExpr) (body: BExpr) (catches: CatchClause list) (elseBody: BExpr option)
                        (fin: BExpr option) (retry: bool) =
        let il = ctx.IL
        let resultVar = if this.Pushes e then Some (this.TempVar ctx e.T) else None
        let endL = this.Label ctx
        let retryL = this.Label ctx
        if retry then this.Mark ctx retryL
        let store (x: BExpr) =
            match resultVar with
            | Some v ->
                this.EmitValue ctx x e.T
                if x.T <> TNever then il.Emit(OpCodes.Stloc, v)
            | None -> this.EmitVoid ctx x
        let outerStart = this.Label ctx
        this.Mark ctx outerStart
        let innerStart = this.Label ctx
        this.Mark ctx innerStart
        let elseL = this.Label ctx
        match elseBody with
        | Some _ -> this.EmitVoid ctx body
        | None -> store body
        il.Emit(OpCodes.Leave, (if elseBody.IsSome then elseL else endL))
        if not catches.IsEmpty then
            let mutable tryEnd = null
            let handlers = ResizeArray<ExceptionHandler>()
            for c in catches do
                let hs = this.Label ctx
                this.Mark ctx hs
                if isNull tryEnd then tryEnd <- hs
                this.StoreLocal ctx c.Binding
                let saved = ctx.RetryLabels
                ctx.RetryLabels <- (if retry then retryL :: saved else saved)
                store c.Body
                ctx.RetryLabels <- saved
                il.Emit(OpCodes.Leave, endL)
                let h = ExceptionHandler(ExceptionHandlerType.Catch)
                h.TryStart <- innerStart
                h.TryEnd <- tryEnd
                h.HandlerStart <- hs
                h.CatchType <- this.TypeRef ctx.GM c.ExnType
                handlers.Add h
            let afterHandlers = this.Label ctx
            this.Mark ctx afterHandlers
            for i in 0 .. handlers.Count - 1 do
                handlers.[i].HandlerEnd <- (if i + 1 < handlers.Count then handlers.[i + 1].HandlerStart else afterHandlers)
                ctx.Method.Body.ExceptionHandlers.Add handlers.[i]
        match elseBody with
        | Some eb ->
            this.Mark ctx elseL
            store eb
            il.Emit(OpCodes.Leave, endL)
        | None -> ()
        match fin with
        | Some f ->
            let fs = this.Label ctx
            this.Mark ctx fs
            this.EmitVoid ctx f
            il.Emit(OpCodes.Endfinally)
            let fe = this.Label ctx
            this.Mark ctx fe
            let h = ExceptionHandler(ExceptionHandlerType.Finally)
            h.TryStart <- outerStart
            h.TryEnd <- fs
            h.HandlerStart <- fs
            h.HandlerEnd <- fe
            ctx.Method.Body.ExceptionHandlers.Add h
        | None -> ()
        this.Mark ctx endL
        match resultVar with
        | Some v -> il.Emit(OpCodes.Ldloc, v)
        | None -> ()

    // -----------------------------------------------------------------------
    // Functions
    // -----------------------------------------------------------------------

    member this.EmitFunc (func: FuncInfo) (body: BExpr) (mdef: MethodDefinition) (owner: TypeDefinition) (rootGenerics: GenericParam list)
                         (gm: GenericParam -> TypeReference) (isLambda: bool) (retT: ResolvedType) (selfIsStructRef: bool) =
        mdef.Body.InitLocals <- true
        let il = mdef.Body.GetILProcessor()
        let parentEnv = if isLambda && not (isNull func.Parent) then (match envs.TryGetValue func.Parent with | true, e -> Some e | _ -> None) else None
        let env = if this.NeedsEnv func then Some (this.CreateEnv func owner rootGenerics parentEnv) else None
        let retVoid = match retT with TVoid | TNil | TNever -> true | _ -> false
        let ctx0 = { Func = func; Method = mdef; IL = il; Locals = Dictionary(HashIdentity.Reference); Env = None
                     RetLocal = None; RetLabel = il.Create(OpCodes.Nop); Loops = Dictionary(); RetryLabels = []
                     GM = gm; RootGenerics = rootGenerics; Owner = owner; IsLambda = isLambda; SelfIsStructRef = selfIsStructRef }
        let envVar =
            env |> Option.map (fun e ->
                let v = VariableDefinition(this.EnvTypeRef ctx0 e)
                mdef.Body.Variables.Add v
                v)
        let retLocal = if retVoid then None else Some (VariableDefinition(this.TypeRef gm retT))
        retLocal |> Option.iter mdef.Body.Variables.Add
        let ctx = { ctx0 with Env = envVar; RetLocal = retLocal }
        // Environment setup
        match env, envVar with
        | Some e, Some v ->
            let ctor = e.Def.Methods |> Seq.find (fun m -> m.IsConstructor)
            let ctorRef = if e.Generics.IsEmpty then ctor :> MethodReference else this.Rehost ctor (this.EnvTypeRef ctx e)
            il.Emit(OpCodes.Newobj, ctorRef)
            il.Emit(OpCodes.Stloc, v)
            match e.Parent with
            | Some p ->
                il.Emit(OpCodes.Ldloc, v)
                il.Emit(OpCodes.Ldarg_0)
                il.Emit(OpCodes.Stfld, this.EnvFieldRef ctx e p)
            | None -> ()
            for kv in e.Fields do
                let l = kv.Key
                if l.IsSelf then
                    il.Emit(OpCodes.Ldloc, v)
                    il.Emit(OpCodes.Ldarg_0)
                    if selfIsStructRef then il.Emit(OpCodes.Ldobj, this.TypeRef gm l.Type)
                    il.Emit(OpCodes.Stfld, this.EnvFieldRef ctx e kv.Value)
                elif l.ParamIndex >= 0 then
                    il.Emit(OpCodes.Ldloc, v)
                    this.LdArg ctx (if isLambda then l.ParamIndex + 1 else l.ParamIndex)
                    if not isLambda && this.ParamLocalIsSymbolName l then this.NameToSymbol il
                    il.Emit(OpCodes.Stfld, this.EnvFieldRef ctx e kv.Value)
        | _ -> ()
        let emitBody () =
            if retVoid then this.EmitVoid ctx body
            else
                this.Emit ctx body
                if this.Pushes body then il.Emit(OpCodes.Stloc, retLocal.Value)
            il.Emit(OpCodes.Leave, ctx.RetLabel)
        if func.NonLocalReturnId <> 0 && not isLambda then
            let tryStart = il.Create(OpCodes.Nop)
            il.Append tryStart
            emitBody ()
            let hs = il.Create(OpCodes.Nop)
            il.Append hs
            let exT = typeof<Amethyst.Runtime.ControlFlowReturnException>
            let exVar = VariableDefinition(this.Imp exT)
            mdef.Body.Variables.Add exVar
            il.Emit(OpCodes.Stloc, exVar)
            il.Emit(OpCodes.Ldloc, exVar)
            il.Emit(OpCodes.Callvirt, md.ImportReference(exT.GetProperty("TargetId").GetGetMethod()))
            il.Emit(OpCodes.Ldc_I4, func.NonLocalReturnId)
            let mine = il.Create(OpCodes.Nop)
            il.Emit(OpCodes.Beq, mine)
            il.Emit(OpCodes.Rethrow)
            il.Append mine
            match retLocal with
            | Some rl ->
                il.Emit(OpCodes.Ldloc, exVar)
                il.Emit(OpCodes.Callvirt, md.ImportReference(exT.GetProperty("Value").GetGetMethod()))
                if isValueType retT || isOpenGeneric retT then il.Emit(OpCodes.Unbox_Any, this.TypeRef gm retT)
                else il.Emit(OpCodes.Castclass, this.TypeRef gm retT)
                il.Emit(OpCodes.Stloc, rl)
            | None -> ()
            il.Emit(OpCodes.Leave, ctx.RetLabel)
            let he = il.Create(OpCodes.Nop)
            il.Append he
            let h = ExceptionHandler(ExceptionHandlerType.Catch)
            h.TryStart <- tryStart
            h.TryEnd <- hs
            h.HandlerStart <- hs
            h.HandlerEnd <- he
            h.CatchType <- this.Imp exT
            mdef.Body.ExceptionHandlers.Add h
        else emitBody ()
        il.Append ctx.RetLabel
        match retLocal with
        | Some rl -> il.Emit(OpCodes.Ldloc, rl)
        | None -> ()
        il.Emit(OpCodes.Ret)
        // Lambdas defined here
        match env with
        | Some e ->
            let envGm (p: GenericParam) =
                match List.tryFindIndex (fun g -> obj.ReferenceEquals(g, p)) rootGenerics with
                | Some i -> e.Def.GenericParameters.[i] :> TypeReference
                | None -> this.DeclGM p
            for li in func.Lambdas do
                let m = lambdaDefs.[li.Id]
                let ret = match li.ReturnType with TError -> tObject | t -> t
                this.EmitFunc li.Func li.Body m owner rootGenerics envGm true ret false
        | None -> ()

    member this.EmitAccessor (ms: MethodSym) (mdef: MethodDefinition) =
        let il = mdef.Body.GetILProcessor()
        let u = ms.Owner
        let selfArgs = u.GenericParams |> List.map TParam
        match ms.Kind with
        | MkGetter p ->
            match p.Backing with
            | Some f ->
                let fr = this.FieldRef this.DeclGM (FUser (f, selfArgs))
                if ms.IsStatic then il.Emit(OpCodes.Ldsfld, fr)
                else
                    il.Emit(OpCodes.Ldarg_0)
                    il.Emit(OpCodes.Ldfld, fr)
                il.Emit(OpCodes.Ret)
            | None -> ()
        | MkSetter p ->
            match p.Backing with
            | Some f ->
                let fr = this.FieldRef this.DeclGM (FUser (f, selfArgs))
                if ms.IsStatic then
                    il.Emit(OpCodes.Ldarg_0)
                    il.Emit(OpCodes.Stsfld, fr)
                else
                    il.Emit(OpCodes.Ldarg_0)
                    il.Emit(OpCodes.Ldarg_1)
                    il.Emit(OpCodes.Stfld, fr)
                il.Emit(OpCodes.Ret)
            | None -> ()
        | MkNormal -> ()

    member this.EmitBodies () =
        for u in check.Types do
            let td = typeDefs.[u]
            for ms in u.Methods do
                let mdef = methodDefs.[ms]
                match ms.Body with
                | :? BoundFunc as bf ->
                    let rootGenerics = (if ms.ExtensionOf.IsSome && u.Kind = KModule then [] else u.GenericParams) @ ms.GenericParams
                    let retT = match ms.ReturnType with TNil -> TVoid | t -> t
                    let selfIsStructRef = u.IsValueType && not ms.IsStatic
                    try
                        this.EmitFunc bf.Func bf.Body mdef td rootGenerics this.DeclGM false retT selfIsStructRef
                    with EmitFailure err ->
                        let err =
                            match err with
                            | Unsupported (w, sp) when sp.Line = 0 -> Unsupported (w + " (in '" + ms.Name + "')", ms.Span)
                            | e -> e
                        diags.Add(toDiagnostic err)
                | _ ->
                    match ms.Kind with
                    | MkGetter p | MkSetter p when not ms.IsAbstract && p.Backing.IsSome ->
                        this.EmitAccessor ms mdef
                    | _ ->
                        if not ms.IsAbstract && not mdef.IsAbstract then
                            // nothing to emit (e.g. a structural template never specialised): throw
                            let il = mdef.Body.GetILProcessor()
                            il.Emit(OpCodes.Ldstr, "Method '" + ms.Name + "' has no body")
                            il.Emit(OpCodes.Newobj, md.ImportReference(typeof<NotImplementedException>.GetConstructor([| typeof<string> |])))
                            il.Emit(OpCodes.Throw)

    /// Custom attribute blobs need Cecil's own references for primitive types.
    member this.Canon (t: TypeReference) : TypeReference =
        let ts = md.TypeSystem
        match t.FullName with
        | "System.String" -> ts.String
        | "System.Object" -> ts.Object
        | "System.Boolean" -> ts.Boolean
        | "System.Int32" -> ts.Int32
        | "System.Int64" -> ts.Int64
        | "System.Double" -> ts.Double
        | "System.Single" -> ts.Single
        | "System.Byte" -> ts.Byte
        | "System.SByte" -> ts.SByte
        | "System.Int16" -> ts.Int16
        | "System.UInt16" -> ts.UInt16
        | "System.UInt32" -> ts.UInt32
        | "System.UInt64" -> ts.UInt64
        | "System.Char" -> ts.Char
        | _ -> t

    member this.AttrArg (pt: TypeReference) (rt: ResolvedType) (v: obj) : CustomAttributeArgument =
        let pt = this.Canon pt
        let value (t: ResolvedType) (v: obj) : TypeReference * obj =
            match v with
            | :? ResolvedType as ty -> this.Imp typeof<Type>, box (this.TypeRef this.DeclGM ty)
            | _ ->
                match t with
                | TNet (c, []) when c.IsEnum -> this.Imp c, Convert.ChangeType(v, Enum.GetUnderlyingType c)
                | TUser (u, []) when u.Kind = KEnum -> (this.TypeRef this.DeclGM t), Convert.ChangeType(v, u.EnumUnderlying)
                | TNet (c, []) when c.IsPrimitive && not (isNull v) -> this.Imp c, Convert.ChangeType(v, c)
                | _ when Emitter.IsSymbolType t -> this.Imp typeof<string>, v
                | _ -> this.TypeRef this.DeclGM (stripNullable t), v
        if pt.FullName = "System.Object" then
            let vt, vv =
                match v with
                | null -> this.Imp typeof<string>, null
                | :? string -> this.Imp typeof<string>, v
                | _ -> value (match v with :? ResolvedType -> rt | _ -> fromClrClosed (v.GetType())) v
            CustomAttributeArgument(pt, box (CustomAttributeArgument(this.Canon vt, vv)))
        else
            let _, vv = value rt v
            CustomAttributeArgument(pt, vv)

    member this.EmitAttributes () =
        let build (a: AttrData) : CustomAttribute option =
            let isSerializable = match a.AttrType with TNet (t, _) -> t = typeof<SerializableAttribute> | _ -> false
            if isSerializable then None
            else
                let raw = this.MethodRef this.DeclGM a.Ctor
                let ctor = MethodReference(".ctor", md.TypeSystem.Void, raw.DeclaringType)
                ctor.HasThis <- true
                for p in raw.Parameters do ctor.Parameters.Add(ParameterDefinition(this.Canon p.ParameterType))
                let ca = CustomAttribute(ctor)
                a.Args |> List.iteri (fun i (rt, v) ->
                    ca.ConstructorArguments.Add(this.AttrArg ctor.Parameters.[i].ParameterType rt v))
                for name, isField, rt, v in a.Named do
                    let pt = this.TypeRef this.DeclGM (match rt with t when Emitter.IsSymbolType t -> tString | t -> stripNullable t)
                    let na = CustomAttributeNamedArgument(name, this.AttrArg pt rt v)
                    if isField then ca.Fields.Add na else ca.Properties.Add na
                Some ca
        for kv in check.Attributes do
            let targets : Mono.Collections.Generic.Collection<CustomAttribute> option =
                match kv.Key with
                | :? UserType as u ->
                    if kv.Value |> List.exists (fun a -> match a.AttrType with TNet (t, _) -> t = typeof<SerializableAttribute> | _ -> false) then
                        typeDefs.[u].IsSerializable <- true
                    Some typeDefs.[u].CustomAttributes
                | :? MethodSym as m when methodDefs.ContainsKey m -> Some methodDefs.[m].CustomAttributes
                | :? PropSym as p ->
                    typeDefs.[p.Owner].Properties |> Seq.tryFind (fun x -> x.Name = p.ILName) |> Option.map (fun x -> x.CustomAttributes)
                | :? FieldSym as f when fieldDefs.ContainsKey f -> Some fieldDefs.[f].CustomAttributes
                | _ -> None
            match targets with
            | Some coll ->
                for a in kv.Value do
                    match build a with
                    | Some ca -> coll.Add ca
                    | None -> ()
            | None -> ()

    /// Interface methods implemented under another IL name (a getter for a protocol method).
    member this.DeclareOverrides () =
        for u in check.Types do
            for ms in u.Methods do
                for r in ms.Implements do
                    let target =
                        match r with
                        | MUser (im, _, _) when im.Owner.Kind = KProtocol && im.ILName <> ms.ILName -> Some r
                        | MNet (im, _, _) when im.DeclaringType.IsInterface && im.Name <> ms.ILName -> Some r
                        | _ -> None
                    match target with
                    | Some r -> methodDefs.[ms].Overrides.Add(this.MethodRef this.DeclGM r)
                    | None -> ()

    member this.Run () : EmitResult =
        try
            this.DeclareTypes ()
            this.DeclareMembers ()
            this.DeclareOverrides ()
            this.EmitAttributes ()
            this.EmitBodies ()
            match check.EntryPoint with
            | Some m when methodDefs.ContainsKey m -> md.EntryPoint <- methodDefs.[m]
            | _ -> ()
        with EmitFailure err -> diags.Add(toDiagnostic err)
        { Assembly = asm; Diagnostics = List.ofSeq diags }

/// Emits IL for a checked program.
let emit (check: CheckResult) (options: CompilerOptions) : EmitResult =
    Emitter(check, options).Run()

let writeAssembly (result: EmitResult) (outputPath: string) =
    result.Assembly.Write(outputPath, WriterParameters())
