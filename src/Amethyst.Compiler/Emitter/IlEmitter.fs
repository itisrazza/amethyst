module Amethyst.Compiler.Emitter.IlEmitter

open Mono.Cecil
open Mono.Cecil.Cil
open Amethyst.Compiler.Parser.Ast
open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.CompilerOptions
open Amethyst.Compiler.TypeChecker
open Amethyst.Compiler.TypeChecker.Types
open NameMangler
open EmitError

// ---------------------------------------------------------------------------
// IL Emitter
// ---------------------------------------------------------------------------
// Uses Mono.Cecil to build an AssemblyDefinition in memory, then writes to disk.
// Types come from the type checker's CheckResult. Anything the emitter cannot
// translate is reported as an AM4xxx diagnostic; the pipeline discards the
// assembly when any are present.
// ---------------------------------------------------------------------------

type EmitResult = {
    Assembly    : AssemblyDefinition
    Diagnostics : Diagnostic list
}

/// Whether emitting an expression left a value on the evaluation stack.
type private StackEffect = PushesValue | PushesNothing

let private importMethod (md: ModuleDefinition) (declaringType: System.Type) (methodName: string) (argTypes: System.Type array) =
    let m = declaringType.GetMethod(methodName, argTypes)
    if m = null then failwith ("Method not found: " + declaringType.FullName + "." + methodName)
    md.ImportReference(m)

let private importCtor (md: ModuleDefinition) (declaringType: System.Type) (argTypes: System.Type array) =
    let c = declaringType.GetConstructor(argTypes)
    if c = null then failwith ("Constructor not found: " + declaringType.FullName)
    md.ImportReference(c)

/// Union case name of an AST node, for "X is not supported" messages.
let private caseName (value: obj) =
    let case, _ = FSharp.Reflection.FSharpValue.GetUnionFields(value, value.GetType())
    case.Name

let private binaryOpCodes : Map<string, OpCode list> =
    Map.ofList [
        "+",   [ OpCodes.Add ]
        "-",   [ OpCodes.Sub ]
        "*",   [ OpCodes.Mul ]
        "/",   [ OpCodes.Div ]
        "%",   [ OpCodes.Rem ]
        ">",   [ OpCodes.Cgt ]
        "<",   [ OpCodes.Clt ]
        "==",  [ OpCodes.Ceq ]
        ">=",  [ OpCodes.Clt; OpCodes.Ldc_I4_0; OpCodes.Ceq ]
        "<=",  [ OpCodes.Cgt; OpCodes.Ldc_I4_0; OpCodes.Ceq ]
        "!=",  [ OpCodes.Ceq; OpCodes.Ldc_I4_0; OpCodes.Ceq ]
        // Not short-circuiting yet: both operands are always evaluated.
        "&&",  [ OpCodes.And ]
        "and", [ OpCodes.And ]
        "||",  [ OpCodes.Or ]
        "or",  [ OpCodes.Or ]
    ]

let private unaryOpCodes : Map<string, OpCode list> =
    Map.ofList [
        "-",   [ OpCodes.Neg ]
        "!",   [ OpCodes.Ldc_I4_0; OpCodes.Ceq ]
        "not", [ OpCodes.Ldc_I4_0; OpCodes.Ceq ]
        "~",   [ OpCodes.Not ]
    ]

let private isPrimitiveOperand (t: ResolvedType) =
    match t with
    | TInt | TLong | TFloat | TDouble | TBool | TChar -> true
    | _ -> false

let private isNumeric (t: ResolvedType) =
    match t with
    | TInt | TLong | TFloat | TDouble -> true
    | _ -> false

/// Conversion needed to widen a value of `source` type to `target` type.
let private wideningConversion (target: ResolvedType) (source: ResolvedType) : OpCode option =
    match target, source with
    | TLong, TInt                       -> Some OpCodes.Conv_I8
    | (TFloat | TDouble), (TInt | TLong) -> Some OpCodes.Conv_R8
    | _                                 -> None

type private EmitContext = {
    IL          : ILProcessor
    Method      : MethodDefinition
    Locals      : System.Collections.Generic.Dictionary<string, VariableDefinition * ResolvedType>
    CurrentType : TypeDefinition option   // None = static method
    ParamTypes  : Map<string, ResolvedType>
    ReturnType  : ResolvedType
}

// ---------------------------------------------------------------------------
// Emit a program AST into a Cecil AssemblyDefinition
// ---------------------------------------------------------------------------

let emit (program: Program) (typeInfo: TypeChecker.CheckResult) (options: CompilerOptions) : EmitResult =
    let diags = System.Collections.Generic.List<Diagnostic>()
    let report (e: EmitError) = diags.Add(toDiagnostic e)

    let asmName = AssemblyNameDefinition(options.AssemblyName, System.Version(0, 1, 0, 0))
    let asm = AssemblyDefinition.CreateAssembly(asmName, options.AssemblyName + ".dll", ModuleKind.Dll)
    let md = asm.MainModule

    let objType  = md.TypeSystem.Object
    let voidType = md.TypeSystem.Void

    let consoleWriteLineStr = importMethod md typeof<System.Console> "WriteLine" [| typeof<string> |]
    let consoleWriteLineObj = importMethod md typeof<System.Console> "WriteLine" [| typeof<obj> |]
    let consoleWriteLine    = importMethod md typeof<System.Console> "WriteLine" [||]
    let consoleWriteStr     = importMethod md typeof<System.Console> "Write" [| typeof<string> |]
    let consoleWriteObj     = importMethod md typeof<System.Console> "Write" [| typeof<obj> |]
    let stringConcat2       = importMethod md typeof<string> "Concat" [| typeof<string>; typeof<string> |]
    let objectToString      = importMethod md typeof<obj> "ToString" [||]
    let objectCtor          = importCtor md typeof<obj> [||]

    // Top-level module class (holds top-level static methods)
    let moduleClass = TypeDefinition(
        defaultArg options.RootNamespace "",
        options.AssemblyName + "Module",
        TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed,
        objType)
    md.Types.Add(moduleClass)

    // Amethyst class name → TypeDefinition
    let classDefMap = System.Collections.Generic.Dictionary<string, TypeDefinition>()
    // "::name" for top-level methods, "Class::name" for class methods and constructors
    let methodDefMap = System.Collections.Generic.Dictionary<string, MethodDefinition>()
    // "Class::name" → property getter
    let getterMap = System.Collections.Generic.Dictionary<string, MethodDefinition>()

    let tryGet (dict: System.Collections.Generic.Dictionary<string, 'T>) key =
        match dict.TryGetValue(key) with
        | true, v -> Some v
        | _       -> None

    // -----------------------------------------------------------------------
    // Type mapping: ResolvedType → CLR TypeReference
    // -----------------------------------------------------------------------

    let rec clrTypeOf (t: ResolvedType) : TypeReference option =
        match t with
        | TInt            -> Some md.TypeSystem.Int32
        | TLong           -> Some md.TypeSystem.Int64
        | TFloat | TDouble -> Some md.TypeSystem.Double   // Amethyst Float is 64-bit
        | TBool           -> Some md.TypeSystem.Boolean
        | TString         -> Some md.TypeSystem.String
        | TChar           -> Some md.TypeSystem.Char
        | TVoid           -> Some voidType
        | TAny | TNil     -> Some objType
        | TClass(name, []) -> tryGet classDefMap name |> Option.map (fun d -> d :> TypeReference)
        | TNullable inner ->
            clrTypeOf inner |> Option.filter (fun r -> not r.IsValueType)
        | _ -> None

    /// Maps a type, reporting it as unsupported if it has no CLR mapping yet.
    /// The placeholder returned on failure only keeps emission going so further
    /// errors can be collected; the assembly is discarded.
    let clrTypeOrReport (span: SourceSpan) (t: ResolvedType) : TypeReference =
        match clrTypeOf t with
        | Some r -> r
        | None ->
            report (Unsupported("Type '" + displayName t + "'", span))
            objType

    let resolveRef (t: TypeRef) = TypeChecker.resolveTypeRef typeInfo.Table t

    let exprType (expr: Expr) : ResolvedType option =
        match typeInfo.ExprTypes.TryGetValue(expr) with
        | true, t -> Some t
        | _       -> None

    let exprTypeOrReport (expr: Expr) : ResolvedType =
        match exprType expr with
        | Some t -> t
        | None ->
            report (MissingTypeInfo(exprSpan expr))
            TAny

    let paramTypes (owner: string option) (name: string) : ResolvedType list =
        let sigs =
            match owner with
            | None -> SymbolTable.lookupGlobalMethod typeInfo.Table name
            | Some cls ->
                SymbolTable.lookupType typeInfo.Table cls
                |> Option.bind (fun td -> td.Methods |> Map.tryFind name)
                |> Option.defaultValue []
        match sigs with
        | s :: _ -> s.Params |> List.map (fun p -> p.Type)
        | []     -> []

    let fieldType (cls: string) (ivarName: string) : ResolvedType option =
        SymbolTable.lookupType typeInfo.Table cls
        |> Option.bind (fun td -> td.Fields |> Map.tryFind ivarName)

    let isVoid (m: MethodReference) = m.ReturnType.MetadataType = MetadataType.Void

    let unsupportedDecl (d: Decl) =
        report (Unsupported("'" + caseName d + "' declarations", declSpan d))

    // -----------------------------------------------------------------------
    // Declaration shells
    // -----------------------------------------------------------------------

    let checkMethodSupported (m: MethodDef) =
        let unsupported what = report (Unsupported(what, m.Span))
        if m.IsAsync then unsupported "async methods"
        if m.Body.IsNone then unsupported "abstract methods"
        if m.Params |> List.exists (fun p -> p.Kind <> Positional || p.Default.IsSome) then
            unsupported "Keyword, variadic, block and default parameters"

    let createMethodDef (name: string) (attrs: MethodAttributes) (retType: TypeReference) (m: MethodDef) =
        checkMethodSupported m
        let def = MethodDefinition(name, attrs, retType)
        for p in m.Params do
            def.Parameters.Add(
                ParameterDefinition(p.Name, ParameterAttributes.None, clrTypeOrReport p.Span (resolveRef p.TypeAnnot)))
        def

    let methodReturnClrType (m: MethodDef) =
        match TypeChecker.methodReturnType typeInfo.Table m with
        | TPending ->
            report (Unsupported("Inferred return types on private methods", m.Span))
            objType
        | t -> clrTypeOrReport m.Span t

    let declareProperty (classDef: TypeDefinition) (className: string) (p: PropertyDef) =
        if p.Default.IsSome then report (Unsupported("Property default values", p.Span))
        let fieldType = clrTypeOrReport p.Span (resolveRef p.TypeAnnot)
        let field = FieldDefinition(backingFieldName p.Name, FieldAttributes.Private, fieldType)
        classDef.Fields.Add(field)
        let (_, getterName, setterName) = propertyAccessors p.Name
        let accessorAttrs = MethodAttributes.Public ||| MethodAttributes.HideBySig ||| MethodAttributes.SpecialName
        if p.Kind <> SetterOnly then
            let getter = MethodDefinition(getterName, accessorAttrs, fieldType)
            let il = getter.Body.GetILProcessor()
            il.Emit(OpCodes.Ldarg_0)
            il.Emit(OpCodes.Ldfld, field)
            il.Emit(OpCodes.Ret)
            classDef.Methods.Add(getter)
            getterMap[className + "::" + p.Name] <- getter
        if p.Kind <> GetterOnly then
            let setter = MethodDefinition(setterName, accessorAttrs, voidType)
            setter.Parameters.Add(ParameterDefinition("value", ParameterAttributes.None, fieldType))
            let il = setter.Body.GetILProcessor()
            il.Emit(OpCodes.Ldarg_0)
            il.Emit(OpCodes.Ldarg_1)
            il.Emit(OpCodes.Stfld, field)
            il.Emit(OpCodes.Ret)
            classDef.Methods.Add(setter)

    let ctorAttrs =
        MethodAttributes.Public ||| MethodAttributes.HideBySig
        ||| MethodAttributes.SpecialName ||| MethodAttributes.RTSpecialName

    let declareClassMethod (classDef: TypeDefinition) (className: string) (m: MethodDef) =
        if m.IsStatic then report (Unsupported("Static methods in classes", m.Span))
        let def =
            if m.Name = "initialize" then
                createMethodDef ".ctor" ctorAttrs voidType m
            else
                let attrs =
                    MethodAttributes.Public ||| MethodAttributes.HideBySig
                    ||| MethodAttributes.NewSlot ||| MethodAttributes.Virtual
                createMethodDef (fst (mangleName m.Name)) attrs (methodReturnClrType m) m
        classDef.Methods.Add(def)
        methodDefMap[className + "::" + m.Name] <- def

    let declareDefaultCtor (classDef: TypeDefinition) (className: string) =
        let ctor = MethodDefinition(".ctor", ctorAttrs, voidType)
        let il = ctor.Body.GetILProcessor()
        il.Emit(OpCodes.Ldarg_0)
        il.Emit(OpCodes.Call, objectCtor)
        il.Emit(OpCodes.Ret)
        classDef.Methods.Add(ctor)
        methodDefMap[className + "::initialize"] <- ctor

    // Pass 1: TypeDefinition shells, so signatures in pass 2 can reference any class
    for decl in program.Declarations do
        match decl with
        | ClassDecl c ->
            let classDef = TypeDefinition(
                defaultArg options.RootNamespace "",
                c.Name,
                TypeAttributes.Public ||| TypeAttributes.Class,
                objType)
            md.Types.Add(classDef)
            classDefMap[c.Name] <- classDef
        | _ -> ()

    // Pass 2: fields, accessors and method shells
    for decl in program.Declarations do
        match decl with
        | ClassDecl c ->
            let classDef = classDefMap[c.Name]
            if c.Parent.IsSome then report (Unsupported("Class inheritance", c.Span))
            if not c.Implements.IsEmpty then report (Unsupported("Protocol implementation", c.Span))
            if not c.TypeParams.IsEmpty then report (Unsupported("Generic classes", c.Span))
            for mem in c.Members do
                match mem with
                | PropertyDecl p -> declareProperty classDef c.Name p
                | MethodDecl m   -> declareClassMethod classDef c.Name m
                | other          -> unsupportedDecl other
            if not (methodDefMap.ContainsKey(c.Name + "::initialize")) then
                declareDefaultCtor classDef c.Name
        | MethodDecl m ->
            let def =
                createMethodDef (fst (mangleName m.Name))
                    (MethodAttributes.Public ||| MethodAttributes.Static)
                    (methodReturnClrType m) m
            moduleClass.Methods.Add(def)
            methodDefMap["::" + m.Name] <- def
        | UseDecl _ | NullSafetyDirective _ -> ()
        | other -> unsupportedDecl other

    // -----------------------------------------------------------------------
    // Expressions
    // -----------------------------------------------------------------------

    let isString (expr: Expr) = exprType expr = Some TString

    let boxIfValueType (il: ILProcessor) (t: TypeReference) =
        if t.IsValueType then il.Emit(OpCodes.Box, t)

    let emitOps (il: ILProcessor) (ops: OpCode list) = ops |> List.iter il.Emit

    let declareLocal (ctx: EmitContext) (name: string) (t: ResolvedType) (span: SourceSpan) =
        let var = VariableDefinition(clrTypeOrReport span t)
        ctx.Method.Body.Variables.Add(var)
        ctx.Locals[name] <- (var, t)
        var

    /// Index of a named parameter as an IL argument (arg 0 is `this` on instance methods).
    let argIndex (ctx: EmitContext) (name: string) : int option =
        ctx.Method.Parameters
        |> Seq.tryFindIndex (fun p -> p.Name = name)
        |> Option.map (fun i -> if ctx.CurrentType.IsSome then i + 1 else i)

    let rec emitExpr (ctx: EmitContext) (expr: Expr) : StackEffect =
        let il = ctx.IL
        let unsupported what =
            report (Unsupported(what, exprSpan expr))
            il.Emit(OpCodes.Ldnull)   // error recovery only; avoids cascading AM4003s
            PushesValue
        let pushes (ops: OpCode list) =
            emitOps il ops
            PushesValue

        match expr with

        // --- Literals ---
        | IntLiteral(v, _)  -> il.Emit(OpCodes.Ldc_I4, int v); PushesValue
        | FloatLiteral(v, _) -> il.Emit(OpCodes.Ldc_R8, v); PushesValue
        | BoolLiteral(b, _) -> pushes [ if b then OpCodes.Ldc_I4_1 else OpCodes.Ldc_I4_0 ]
        | NilLiteral _      -> pushes [ OpCodes.Ldnull ]
        | StringLiteral(parts, _) -> emitString ctx parts

        // --- Variables ---
        | LocalRef(name, _) ->
            match tryGet ctx.Locals name, argIndex ctx name with
            | Some (var, _), _ -> il.Emit(OpCodes.Ldloc, var); PushesValue
            | None, Some i     -> il.Emit(OpCodes.Ldarg, i); PushesValue
            | None, None ->
                let sp = exprSpan expr
                match ctx.CurrentType with
                | Some cd when getterMap.ContainsKey(cd.Name + "::" + name)
                            || methodDefMap.ContainsKey(cd.Name + "::" + name) ->
                    emitExpr ctx (Call(Some (SelfRef sp), name, [], [], None, sp))
                | _ when methodDefMap.ContainsKey("::" + name) ->
                    emitExpr ctx (Call(None, name, [], [], None, sp))
                | _ -> unsupported ("Reference to '" + name + "'")

        | InstanceVar(name, _) ->
            let ivarName = name.TrimStart('@')
            let field =
                ctx.CurrentType
                |> Option.bind (fun cd -> cd.Fields |> Seq.tryFind (fun f -> f.Name = backingFieldName ivarName))
            match field with
            | Some f ->
                il.Emit(OpCodes.Ldarg_0)
                il.Emit(OpCodes.Ldfld, f)
                PushesValue
            | None -> unsupported ("Instance variable '" + name + "' without a property declaration")

        | SelfRef _ -> pushes [ OpCodes.Ldarg_0 ]

        // --- Variable declaration and assignment ---
        | VarDecl(name, typeAnnot, value, sp) ->
            let t =
                match resolveRef typeAnnot with
                | TPending -> exprTypeOrReport value
                | declared -> declared
            emitValueAs ctx t value
            il.Emit(OpCodes.Stloc, declareLocal ctx name t sp)
            PushesNothing

        | Assign(LocalTarget name, value, sp) ->
            match tryGet ctx.Locals name, argIndex ctx name with
            | Some (var, t), _ ->
                emitValueAs ctx t value
                il.Emit(OpCodes.Stloc, var)
            | None, Some i ->
                emitValueAs ctx ctx.ParamTypes[name] value
                il.Emit(OpCodes.Starg, i)
            | None, None ->
                let t = exprTypeOrReport value
                emitValueAs ctx t value
                il.Emit(OpCodes.Stloc, declareLocal ctx name t sp)
            PushesNothing

        | Assign(InstanceVarTarget name, value, _) ->
            let ivarName = name.TrimStart('@')
            let target =
                ctx.CurrentType
                |> Option.bind (fun cd ->
                    cd.Fields
                    |> Seq.tryFind (fun f -> f.Name = backingFieldName ivarName)
                    |> Option.map (fun f -> f, fieldType cd.Name ivarName))
            match target with
            | Some (field, Some t) ->
                il.Emit(OpCodes.Ldarg_0)
                emitValueAs ctx t value
                il.Emit(OpCodes.Stfld, field)
                PushesNothing
            | _ -> unsupported ("Instance variable '" + name + "' without a property declaration")

        // --- Operators ---
        | BinaryOp(op, l, r, _) -> emitBinary ctx op l r expr

        | UnaryOp(op, operand, _) ->
            match unaryOpCodes |> Map.tryFind op with
            | Some ops ->
                emitValue ctx operand
                pushes ops
            | None -> unsupported ("Unary operator '" + op + "'")

        // --- Conversions ---
        | Call(Some recv, "to_s", [], [], None, _) ->
            let t = clrTypeOrReport (exprSpan recv) (exprTypeOrReport recv)
            emitValue ctx recv
            boxIfValueType il t
            il.Emit(OpCodes.Callvirt, objectToString)
            PushesValue

        | Call(Some recv, ("to_i" | "to_f" as conv), [], [], None, _) ->
            if isNumeric (exprTypeOrReport recv) then
                emitValue ctx recv
                pushes [ if conv = "to_i" then OpCodes.Conv_I4 else OpCodes.Conv_R8 ]
            else
                unsupported ("'" + conv + "' on " + displayName (exprTypeOrReport recv))

        // --- puts / print ---
        | Call(None, ("puts" | "print" as fn), [], [PosArg arg], None, _) ->
            let t = clrTypeOrReport (exprSpan arg) (exprTypeOrReport arg)
            emitValue ctx arg
            let isPuts = fn = "puts"
            if isString arg then
                il.Emit(OpCodes.Call, if isPuts then consoleWriteLineStr else consoleWriteStr)
            else
                boxIfValueType il t
                il.Emit(OpCodes.Call, if isPuts then consoleWriteLineObj else consoleWriteObj)
            PushesNothing

        | Call(None, "puts", [], [], None, _) ->
            il.Emit(OpCodes.Call, consoleWriteLine)
            PushesNothing
        | Call(None, "print", [], [], None, _) ->
            PushesNothing

        | Call(_, _, typeArgs, _, block, _) when not typeArgs.IsEmpty || block.IsSome ->
            unsupported "Calls with type arguments or blocks"

        // --- ClassName.new(args) → newobj .ctor ---
        | Call(Some (LocalRef(className, _)), "new", _, args, _, sp)
            when classDefMap.ContainsKey(className) && not (ctx.Locals.ContainsKey(className)) ->
            let ctor = methodDefMap[className + "::initialize"]
            emitArgs ctx ("new", paramTypes (Some className) "initialize") args sp
            il.Emit(OpCodes.Newobj, ctor)
            PushesValue

        // --- Top-level method call ---
        | Call(None, name, _, args, _, sp) when methodDefMap.ContainsKey("::" + name) ->
            let methDef = methodDefMap["::" + name]
            emitArgs ctx (name, paramTypes None name) args sp
            il.Emit(OpCodes.Call, methDef)
            if isVoid methDef then PushesNothing else PushesValue

        // --- Implicit-self method call ---
        | Call(None, name, typeArgs, args, block, sp) when ctx.CurrentType.IsSome ->
            emitExpr ctx (Call(Some (SelfRef sp), name, typeArgs, args, block, sp))

        // --- Instance method or property getter call ---
        | Call(Some recv, name, _, args, _, sp) ->
            let recvClass =
                match recv with
                | SelfRef _ -> ctx.CurrentType |> Option.map (fun cd -> cd.Name)
                | _ ->
                    match exprTypeOrReport recv with
                    | TClass(n, _) when classDefMap.ContainsKey(n) -> Some n
                    | _ -> None
            let target =
                recvClass
                |> Option.bind (fun cls ->
                    match tryGet methodDefMap (cls + "::" + name) with
                    | Some m -> Some (m, paramTypes (Some cls) name)
                    | None   -> tryGet getterMap (cls + "::" + name) |> Option.map (fun g -> g, []))
            match recvClass, target with
            | Some _, Some (methDef, ps) ->
                emitValue ctx recv
                emitArgs ctx (name, ps) args sp
                il.Emit(OpCodes.Callvirt, methDef)
                if isVoid methDef then PushesNothing else PushesValue
            | Some cls, None -> unsupported ("Method '" + name + "' on '" + cls + "'")
            | None, _ ->
                unsupported ("Method calls on '" + displayName (exprTypeOrReport recv) + "'")

        | Call(None, name, _, _, _, _) -> unsupported ("Call to '" + name + "'")

        // --- Control flow ---
        | If(cond, thenBranch, elsifs, elseBranch, _) ->
            let endLabel = il.Create(OpCodes.Nop)
            for (branchCond, body) in (cond, thenBranch) :: elsifs do
                let next = il.Create(OpCodes.Nop)
                emitValue ctx branchCond
                il.Emit(OpCodes.Brfalse, next)
                emitStatements ctx body
                il.Emit(OpCodes.Br, endLabel)
                il.Append(next)
            elseBranch |> Option.iter (emitStatements ctx)
            il.Append(endLabel)
            PushesNothing

        | Unless(cond, body, elseBranch, _) ->
            let elseLabel = il.Create(OpCodes.Nop)
            let endLabel  = il.Create(OpCodes.Nop)
            emitValue ctx cond
            il.Emit(OpCodes.Brtrue, elseLabel)
            emitStatements ctx body
            il.Emit(OpCodes.Br, endLabel)
            il.Append(elseLabel)
            elseBranch |> Option.iter (emitStatements ctx)
            il.Append(endLabel)
            PushesNothing

        | While(cond, body, _) -> emitLoop ctx (Some (cond, OpCodes.Brfalse)) body
        | Until(cond, body, _) -> emitLoop ctx (Some (cond, OpCodes.Brtrue)) body
        | Loop(body, _)        -> emitLoop ctx None body

        | PostfixIf(body, cond, _)     -> emitGuarded ctx OpCodes.Brfalse cond body
        | PostfixUnless(body, cond, _) -> emitGuarded ctx OpCodes.Brtrue cond body

        | Return(Some v, _) ->
            emitValueAs ctx ctx.ReturnType v
            il.Emit(OpCodes.Ret)
            PushesNothing
        | Return(None, _) ->
            il.Emit(OpCodes.Ret)
            PushesNothing

        | other -> unsupported ("'" + caseName other + "' expressions")

    and emitValue (ctx: EmitContext) (expr: Expr) =
        match emitExpr ctx expr with
        | PushesValue   -> ()
        | PushesNothing -> report (ValueRequired(exprSpan expr))

    /// Emits a value, widening it to `target` where the language allows.
    and emitValueAs (ctx: EmitContext) (target: ResolvedType) (expr: Expr) =
        emitValue ctx expr
        exprType expr
        |> Option.bind (wideningConversion target)
        |> Option.iter ctx.IL.Emit

    and emitStatements (ctx: EmitContext) (exprs: Expr list) =
        for expr in exprs do
            match emitExpr ctx expr with
            | PushesValue   -> ctx.IL.Emit(OpCodes.Pop)
            | PushesNothing -> ()

    and emitArgs (ctx: EmitContext) (methodName: string, ps: ResolvedType list) (args: CallArg list) (span: SourceSpan) =
        let positional = args |> List.choose (function PosArg e -> Some e | _ -> None)
        if positional.Length <> args.Length then
            report (Unsupported("Keyword and splat arguments", span))
        elif positional.Length <> ps.Length then
            report (ArityMismatch(methodName, ps.Length, positional.Length, span))
        else
            List.iter2 (emitValueAs ctx) ps positional

    and emitString (ctx: EmitContext) (parts: StringPart list) : StackEffect =
        let il = ctx.IL
        let emitPart part =
            match part with
            | TextPart t -> il.Emit(OpCodes.Ldstr, t)
            | InterpPart [] -> il.Emit(OpCodes.Ldstr, "")
            | InterpPart exprs ->
                let last = List.last exprs
                emitStatements ctx (List.take (exprs.Length - 1) exprs)
                let t = clrTypeOrReport (exprSpan last) (exprTypeOrReport last)
                emitValue ctx last
                if not (isString last) then
                    boxIfValueType il t
                    il.Emit(OpCodes.Callvirt, objectToString)
        match parts with
        | [] -> il.Emit(OpCodes.Ldstr, "")
        | first :: rest ->
            emitPart first
            for part in rest do
                emitPart part
                il.Emit(OpCodes.Call, stringConcat2)
        PushesValue

    and emitBinary (ctx: EmitContext) (op: string) (l: Expr) (r: Expr) (expr: Expr) : StackEffect =
        let il = ctx.IL
        let lt = exprTypeOrReport l
        let rt = exprTypeOrReport r
        let operandType =
            if TypeChecker.isAssignableFrom lt rt then Some lt
            elif TypeChecker.isAssignableFrom rt lt then Some rt
            else None
        match op, operandType, binaryOpCodes |> Map.tryFind op with
        | "+", Some TString, _ ->
            emitValue ctx l
            emitValue ctx r
            il.Emit(OpCodes.Call, stringConcat2)
            PushesValue
        | _, Some t, Some ops when isPrimitiveOperand t ->
            emitValueAs ctx t l
            emitValueAs ctx t r
            emitOps il ops
            PushesValue
        | _ ->
            report (Unsupported("Operator '" + op + "' on " + displayName lt + " and " + displayName rt, exprSpan expr))
            il.Emit(OpCodes.Ldnull)
            PushesValue

    and emitLoop (ctx: EmitContext) (exitTest: (Expr * OpCode) option) (body: Expr list) : StackEffect =
        let il = ctx.IL
        let top = il.Create(OpCodes.Nop)
        let exit = il.Create(OpCodes.Nop)
        il.Append(top)
        exitTest |> Option.iter (fun (cond, branch) ->
            emitValue ctx cond
            il.Emit(branch, exit))
        emitStatements ctx body
        il.Emit(OpCodes.Br, top)
        il.Append(exit)
        PushesNothing

    and emitGuarded (ctx: EmitContext) (skipBranch: OpCode) (cond: Expr) (body: Expr) : StackEffect =
        let skip = ctx.IL.Create(OpCodes.Nop)
        emitValue ctx cond
        ctx.IL.Emit(skipBranch, skip)
        emitStatements ctx [ body ]
        ctx.IL.Append(skip)
        PushesNothing

    // -----------------------------------------------------------------------
    // Method bodies
    // -----------------------------------------------------------------------

    let emitMethodBody (methDef: MethodDefinition) (currentType: TypeDefinition option) (m: MethodDef) =
        let il = methDef.Body.GetILProcessor()
        methDef.Body.InitLocals <- true
        let returnType =
            if m.Name = "initialize" then TVoid
            else TypeChecker.methodReturnType typeInfo.Table m
        let ctx = {
            IL          = il
            Method      = methDef
            Locals      = System.Collections.Generic.Dictionary()
            CurrentType = currentType
            ParamTypes  = m.Params |> List.map (fun p -> p.Name, resolveRef p.TypeAnnot) |> Map.ofList
            ReturnType  = returnType
        }
        if m.Name = "initialize" then
            il.Emit(OpCodes.Ldarg_0)
            il.Emit(OpCodes.Call, objectCtor)
        let body = defaultArg m.Body []
        match returnType, List.rev body with
        | TVoid, _ -> emitStatements ctx body
        | _, [] -> report (ValueRequired m.Span)
        | _, Return _ :: _ -> emitStatements ctx body
        | t, last :: restReversed ->
            emitStatements ctx (List.rev restReversed)
            emitValueAs ctx t last
        il.Emit(OpCodes.Ret)

    for decl in program.Declarations do
        match decl with
        | MethodDecl m -> emitMethodBody methodDefMap["::" + m.Name] None m
        | ClassDecl c ->
            let classDef = classDefMap[c.Name]
            for mem in c.Members do
                match mem with
                | MethodDecl m -> emitMethodBody methodDefMap[c.Name + "::" + m.Name] (Some classDef) m
                | _ -> ()
        | _ -> ()

    // A top-level `main` becomes the entry point of a console executable
    match moduleClass.Methods |> Seq.tryFind (fun m -> m.Name = "Main") with
    | Some m ->
        asm.EntryPoint <- m
        md.Kind <- ModuleKind.Console
    | None -> ()

    { Assembly = asm; Diagnostics = diags |> Seq.toList }

/// Writes the assembly to a file.
let writeAssembly (result: EmitResult) (outputPath: string) =
    result.Assembly.Write(outputPath, WriterParameters())
