module Amethyst.Compiler.TypeChecker.Types

open System
open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.Parser.Ast

// ---------------------------------------------------------------------------
// Resolved types and symbols
//
// A resolved type is either a .NET type known through reflection (`TNet`, which also
// covers the built-in types such as Int and String), a type declared in the program
// being compiled (`TUser`), or one of the Amethyst-only types (functions, nullability,
// Nil, Void, Never).
// ---------------------------------------------------------------------------

type UserKind =
    | KClass
    | KStruct
    | KEnum          // simple enum → System.Enum
    | KComplexEnum   // enum with data → sealed class with one instance per case
    | KProtocol      // → interface
    | KMixin         // members are copied into including types; static members live here
    | KModule        // holds top-level methods and constants (`Program`)

[<NoComparison; ReferenceEquality>]
type GenericParam = {
    Name : string
    Index : int
    /// True for a method's type parameter, false for a type's
    IsMethodParam : bool
    mutable Bounds : ResolvedType list
    mutable Kinds : string list    // "class" | "struct" | "new"
}

and [<NoComparison; CustomEquality>] ResolvedType =
    /// A .NET type. When `args` is non-empty, `t` is the generic type definition.
    | TNet of t: Type * args: ResolvedType list
    | TUser of def: UserType * args: ResolvedType list
    | TParam of GenericParam
    /// An inference variable (a method type parameter during overload resolution)
    | TVar of int
    /// (params) -> ret [with receiver]
    | TFunc of ``params``: ResolvedType list * ret: ResolvedType * receiver: ResolvedType option
    | TNullable of ResolvedType
    /// A CLI array, `T[]`
    | TArr of ResolvedType
    | TNil
    | TVoid
    | TNever
    | TError
    override this.Equals(o) =
        match o with
        | :? ResolvedType as other ->
            match this, other with
            | TNet (a, xs), TNet (b, ys) -> a = b && xs = ys
            | TUser (a, xs), TUser (b, ys) -> obj.ReferenceEquals(a, b) && xs = ys
            | TParam a, TParam b -> obj.ReferenceEquals(a, b)
            | TVar a, TVar b -> a = b
            | TFunc (a, r, x), TFunc (b, s, y) -> a = b && r = s && x = y
            | TNullable a, TNullable b -> a = b
            | TArr a, TArr b -> a = b
            | TNil, TNil | TVoid, TVoid | TNever, TNever | TError, TError -> true
            | _ -> false
        | _ -> false
    override this.GetHashCode() =
        match this with
        | TNet (t, xs) -> t.GetHashCode() ^^^ List.length xs
        | TUser (u, _) -> LanguagePrimitives.PhysicalHash u
        | TNullable i -> 17 + i.GetHashCode()
        | other -> (sprintf "%A" (other.GetType().Name)).GetHashCode()

/// A type declared in the program.
and [<AllowNullLiteral>] UserType(name: string, ns: string, kind: UserKind) =
    member val Name = name with get, set
    member val Namespace = ns
    member val Kind = kind with get, set
    member val GenericParams : GenericParam list = [] with get, set
    member val BaseType : ResolvedType option = None with get, set
    member val Interfaces : ResolvedType list = [] with get, set
    member val Methods = ResizeArray<MethodSym>()
    member val Fields = ResizeArray<FieldSym>()
    member val Properties = ResizeArray<PropSym>()
    member val IsAbstract = false with get, set
    member val Visibility = Public with get, set
    member val Attributes : Attribute list = [] with get, set
    member val Span = zeroSpan "" with get, set
    /// Simple enums: (case name, value)
    member val EnumCases = ResizeArray<string * int64>()
    member val EnumUnderlying : Type = typeof<int> with get, set
    member val IsFlags = false with get, set
    /// Complex enums: (case name, constructor args)
    member val ComplexCases = ResizeArray<string * Expr list>()
    /// Opted in to `method_missing` dispatch
    member val DynamicMessages = false with get, set
    /// Mixins included (instance members copied in)
    member val Includes = ResizeArray<UserType * ResolvedType list>()
    /// The type this one is nested in, for nested names (unused for now)
    member val IsStaticModule = false with get, set
    member this.FullName = if String.IsNullOrEmpty this.Namespace then this.Name else this.Namespace + "." + this.Name
    member this.IsValueType = this.Kind = KStruct || this.Kind = KEnum
    member this.IsInterface = this.Kind = KProtocol
    override this.ToString() = this.Name

and ParamSym = {
    Name : string
    mutable Type : ResolvedType
    Kind : ParamKind
    Default : Expr option
    /// `@name` shorthand: assigns the instance variable
    IvarShorthand : bool
}

and MethodKind =
    | MkNormal
    | MkGetter of PropSym
    | MkSetter of PropSym

and [<AllowNullLiteral>] MethodSym(name: string, owner: UserType) =
    member val Name = name with get, set
    member val ILName = name with get, set
    member val Owner = owner with get, set
    member val Params : ParamSym list = [] with get, set
    member val ReturnType = TVoid with get, set
    member val IsStatic = false with get, set
    member val IsAbstract = false with get, set
    member val IsVirtual = false with get, set
    member val IsCtor = false with get, set
    member val IsAsync = false with get, set
    member val IsOperator = false with get, set
    member val Visibility = Public with get, set
    member val GenericParams : GenericParam list = [] with get, set
    member val Decl : MethodDef option = None with get, set
    /// Type substitutions in force while binding the body (mixin type arguments)
    member val TypeEnv : Map<string, ResolvedType> = Map.empty with get, set
    /// The mixin the body came from, if copied
    member val FromMixin : UserType = null with get, set
    member val Kind = MkNormal with get, set
    /// For an extension method: the extended type (the first IL parameter is `self`)
    member val ExtensionOf : ResolvedType option = None with get, set
    /// Explicit interface implementations
    member val Implements = ResizeArray<MethodRef>() with get, set
    member val Attributes : Attribute list = [] with get, set
    /// 0 = not bound, 1 = binding, 2 = bound
    member val BindState = 0 with get, set
    member val ReturnInferred = false with get, set
    /// Untyped (structural) parameters: specialised per argument types
    member val Specializations = ResizeArray<ResolvedType list * MethodSym>() with get, set
    member val IsStructuralTemplate = false with get, set
    member val Span = zeroSpan "" with get, set
    member val Body : obj = null with get, set   // BoundFunc, set by the binder
    override this.ToString() = owner.Name + "#" + name

and FieldSym = {
    Name : string
    ILName : string
    mutable Type : ResolvedType
    Owner : UserType
    IsStatic : bool
    IsConst : bool
    mutable Initializer : Expr option
    Visibility : Visibility
    Attributes : Attribute list
}

and PropSym = {
    Name : string
    ILName : string
    mutable Type : ResolvedType
    Owner : UserType
    mutable Getter : MethodSym
    mutable Setter : MethodSym
    mutable Backing : FieldSym option
    IsStatic : bool
    Attributes : Attribute list
}

/// A resolved attribute: constructor, constant arguments and named property/field values.
and AttrData = {
    Ctor : MethodRef
    AttrType : ResolvedType
    Args : (ResolvedType * obj) list
    /// name, is a field, type, value
    Named : (string * bool * ResolvedType * obj) list
}

and MethodRef =
    /// A method of a program type, with the declaring type's and the method's type arguments
    | MUser of MethodSym * declArgs: ResolvedType list * methodArgs: ResolvedType list
    /// A .NET method or constructor (taken from the generic type definition when the
    /// declaring type is generic), the declaring type, and the method's type arguments
    | MNet of Reflection.MethodBase * declType: ResolvedType * methodArgs: ResolvedType list

and FieldRef =
    | FUser of FieldSym * declArgs: ResolvedType list
    | FNet of Reflection.FieldInfo * declType: ResolvedType

// ---------------------------------------------------------------------------
// Well-known types
// ---------------------------------------------------------------------------

let net (t: Type) = TNet (t, [])
let tInt = net typeof<int>
let tLong = net typeof<int64>
let tFloat = net typeof<double>
let tSingle = net typeof<single>
let tDecimal = net typeof<decimal>
let tBool = net typeof<bool>
let tString = net typeof<string>
let tChar = net typeof<char>
let tByte = net typeof<byte>
let tSByte = net typeof<sbyte>
let tShort = net typeof<int16>
let tUInt = net typeof<uint32>
let tULong = net typeof<uint64>
let tObject = net typeof<obj>
let tSymbol = net typeof<Amethyst.Runtime.Symbol>
let tRange = net typeof<Amethyst.Runtime.Range>
let tRegex = net typeof<Text.RegularExpressions.Regex>
let tType = net typeof<Type>
let tException = net typeof<exn>
let tArray elem = TNet (typedefof<Collections.Generic.List<_>>, [elem])
let tHash k v = TNet (typedefof<Collections.Generic.Dictionary<_, _>>, [k; v])

let tupleDefs =
    [| typedefof<ValueTuple<_>>; typedefof<ValueTuple<_, _>>; typedefof<ValueTuple<_, _, _>>
       typedefof<ValueTuple<_, _, _, _>>; typedefof<ValueTuple<_, _, _, _, _>>
       typedefof<ValueTuple<_, _, _, _, _, _>>; typedefof<ValueTuple<_, _, _, _, _, _, _>> |]

let tTuple (items: ResolvedType list) = TNet (tupleDefs.[items.Length - 1], items)

let isTupleDef (t: Type) = Array.contains t tupleDefs

let primitiveNames =
    dict [
        "Int", tInt; "Long", tLong; "Float", tFloat; "Double", tFloat; "Single", tSingle
        "Decimal", tDecimal; "Bool", tBool; "String", tString; "Char", tChar; "Byte", tByte
        "SByte", tSByte; "Short", tShort; "UInt", tUInt; "ULong", tULong; "Symbol", tSymbol
        "Any", tObject; "Range", tRange; "Regex", tRegex; "Type", tType
        "Int32", tInt; "Int64", tLong; "Boolean", tBool; "Object", tObject
    ]

let rec displayName (t: ResolvedType) : string =
    let join (ts: ResolvedType list) = ts |> List.map displayName |> String.concat ", "
    match t with
    | TNet (ty, args) ->
        let reverse = primitiveNames |> Seq.tryFind (fun kv -> kv.Value = t)
        match reverse with
        | Some kv -> kv.Key
        | None ->
            if ty = typedefof<Collections.Generic.List<_>> then "Array[" + join args + "]"
            elif ty = typedefof<Collections.Generic.Dictionary<_, _>> then "Hash[" + join args + "]"
            elif isTupleDef ty then "Tuple[" + join args + "]"
            else
                let n = ty.Name
                let n = match n.IndexOf('`') with -1 -> n | i -> n.Substring(0, i)
                if args.IsEmpty then n else n + "[" + join args + "]"
    | TUser (u, []) -> u.Name
    | TUser (u, args) -> u.Name + "[" + join args + "]"
    | TParam p -> p.Name
    | TVar i -> "?" + string i
    | TFunc (ps, r, None) -> "(" + join ps + ") -> " + displayName r
    | TFunc (ps, r, Some recv) -> "(" + join ps + ") -> " + displayName r + " with " + displayName recv
    | TNullable i -> displayName i + "?"
    | TArr e -> displayName e + "[]"
    | TNil -> "Nil"
    | TVoid -> "Void"
    | TNever -> "Never"
    | TError -> "<error>"

let isNullable = function TNullable _ | TNil -> true | _ -> false

let stripNullable = function TNullable t -> t | t -> t

let isError = function TError -> true | _ -> false
