module Amethyst.Compiler.TypeChecker.TypeOps

open System
open System.Reflection
open Amethyst.Compiler.TypeChecker.Types
open Amethyst.Compiler.TypeChecker.NetInterop

// ---------------------------------------------------------------------------
// Substitution, supertypes, conversions and unification
// ---------------------------------------------------------------------------

/// Replaces type parameters using `f` (None leaves the parameter alone).
let rec substParams (f: GenericParam -> ResolvedType option) (t: ResolvedType) : ResolvedType =
    let go = substParams f
    match t with
    | TParam p -> match f p with Some r -> r | None -> t
    | TNet (d, args) -> TNet (d, List.map go args)
    | TUser (u, args) -> TUser (u, List.map go args)
    | TFunc (ps, r, recv) -> TFunc (List.map go ps, go r, Option.map go recv)
    | TNullable i ->
        match go i with
        | TNullable x -> TNullable x
        // `T?` of an unconstrained parameter is T's default in .NET: a value type stays as it is
        | x when isOpenGeneric i && isValueType x -> x
        | x -> TNullable x
    | TArr e -> TArr (go e)
    | _ -> t

let rec substVars (vars: ResolvedType option array) (t: ResolvedType) : ResolvedType =
    let go = substVars vars
    match t with
    | TVar i -> (if i < vars.Length then vars.[i] else None) |> Option.defaultValue t
    | TNet (d, args) -> TNet (d, List.map go args)
    | TUser (u, args) -> TUser (u, List.map go args)
    | TFunc (ps, r, recv) -> TFunc (List.map go ps, go r, Option.map go recv)
    | TNullable i ->
        match go i with
        | TNullable x -> TNullable x
        | x when not (isValueType x) && (match x with TParam _ -> false | _ -> true) -> TNullable x
        | x -> TNullable x
    | TArr e -> TArr (go e)
    | _ -> t

let rec containsVars (t: ResolvedType) =
    match t with
    | TVar _ -> true
    | TNet (_, args) | TUser (_, args) -> List.exists containsVars args
    | TFunc (ps, r, recv) -> List.exists containsVars ps || containsVars r || (recv |> Option.exists containsVars)
    | TNullable i | TArr i -> containsVars i
    | _ -> false

/// Maps a user type's generic parameters to the given arguments.
let userSubst (u: UserType) (args: ResolvedType list) =
    if args.IsEmpty then id
    else
        substParams (fun p ->
            if p.IsMethodParam then None
            else
                match u.GenericParams |> List.tryFindIndex (fun g -> obj.ReferenceEquals(g, p)) with
                | Some i when i < args.Length -> Some args.[i]
                | _ -> None)

/// Direct supertypes (base type then interfaces).
let directSupertypes (t: ResolvedType) : ResolvedType list =
    match t with
    | TNet (ty, args) -> netSupertypes ty args
    | TUser (u, args) ->
        let s = userSubst u args
        let baseT =
            match u.BaseType with
            | Some b -> [s b]
            | None ->
                match u.Kind with
                | KStruct -> [net typeof<ValueType>]
                | KEnum -> [net typeof<Enum>]
                | KProtocol -> []
                | _ -> [tObject]
        baseT @ (u.Interfaces |> List.map s)
    | TParam p -> p.Bounds @ [tObject]
    | TArr e ->
        [ net typeof<Array>
          TNet (typedefof<Collections.Generic.IList<_>>, [e])
          TNet (typedefof<Collections.Generic.IEnumerable<_>>, [e]) ]
    | TFunc _ -> [net typeof<Delegate>]
    | TNullable i -> [tObject]
    | _ -> []

/// All supertypes, nearest first, without duplicates.
let allSupertypes (t: ResolvedType) : ResolvedType list =
    let seen = Collections.Generic.List<ResolvedType>()
    let rec walk t =
        for s in directSupertypes t do
            if not (seen.Contains s) then
                seen.Add s
                walk s
    walk t
    if not (seen.Contains tObject) && t <> tObject then seen.Add tObject
    List.ofSeq seen

/// Finds `t` or a supertype of it whose definition matches `defOf`.
let findSupertype (pred: ResolvedType -> bool) (t: ResolvedType) =
    if pred t then Some t else allSupertypes t |> List.tryFind pred

let sameDefinition (a: ResolvedType) (b: ResolvedType) =
    match a, b with
    | TNet (x, xs), TNet (y, ys) -> x = y && xs.Length = ys.Length
    | TUser (x, _), TUser (y, _) -> obj.ReferenceEquals(x, y)
    | TArr _, TArr _ -> true
    | TFunc (a, _, ra), TFunc (b, _, rb) -> a.Length = b.Length && ra.IsSome = rb.IsSome
    | _ -> false

/// The element type of an enumerable type, if any.
let elementType (t: ResolvedType) : ResolvedType option =
    match t with
    | TArr e -> Some e
    | _ ->
        let ienum = typedefof<Collections.Generic.IEnumerable<_>>
        match findSupertype (function TNet (d, [_]) -> d = ienum | _ -> false) t with
        | Some (TNet (_, [e])) -> Some e
        | _ -> None

// ---------------------------------------------------------------------------
// Unification (type inference for generic calls)
// ---------------------------------------------------------------------------

/// Infers type variables in `pattern` from `actual`. Returns false on a clash.
let rec unify (vars: ResolvedType option array) (pattern: ResolvedType) (actual: ResolvedType) : bool =
    match pattern, actual with
    | _, TError | _, TNever -> true
    | TVar i, _ ->
        match vars.[i] with
        | None ->
            (match actual with
             | TNil -> ()
             | _ -> vars.[i] <- Some actual)
            true
        | Some existing ->
            if existing = actual then true
            else
                // Allow nullable/non-nullable mixes and numeric widening to settle on the wider
                match existing, actual with
                | TNullable a, b | b, TNullable a when a = b -> vars.[i] <- Some (TNullable a); true
                | _ -> true
    | TNullable p, TNullable a -> unify vars p a
    | TNullable p, TNil -> true
    | TNullable p, a -> unify vars p a
    | TArr p, TArr a -> unify vars p a
    | TFunc (pps, pr, precv), TFunc (aps, ar, arecv) when pps.Length = aps.Length ->
        let ok1 = List.forall2 (unify vars) pps aps
        let ok2 = match pr, ar with
                  | TVoid, _ -> true
                  | _, TVoid -> (match pr with TVar _ -> false | _ -> true)
                  | _ -> unify vars pr ar
        let ok3 = match precv, arecv with
                  | Some p, Some a -> unify vars p a
                  | _ -> true
        ok1 && ok2 && ok3
    | (TNet (_, pargs) | TUser (_, pargs)), _ when not pargs.IsEmpty ->
        match findSupertype (sameDefinition pattern) actual with
        | Some (TNet (_, aargs)) | Some (TUser (_, aargs)) when aargs.Length = pargs.Length ->
            List.forall2 (unify vars) pargs aargs
        | _ -> true
    | _ -> true

// ---------------------------------------------------------------------------
// Numeric types and implicit conversions
// ---------------------------------------------------------------------------

/// Implicit numeric conversions, following C#.
let numericWidening : (Type * Type list) list =
    [ typeof<sbyte>, [typeof<int16>; typeof<int>; typeof<int64>; typeof<single>; typeof<double>; typeof<decimal>]
      typeof<byte>, [typeof<int16>; typeof<uint16>; typeof<int>; typeof<uint32>; typeof<int64>; typeof<uint64>; typeof<single>; typeof<double>; typeof<decimal>]
      typeof<int16>, [typeof<int>; typeof<int64>; typeof<single>; typeof<double>; typeof<decimal>]
      typeof<uint16>, [typeof<int>; typeof<uint32>; typeof<int64>; typeof<uint64>; typeof<single>; typeof<double>; typeof<decimal>]
      typeof<char>, [typeof<uint16>; typeof<int>; typeof<uint32>; typeof<int64>; typeof<uint64>; typeof<single>; typeof<double>; typeof<decimal>]
      typeof<int>, [typeof<int64>; typeof<single>; typeof<double>; typeof<decimal>]
      typeof<uint32>, [typeof<int64>; typeof<uint64>; typeof<single>; typeof<double>; typeof<decimal>]
      typeof<int64>, [typeof<single>; typeof<double>; typeof<decimal>]
      typeof<uint64>, [typeof<single>; typeof<double>; typeof<decimal>]
      typeof<single>, [typeof<double>] ]

let numericTypes =
    Collections.Generic.HashSet<Type>(
        [ typeof<sbyte>; typeof<byte>; typeof<int16>; typeof<uint16>; typeof<int>; typeof<uint32>
          typeof<int64>; typeof<uint64>; typeof<single>; typeof<double>; typeof<decimal>; typeof<char> ])

let isNumeric (t: ResolvedType) =
    match t with
    | TNet (ty, []) -> numericTypes.Contains ty && ty <> typeof<char>
    | _ -> false

let isIntegral (t: ResolvedType) =
    match t with
    | TNet (ty, []) ->
        ty = typeof<int> || ty = typeof<int64> || ty = typeof<byte> || ty = typeof<sbyte>
        || ty = typeof<int16> || ty = typeof<uint16> || ty = typeof<uint32> || ty = typeof<uint64>
    | _ -> false

let widensTo (src: Type) (dst: Type) =
    numericWidening |> List.exists (fun (s, ds) -> s = src && List.contains dst ds)

/// The type both operands of a binary numeric operator are promoted to (C# rules).
let promote (a: ResolvedType) (b: ResolvedType) : ResolvedType option =
    match a, b with
    | TNet (x, []), TNet (y, []) when numericTypes.Contains x && numericTypes.Contains y ->
        let small (t: Type) = t = typeof<sbyte> || t = typeof<byte> || t = typeof<int16> || t = typeof<uint16> || t = typeof<char>
        let x = if small x then typeof<int> else x
        let y = if small y then typeof<int> else y
        if x = y then Some (net x)
        elif widensTo x y then Some (net y)
        elif widensTo y x then Some (net x)
        elif (x = typeof<uint32> && y = typeof<int>) || (x = typeof<int> && y = typeof<uint32>) then Some tLong
        else None
    | _ -> None

let isEnum (t: ResolvedType) =
    match t with
    | TNet (ty, []) -> ty.IsEnum
    | TUser (u, _) -> u.Kind = KEnum
    | _ -> false
