module Amethyst.Compiler.Parser.Ast

open Amethyst.Compiler.Diagnostics

// ---------------------------------------------------------------------------
// Type references (as written in source — unresolved)
// ---------------------------------------------------------------------------

type TypeRef =
    /// A named type, possibly with generic arguments. Qualified names are nested:
    /// `MyApp::Models::User` → Qualified("MyApp", Qualified("Models", Named("User", []))).
    | Named    of name: string * args: TypeRef list
    | Qualified of qualifier: string * rest: TypeRef
    | Nullable  of inner: TypeRef              // String?
    | Function  of ``params``: TypeRef list * ret: TypeRef * receiver: TypeRef option
                                               // (T) -> R  or  () -> Void with Builder
    | SelfType                                 // self in type position
    | SuperType                                // super in type position
    | Inferred                                 // annotation omitted

// ---------------------------------------------------------------------------
// Access modifiers
// ---------------------------------------------------------------------------

type Visibility = Public | Private | Protected | Internal

// ---------------------------------------------------------------------------
// Parameters
// ---------------------------------------------------------------------------

[<Struct>]
type ParamKind =
    | Positional    // name: Type
    | Keyword       // name:: Type
    | Variadic      // *args: Type
    | VariadicKw    // **kwargs
    | BlockParam    // &block: (T) -> R

type Param = {
    Name       : string
    Kind       : ParamKind
    TypeAnnot  : TypeRef
    Default    : Expr option
    ShortAssign: bool          // true when @name shorthand in initialize
    Span       : SourceSpan
}

// ---------------------------------------------------------------------------
// Attributes  @[Name] or @[Name(args)]
// ---------------------------------------------------------------------------

and Attribute = {
    Name : string
    Args : Expr list
    NamedArgs: (string * Expr) list
    Span : SourceSpan
}

// ---------------------------------------------------------------------------
// Expressions
// ---------------------------------------------------------------------------

and StringPart =
    | TextPart of string
    | InterpPart of Expr list   // the expression(s) inside #{}

and AssignTarget =
    | LocalTarget of name: string
    | InstanceVarTarget of name: string
    | IndexTarget of receiver: Expr * index: Expr
    | PropertyTarget of receiver: Expr * name: string

and DestructureTarget =
    | BindTarget of name: string * typeAnnot: TypeRef
    | Discard                                      // _
    | SplatTarget of inner: DestructureTarget
    | TupleTarget of items: DestructureTarget list // (a, b)

and BlockPassExpr =
    | PassVariable  of name: string                // &var
    | PassSymbol    of name: string                // &:symbol
    | PassMethod    of receiver: Expr option * name: string  // &method(:x) or &obj.method(:x)

and Block = {
    Params   : DestructureTarget list
    Body     : Expr list
    IsDoEnd  : bool
    Span     : SourceSpan
}

and WhenClause = {
    Patterns : Expr list    // value, type-ref-as-expr, range, or .member_shorthand
    Body     : Expr list
    Span     : SourceSpan
}

and RescueClause = {
    ExceptionType : TypeRef option
    Binding       : string option    // => e
    Body          : Expr list
    Span          : SourceSpan
}

and Expr =
    // --- Literals ---
    | IntLiteral    of value: int64   * span: SourceSpan
    | FloatLiteral  of value: float   * span: SourceSpan
    | StringLiteral of parts: StringPart list * span: SourceSpan
    | CharLiteral   of value: char    * span: SourceSpan
    | SymbolLiteral of name: string   * span: SourceSpan
    | BoolLiteral   of value: bool    * span: SourceSpan
    | NilLiteral    of span: SourceSpan
    | RegexLiteral  of pattern: string * flags: string * span: SourceSpan

    // --- Variables / references ---
    | LocalRef      of name: string * span: SourceSpan
    | InstanceVar   of name: string * span: SourceSpan   // @name
    | SelfRef       of span: SourceSpan
    | SuperRef      of span: SourceSpan

    // --- Collections ---
    | ArrayLiteral  of items: Expr list * span: SourceSpan
    | HashLiteral   of entries: (Expr * Expr) list * span: SourceSpan
    | TupleLiteral  of items: Expr list * span: SourceSpan
    | RangeLiteral  of low: Expr * high: Expr * exclusive: bool * span: SourceSpan

    // --- Operators ---
    | BinaryOp      of op: string * left: Expr * right: Expr * span: SourceSpan
    | UnaryOp       of op: string * operand: Expr * span: SourceSpan
    | Ternary       of cond: Expr * thenExpr: Expr * elseExpr: Expr * span: SourceSpan

    // --- Access ---
    | Call of receiver: Expr option * name: string * typeArgs: TypeRef list
              * args: CallArg list * block: Block option * span: SourceSpan
    | SafeNavCall of receiver: Expr * name: string * args: CallArg list * span: SourceSpan
    | Index of receiver: Expr * index: Expr * span: SourceSpan
    | SafeIndex of receiver: Expr * index: Expr * span: SourceSpan

    // --- Assignment ---
    | Assign of target: AssignTarget * value: Expr * span: SourceSpan
    | MultiAssign of targets: DestructureTarget list * value: Expr * span: SourceSpan
    | OpAssign of op: string * target: AssignTarget * value: Expr * span: SourceSpan

    // --- Control flow ---
    | If of cond: Expr * thenBranch: Expr list * elsifBranches: (Expr * Expr list) list
            * elseBranch: Expr list option * span: SourceSpan
    | Unless of cond: Expr * body: Expr list * elseBranch: Expr list option * span: SourceSpan
    | Case of subject: Expr option * whens: WhenClause list * elseBranch: Expr list option * span: SourceSpan
    | While of cond: Expr * body: Expr list * span: SourceSpan
    | Until of cond: Expr * body: Expr list * span: SourceSpan
    | Loop  of body: Expr list * span: SourceSpan
    | ForIn of targets: DestructureTarget list * iterable: Expr * body: Expr list * span: SourceSpan
    | ForC  of init: Expr * cond: Expr * step: Expr * body: Expr list * span: SourceSpan
    | PostfixIf     of body: Expr * cond: Expr * span: SourceSpan
    | PostfixUnless of body: Expr * cond: Expr * span: SourceSpan

    // --- Jump ---
    | Break  of value: Expr option * span: SourceSpan
    | Next   of value: Expr option * span: SourceSpan
    | Return of value: Expr option * span: SourceSpan
    | Retry  of span: SourceSpan

    // --- Error handling ---
    | Raise of exn: Expr * span: SourceSpan
    | BeginRescue of body: Expr list * rescues: RescueClause list
                     * elseBranch: Expr list option * ensureBranch: Expr list option * span: SourceSpan
    | InlineRescue of body: Expr * fallback: Expr * span: SourceSpan

    // --- Closures ---
    | Lambda of isAsync: bool * ``params``: Param list * returnType: TypeRef
               * body: Expr list * span: SourceSpan
    | BlockPass of expr: BlockPassExpr * span: SourceSpan

    // --- Declarations as expressions (last-wins in sequences) ---
    | VarDecl of name: string * typeAnnot: TypeRef * value: Expr * span: SourceSpan
    | Await of inner: Expr * span: SourceSpan

and CallArg =
    | PosArg   of value: Expr
    | KwArg    of label: string * value: Expr
    | SplatArg of value: Expr
    | DoubleSplatArg of value: Expr

// ---------------------------------------------------------------------------
// Declarations
// ---------------------------------------------------------------------------

type MethodDef = {
    Name       : string
    Params     : Param list
    ReturnType : TypeRef
    Body       : Expr list option    // None = abstract
    IsStatic   : bool
    IsAsync    : bool
    IsAbstract : bool
    Visibility : Visibility
    Attributes : Attribute list
    Span       : SourceSpan
}

type PropertyKind = PropertyRW | GetterOnly | SetterOnly

type PropertyDef = {
    Kind       : PropertyKind
    Name       : string
    TypeAnnot  : TypeRef
    Default    : Expr option
    ReadVis    : Visibility
    WriteVis   : Visibility
    Attributes : Attribute list
    Span       : SourceSpan
}

type EnumCase = {
    Name       : string
    Value      : Expr option          // explicit numeric value for simple enums
    Args       : TypeRef list         // for complex enums: data types per variant
    Span       : SourceSpan
}

type Decl =
    | ClassDecl of {|
        Name        : string
        TypeParams  : (string * TypeRef option) list  // (name, upper bound)
        Parent      : TypeRef option
        Implements  : TypeRef list
        Members     : Decl list
        IsAbstract  : bool
        Visibility  : Visibility
        Attributes  : Attribute list
        Span        : SourceSpan
      |}
    | StructDecl of {|
        Name        : string
        TypeParams  : (string * TypeRef option) list
        Implements  : TypeRef list
        Fields      : PropertyDef list
        Members     : Decl list
        Visibility  : Visibility
        Attributes  : Attribute list
        Span        : SourceSpan
      |}
    | EnumDecl of {|
        Name           : string
        UnderlyingType : TypeRef option
        Cases          : EnumCase list
        Members        : Decl list     // methods + initialize for complex enums
        IsFlags        : bool
        Visibility     : Visibility
        Attributes     : Attribute list
        Span           : SourceSpan
      |}
    | ProtocolDecl of {|
        Name       : string
        TypeParams : (string * TypeRef option) list
        Parents    : TypeRef list
        Members    : Decl list
        Visibility : Visibility
        Attributes : Attribute list
        Span       : SourceSpan
      |}
    | MixinDecl of {|
        Name       : string
        TypeParams : (string * TypeRef option) list
        Members    : Decl list
        Visibility : Visibility
        Attributes : Attribute list
        Span       : SourceSpan
      |}
    | ExtensionDecl of {|
        TargetType : TypeRef
        Members    : Decl list
        Attributes : Attribute list
        Span       : SourceSpan
      |}
    | MethodDecl  of MethodDef
    | PropertyDecl of PropertyDef
    | ConstDecl of {|
        Name      : string
        TypeAnnot : TypeRef
        Value     : Expr
        Span      : SourceSpan
      |}
    | NamespaceDecl of {|
        Name : string
        Body : Decl list option    // None = file-scoped
        Span : SourceSpan
      |}
    | UsingDecl of name: string * span: SourceSpan
    | NullSafetyDirective of enabled: bool * span: SourceSpan
    | ExprStatement of Expr
    /// A visibility scope marker: `private` / `protected` etc. used inline.
    | VisibilityBlock of vis: Visibility * members: Decl list * span: SourceSpan
    | AliasDecl of newName: string * originalName: string * span: SourceSpan

// ---------------------------------------------------------------------------
// Top-level program
// ---------------------------------------------------------------------------

type Program = {
    Declarations : Decl list
    SourceFile   : string
}
