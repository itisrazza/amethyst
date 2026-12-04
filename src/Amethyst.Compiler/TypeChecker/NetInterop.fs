module Amethyst.Compiler.TypeChecker.NetInterop

open System
open System.Reflection
open System.Collections.Generic
open Amethyst.Compiler.TypeChecker.Types

// ---------------------------------------------------------------------------
// Reflection over the .NET class library
// ---------------------------------------------------------------------------

/// The assemblies whose public types Amethyst code can use: the shared framework
/// and the Amethyst runtime libraries.
let private assemblies : Lazy<Assembly list> =
    lazy (
        let dir = Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()
        let framework =
            IO.Directory.GetFiles(dir, "*.dll")
            |> Array.choose (fun path ->
                let name = IO.Path.GetFileNameWithoutExtension path
                if name.StartsWith("System.") || name = "System" || name = "netstandard" || name = "mscorlib"
                   || name.StartsWith("Microsoft.") then
                    try Some (Assembly.Load(AssemblyName(name))) with _ -> None
                else None)
            |> Array.toList
        typeof<Amethyst.Runtime.Symbol>.Assembly :: typeof<Amethyst.Kernel>.Assembly :: framework)

let private typeIndex : Lazy<Dictionary<string, Type>> =
    lazy (
        let d = Dictionary<string, Type>()
        for a in assemblies.Value do
            let types =
                try a.GetExportedTypes()
                with
                | :? ReflectionTypeLoadException as e -> e.Types |> Array.filter (fun t -> not (isNull t))
                | _ -> [||]
            for t in types do
                if not (isNull t.FullName) && not t.IsNested && not (d.ContainsKey t.FullName) then
                    // Prefer the implementation over type-forwarding facades
                    d.[t.FullName] <- t
        d)

let private namespaceIndex : Lazy<HashSet<string>> =
    lazy (
        let set = HashSet<string>()
        for t in typeIndex.Value.Values do
            if not (isNull t.Namespace) then
                let parts = t.Namespace.Split('.')
                for i in 1 .. parts.Length do
                    set.Add(String.Join(".", parts, 0, i)) |> ignore
        set)

/// Finds a public .NET type by full name (generic types with their `N arity suffix).
let findType (fullName: string) : Type option =
    match typeIndex.Value.TryGetValue fullName with
    | true, t -> Some t
    | _ -> None

let isNamespace (ns: string) = namespaceIndex.Value.Contains ns

/// The static classes that provide Amethyst's library methods.
let libraryClasses : Lazy<Type list> =
    lazy (
        typeof<Amethyst.Kernel>.Assembly.GetExportedTypes()
        |> Array.filter (fun t -> t.GetCustomAttribute<Amethyst.Runtime.AmethystLibraryAttribute>() |> isNull |> not)
        |> Array.toList)

let amethystNameOf (m: MemberInfo) =
    match m.GetCustomAttribute<Amethyst.Runtime.AmethystNameAttribute>() with
    | null -> None
    | a -> Some a.OriginalName

// ---------------------------------------------------------------------------
// CLR type ↔ resolved type
// ---------------------------------------------------------------------------

let private funcDefs =
    [| typedefof<Func<_>>; typedefof<Func<_, _>>; typedefof<Func<_, _, _>>; typedefof<Func<_, _, _, _>>
       typedefof<Func<_, _, _, _, _>>; typedefof<Func<_, _, _, _, _, _>> |]
let private actionDefs =
    [| typeof<Action>; typedefof<Action<_>>; typedefof<Action<_, _>>; typedefof<Action<_, _, _>>
       typedefof<Action<_, _, _, _>>; typedefof<Action<_, _, _, _, _>> |]

let funcDef n = funcDefs.[n]
let actionDef n = actionDefs.[n]

/// Converts a CLR type to a resolved type. `subst` maps generic parameters.
let rec fromClr (subst: Type -> ResolvedType) (t: Type) : ResolvedType =
    if t.IsByRef then fromClr subst (t.GetElementType())
    elif t.IsGenericParameter then subst t
    elif t = typeof<Void> then TVoid
    elif t.IsArray then TArr (fromClr subst (t.GetElementType()))
    elif t.IsGenericType then
        let def = t.GetGenericTypeDefinition()
        let args = t.GetGenericArguments() |> Array.map (fromClr subst) |> Array.toList
        if def = typedefof<Nullable<_>> then TNullable args.Head
        elif Array.contains def funcDefs then
            let ps, r = List.splitAt (args.Length - 1) args
            TFunc (ps, r.Head, None)
        elif Array.contains def actionDefs then TFunc (args, TVoid, None)
        else TNet (def, args)
    elif t = typeof<Action> then TFunc ([], TVoid, None)
    else TNet (t, [])

let fromClrClosed (t: Type) = fromClr (fun p -> TNet (p, [])) t

/// The closed CLR type for a resolved type, when every part of it is a .NET type.
let rec clrOf (t: ResolvedType) : Type option =
    match t with
    | TNet (ty, []) -> Some ty
    | TNet (ty, args) ->
        let cargs = args |> List.map clrOf
        if cargs |> List.forall Option.isSome then
            try Some (ty.MakeGenericType(cargs |> List.map Option.get |> List.toArray)) with _ -> None
        else None
    | TArr e -> clrOf e |> Option.map (fun e -> e.MakeArrayType())
    | TNullable inner ->
        match clrOf inner with
        | Some c when c.IsValueType -> Some (typedefof<Nullable<_>>.MakeGenericType(c))
        | other -> other
    | TFunc (ps, r, recv) ->
        let all = (Option.toList recv @ ps)
        let cps = all |> List.map clrOf
        if cps |> List.forall Option.isSome then
            let cps = cps |> List.map Option.get
            match r with
            | TVoid | TNil ->
                if cps.IsEmpty then Some typeof<Action>
                else Some (actionDefs.[cps.Length].MakeGenericType(List.toArray cps))
            | _ ->
                match clrOf r with
                | Some cr -> Some (funcDefs.[cps.Length].MakeGenericType(List.toArray (cps @ [cr])))
                | None -> None
        else None
    | _ -> None

let rec isValueType (t: ResolvedType) =
    match t with
    | TNet (ty, _) -> ty.IsValueType
    | TUser (u, _) -> u.IsValueType
    | TNullable inner -> isValueType inner
    | TParam p -> List.contains "struct" p.Kinds
    | _ -> false

/// A type parameter not known to be a reference or a value type.
let isOpenGeneric (t: ResolvedType) =
    match t with
    | TParam p -> not (List.contains "struct" p.Kinds) && not (List.contains "class" p.Kinds)
    | _ -> false

let isReferenceType (t: ResolvedType) =
    match t with
    | TNet (ty, _) -> not ty.IsValueType
    | TUser (u, _) -> not u.IsValueType
    | TFunc _ | TArr _ -> true
    | TParam p -> List.contains "class" p.Kinds
    | _ -> false

/// Substitution of a generic type definition's parameters by the type's arguments.
let typeSubst (def: Type) (args: ResolvedType list) (methodVar: Type -> ResolvedType) : Type -> ResolvedType =
    let defArgs = if def.IsGenericTypeDefinition then def.GetGenericArguments() else [||]
    fun (p: Type) ->
        if p.IsGenericMethodParameter then methodVar p
        elif p.DeclaringType = def || (defArgs |> Array.exists (fun a -> a = p)) then
            let i = p.GenericParameterPosition
            if i < args.Length then args.[i] else TError
        else
            // Parameter of an enclosing type definition (base class or interface)
            let i = p.GenericParameterPosition
            if i < args.Length then args.[i] else TError

/// Base type and interfaces of a .NET type, expressed with the type's arguments.
let netSupertypes (ty: Type) (args: ResolvedType list) : ResolvedType list =
    let subst = typeSubst ty args (fun _ -> TError)
    let baseT = if isNull ty.BaseType then [] else [fromClr subst ty.BaseType]
    let ifaces = ty.GetInterfaces() |> Array.map (fromClr subst) |> Array.toList
    baseT @ ifaces

// ---------------------------------------------------------------------------
// Nullability of .NET signatures
// ---------------------------------------------------------------------------

let private nullCtx = NullabilityInfoContext()

/// The first byte of a [Nullable]/[NullableContext] attribute among `attrs`, if any.
let private nullableFlag (attrName: string) (attrs: CustomAttributeData seq) =
    attrs |> Seq.tryPick (fun a ->
        if a.AttributeType.FullName = attrName && a.ConstructorArguments.Count = 1 then
            match a.ConstructorArguments.[0].Value with
            | :? byte as b -> Some b
            | :? Collections.ObjectModel.ReadOnlyCollection<CustomAttributeTypedArgument> as bs when bs.Count > 0 ->
                match bs.[0].Value with :? byte as b -> Some b | _ -> None
            | _ -> None
        else None)

/// For a generic parameter, NullabilityInfoContext reports "nullable" unless the parameter
/// is constrained; read the attributes instead so that `T` and `T?` differ.
let private genericReturnIsNullable (m: MethodInfo) =
    let rp = m.ReturnParameter
    if rp.GetCustomAttributesData() |> Seq.exists (fun a -> a.AttributeType.Name = "MaybeNullAttribute") then true
    else
        match nullableFlag "System.Runtime.CompilerServices.NullableAttribute" (rp.GetCustomAttributesData()) with
        | Some b -> b = 2uy
        | None ->
            let ctxFlag =
                match nullableFlag "System.Runtime.CompilerServices.NullableContextAttribute" (m.GetCustomAttributesData()) with
                | Some b -> Some b
                | None ->
                    if isNull m.DeclaringType then None
                    else nullableFlag "System.Runtime.CompilerServices.NullableContextAttribute" (m.DeclaringType.GetCustomAttributesData())
            ctxFlag = Some 2uy

let returnIsNullable (m: MethodInfo) =
    if not (isNull m.DeclaringType) && m.DeclaringType.IsArray then false
    elif m.ReturnType.IsGenericParameter then (try genericReturnIsNullable m with _ -> false)
    else
    try
        let info = nullCtx.Create(m.ReturnParameter)
        info.ReadState = NullabilityState.Nullable
    with _ -> false

let propertyIsNullable (p: PropertyInfo) =
    if p.PropertyType.IsGenericParameter && not (isNull (p.GetGetMethod())) then returnIsNullable (p.GetGetMethod()) else
    try nullCtx.Create(p).ReadState = NullabilityState.Nullable with _ -> false

/// Whether a parameter accepts nil: annotated nullable, or declared without nullable annotations.
let paramAcceptsNull (p: ParameterInfo) =
    try nullCtx.Create(p).WriteState <> NullabilityState.NotNull with _ -> true
