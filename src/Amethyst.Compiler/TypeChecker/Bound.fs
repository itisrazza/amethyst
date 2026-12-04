module Amethyst.Compiler.TypeChecker.Bound

open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.TypeChecker.Types

// ---------------------------------------------------------------------------
// The bound tree: the checker's output and the emitter's input.
//
// Every name is resolved to a symbol, every call to a method, every implicit
// conversion is explicit, and every node carries its type. The emitter makes no
// typing decisions of its own.
// ---------------------------------------------------------------------------

[<AllowNullLiteral>]
type LocalSym(name: string, typ: ResolvedType, owner: FuncInfo) =
    member val Name = name
    member val Type = typ with get, set
    member val Owner = owner
    /// Referenced from a lambda nested in the owner: lives in the owner's closure environment
    member val IsCaptured = false with get, set
    /// IL parameter index (instance methods count `this` as 0), or -1 for a local
    member val ParamIndex = -1 with get, set
    /// The pseudo-local standing for `self`
    member val IsSelf = false with get, set
    /// The local holds an address (out/ref parameter)
    member val IsByRef = false with get, set
    override this.ToString() = name

and FuncKind =
    | FMethod of MethodSym
    | FLambda of LambdaInfo

/// A function body: a method or a lambda/block.
and [<AllowNullLiteral>] FuncInfo(kind: FuncKind, parent: FuncInfo) =
    member val Kind = kind with get, set
    member val Parent = parent
    member val Locals = ResizeArray<LocalSym>()
    member val Lambdas = ResizeArray<LambdaInfo>()
    member val Self : LocalSym = null with get, set
    /// Set when a block nested in this method uses `return`
    member val NonLocalReturnId = 0 with get, set
    member val ReturnType = TVoid with get, set
    member this.HasEnv = this.Locals |> Seq.exists (fun l -> l.IsCaptured)
    member this.IsLambda = match this.Kind with FLambda _ -> true | _ -> false

and LambdaInfo = {
    Id : int
    Params : LocalSym list
    mutable ReturnType : ResolvedType
    /// The delegate type, a TFunc (receiver first when present)
    mutable DelegateType : ResolvedType
    mutable Body : BExpr
    Func : FuncInfo
    /// A block (where `return` is non-local and `break` leaves the yielding call)
    IsBlock : bool
    IsAsync : bool
}

and ConvKind =
    /// Numeric conversion to the target primitive
    | CNumeric
    /// Value type to object/interface
    | CBox
    /// object/interface to value type, or to a type parameter
    | CUnbox
    /// T → Nullable<T> for value types
    | CWrapNullable
    /// Nullable<T> → T (after a nil check)
    | CUnwrapNullable
    /// Reference conversion checked at run time
    | CCast
    /// No IL needed (reference upcast, nullability change)
    | CNone

and LoopInfo = { Id : int }

and CatchClause = {
    ExnType : ResolvedType
    Binding : LocalSym
    Body : BExpr
}

and ListItem =
    | Item of BExpr
    | Splat of BExpr

and [<NoComparison; ReferenceEquality>] BExpr = { K : BKind; T : ResolvedType; Span : SourceSpan }

and BKind =
    | BNop
    | BConst of obj
    | BDefault
    | BSymbol of string
    | BLocal of LocalSym
    | BSetLocal of LocalSym * BExpr
    | BAddrOf of BExpr            // address of a local or field, for out/ref arguments
    | BThis
    | BField of BExpr option * FieldRef
    | BSetField of BExpr option * FieldRef * BExpr
    /// receiver (None for static), method, arguments, call virtually
    | BCall of BExpr option * MethodRef * BExpr list * bool
    /// A call through `base`: non-virtual call on `this`
    | BBaseCall of MethodRef * BExpr list
    /// new T(args); ctor None = default value (structs) or Activator (type parameters)
    | BNew of MethodRef option * BExpr list
    | BConv of BExpr * ConvKind
    | BSeq of BExpr list
    | BIf of BExpr * BExpr * BExpr
    /// cond (None = forever), body, step, loop
    | BLoop of BExpr option * BExpr * BExpr option * LoopInfo * condFirst: bool
    | BBreak of LoopInfo
    | BContinue of LoopInfo
    | BReturn of BExpr option
    | BThrow of BExpr
    | BRethrow
    | BTry of body: BExpr * catches: CatchClause list * elseBody: BExpr option * finallyBody: BExpr option * retry: bool
    | BRetry
    | BLambda of LambdaInfo
    /// A delegate for a method: target (None for static) and method
    | BMethodDelegate of BExpr option * MethodRef
    | BInvoke of BExpr * BExpr list
    | BIsInst of BExpr * ResolvedType
    | BAnd of BExpr * BExpr
    | BOr of BExpr * BExpr
    | BNot of BExpr
    /// Primitive arithmetic/bitwise: op, left, right (both already of type T)
    | BBinOp of string * BExpr * BExpr
    | BUnOp of string * BExpr
    /// Primitive comparison producing Bool: op, left, right (same numeric type)
    | BCompare of string * BExpr * BExpr
    /// x == nil (or != nil when false)
    | BIsNull of BExpr * bool
    /// Evaluate the value into a temporary, then the body
    | BLet of LocalSym * BExpr * BExpr
    | BNewList of ResolvedType * ListItem list
    | BNewDict of ResolvedType * ResolvedType * (BExpr * BExpr) list
    | BNewArray of ResolvedType * BExpr list
    | BTypeOf of ResolvedType
    /// `return` inside a block: throw ControlFlowReturnException(id, value)
    | BNonLocalReturn of int * BExpr option
    /// `break` inside a block: throw ControlFlowBreakException(id, value)
    | BNonLocalBreak of int * BExpr option
    /// A call whose block may `break`: catch ControlFlowBreakException(id)
    | BCatchBreak of int * BExpr
    /// `await task` (run synchronously)
    | BAwait of BExpr
    /// Read the value of a ValueTuple/struct field through a temporary address
    | BStructField of BExpr * FieldRef

let mk k t sp = { K = k; T = t; Span = sp }
let nop sp = mk BNop TVoid sp

/// A bound method body, attached to MethodSym.Body.
type BoundFunc = {
    Func : FuncInfo
    Body : BExpr
}
