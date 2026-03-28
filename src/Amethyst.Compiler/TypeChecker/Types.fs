module Amethyst.Compiler.TypeChecker.Types

/// The resolved type system used internally by the type checker.
/// These are produced by resolving `TypeRef` AST nodes against the symbol table.
type ResolvedType =
    | TInt | TLong | TFloat | TDouble | TBool | TString | TChar
    | TByte | TUByte | TUInt | TULong
    | TSymbol | TNil | TVoid | TNever | TAny
    | TArray    of element: ResolvedType
    | THash     of key: ResolvedType * value: ResolvedType
    | TTuple    of items: ResolvedType list
    | TRange
    | TRegex
    | TClass    of name: string * typeArgs: ResolvedType list
    | TStruct   of name: string * typeArgs: ResolvedType list
    | TEnum     of name: string
    | TProtocol of name: string * typeArgs: ResolvedType list
    | TMixin    of name: string * typeArgs: ResolvedType list
    | TFunction of ``params``: ResolvedType list * ret: ResolvedType * receiver: ResolvedType option
    | TNullable of inner: ResolvedType
    | TTypeParam of name: string
    | TTask     of inner: ResolvedType   // async return type
    | TPending                           // return type not yet resolved (private method)
    | TError    of message: string       // placeholder when resolution failed

let isNullable = function TNullable _ | TNil | TAny -> true | _ -> false

let rec displayName = function
    | TInt -> "Int" | TLong -> "Long" | TFloat -> "Float" | TDouble -> "Double"
    | TBool -> "Bool" | TString -> "String" | TChar -> "Char"
    | TByte -> "Byte" | TUByte -> "UByte" | TUInt -> "UInt" | TULong -> "ULong"
    | TSymbol -> "Symbol" | TNil -> "Nil" | TVoid -> "Void" | TNever -> "Never" | TAny -> "Any"
    | TArray e -> "Array[" + displayName e + "]"
    | THash (k, v) ->
        let sep = ", "
        "Hash[" + displayName k + sep + displayName v + "]"
    | TTuple items ->
        let sep = ", "
        "Tuple[" + (items |> List.map displayName |> String.concat sep) + "]"
    | TRange -> "Range" | TRegex -> "Regex"
    | TClass (n, []) -> n
    | TClass (n, args) ->
        let sep = ", "
        n + "[" + (args |> List.map displayName |> String.concat sep) + "]"
    | TStruct (n, []) -> n
    | TStruct (n, args) ->
        let sep = ", "
        n + "[" + (args |> List.map displayName |> String.concat sep) + "]"
    | TEnum n -> n
    | TProtocol (n, _) -> n
    | TMixin (n, _) -> n
    | TFunction (ps, r, None) ->
        let sep = ", "
        "(" + (ps |> List.map displayName |> String.concat sep) + ") -> " + displayName r
    | TFunction (ps, r, Some recv) ->
        let sep = ", "
        "(" + (ps |> List.map displayName |> String.concat sep) + ") -> " + displayName r + " with " + displayName recv
    | TNullable i -> displayName i + "?"
    | TTypeParam n -> n
    | TTask i -> "Task[" + displayName i + "]"
    | TPending -> "<pending>"
    | TError m -> "<error: " + m + ">"
