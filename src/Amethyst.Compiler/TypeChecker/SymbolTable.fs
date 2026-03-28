module Amethyst.Compiler.TypeChecker.SymbolTable

open Types

// ---------------------------------------------------------------------------
// Method signature
// ---------------------------------------------------------------------------

type ParamInfo = {
    Name      : string
    Type      : ResolvedType
    IsKeyword : bool
    IsVariadic: bool
    Default   : bool
}

type MethodSignature = {
    Name       : string
    Params     : ParamInfo list
    ReturnType : ResolvedType
    IsStatic   : bool
    IsAsync    : bool
    IsAbstract : bool
    Visibility : string   // "public" | "private" | "protected" | "internal"
}

// ---------------------------------------------------------------------------
// Type definition
// ---------------------------------------------------------------------------

type TypeKind = Class | Struct | Enum | Protocol | Mixin | Extension

type TypeDef = {
    Kind       : TypeKind
    Name       : string
    FullName   : string
    TypeParams : string list
    Parent     : ResolvedType option
    Implements : ResolvedType list
    Methods    : Map<string, MethodSignature list>
    Properties : Map<string, ResolvedType * ResolvedType>  // name → (getter type, setter type)
    Fields     : Map<string, ResolvedType>
}

// ---------------------------------------------------------------------------
// Scope chain (immutable; child scope prepends to parent)
// ---------------------------------------------------------------------------

type Scope = {
    Locals      : Map<string, ResolvedType>
    TypeParams  : Map<string, ResolvedType>
    CurrentType : TypeDef option
    CurrentMethod: MethodSignature option
    NullSafety  : bool
    IsAsync     : bool
    Parent      : Scope option
}

let emptyScope nullSafety = {
    Locals = Map.empty; TypeParams = Map.empty
    CurrentType = None; CurrentMethod = None
    NullSafety = nullSafety; IsAsync = false
    Parent = None
}

let childScope parent = { parent with Locals = Map.empty; TypeParams = Map.empty; Parent = Some parent }

let rec lookupLocal (scope: Scope) (name: string) : ResolvedType option =
    match Map.tryFind name scope.Locals with
    | Some t -> Some t
    | None ->
        match scope.Parent with
        | Some p -> lookupLocal p name
        | None   -> None

let bindLocal (scope: Scope) (name: string) (t: ResolvedType) =
    { scope with Locals = Map.add name t scope.Locals }

// ---------------------------------------------------------------------------
// Global symbol table
// ---------------------------------------------------------------------------

type SymbolTable = {
    Types      : Map<string, TypeDef>
    Extensions : Map<string, MethodSignature list>
}

let empty = { Types = Map.empty; Extensions = Map.empty }

let registerType (table: SymbolTable) (def: TypeDef) =
    { table with Types = Map.add def.FullName def table.Types }

let lookupType (table: SymbolTable) (name: string) : TypeDef option =
    Map.tryFind name table.Types

let builtinTypes : SymbolTable =
    // Register primitive types
    let mkPrim name = {
        Kind = Class; Name = name; FullName = name
        TypeParams = []; Parent = None; Implements = []
        Methods = Map.empty; Properties = Map.empty; Fields = Map.empty
    }
    let primitives = ["Int"; "Long"; "Float"; "Double"; "Bool"; "String"; "Char"; "Symbol";
                      "Nil"; "Void"; "Never"; "Any"; "Byte"; "UByte"; "UInt"; "ULong";
                      "Range"; "Regex"]
    let types = primitives |> List.fold (fun m n -> Map.add n (mkPrim n) m) Map.empty
    { Types = types; Extensions = Map.empty }
