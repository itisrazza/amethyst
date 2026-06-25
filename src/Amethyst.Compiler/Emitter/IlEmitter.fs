module Amethyst.Compiler.Emitter.IlEmitter

open Mono.Cecil
open Mono.Cecil.Cil
open Amethyst.Compiler.Parser.Ast
open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.CompilerOptions
open NameMangler

// ---------------------------------------------------------------------------
// IL Emitter (Phase 5 — method calls, classes, instance variables)
// ---------------------------------------------------------------------------
// Uses Mono.Cecil to build an AssemblyDefinition in memory, then writes to disk.
// ---------------------------------------------------------------------------

type EmitResult = {
    Assembly    : AssemblyDefinition
    Diagnostics : Diagnostic list
}

/// Resolves a core .NET type from the module's type system.
let private resolve (md: ModuleDefinition) (fullName: string) =
    md.TypeSystem.Object.Module.ImportReference(System.Type.GetType(fullName))

let private importMethod (md: ModuleDefinition) (declaringType: System.Type) (methodName: string) (argTypes: System.Type array) =
    let m = declaringType.GetMethod(methodName, argTypes)
    if m = null then failwith ("Method not found: " + declaringType.FullName + "." + methodName)
    md.ImportReference(m)

let private importCtor (md: ModuleDefinition) (declaringType: System.Type) (argTypes: System.Type array) =
    let c = declaringType.GetConstructor(argTypes)
    if c = null then failwith ("Constructor not found: " + declaringType.FullName)
    md.ImportReference(c)

// ---------------------------------------------------------------------------
// EmitContext: threads IL processor, locals, and current class (Phase 5)
// ---------------------------------------------------------------------------

type EmitContext = {
    IL          : ILProcessor
    Method      : MethodDefinition
    Locals      : System.Collections.Generic.Dictionary<string, VariableDefinition>
    Module      : ModuleDefinition
    CurrentType : TypeDefinition option   // None = static method
}

// ---------------------------------------------------------------------------
// Emit a program AST into a Cecil AssemblyDefinition
// ---------------------------------------------------------------------------

let emit (program: Program) (options: CompilerOptions) : EmitResult =
    let diags = System.Collections.Generic.List<Diagnostic>()
    let asmName = AssemblyNameDefinition(options.AssemblyName, System.Version(0, 1, 0, 0))
    let asm = AssemblyDefinition.CreateAssembly(asmName, options.AssemblyName + ".dll", ModuleKind.Dll)
    let md = asm.MainModule

    // Import commonly-used types
    let objType    = md.TypeSystem.Object
    let voidType   = md.TypeSystem.Void
    let stringType = md.TypeSystem.String
    let int32Type  = md.TypeSystem.Int32

    // Import Console.WriteLine / Console.Write overloads
    let consoleWriteLineStr =
        importMethod md typeof<System.Console> "WriteLine" [| typeof<string> |]
    let consoleWriteLineObj =
        importMethod md typeof<System.Console> "WriteLine" [| typeof<obj> |]
    let consoleWriteStr =
        importMethod md typeof<System.Console> "Write" [| typeof<string> |]
    let consoleWriteObj =
        importMethod md typeof<System.Console> "Write" [| typeof<obj> |]

    // Import String.Concat(string, string)
    let stringConcat2 =
        importMethod md typeof<string> "Concat" [| typeof<string>; typeof<string> |]

    // Import Object.ToString()
    let objectToString =
        importMethod md typeof<obj> "ToString" [||]

    // Create a top-level module class (holds top-level static methods)
    let moduleClass = TypeDefinition(
        defaultArg options.RootNamespace "",
        options.AssemblyName + "Module",
        TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed,
        objType)
    md.Types.Add(moduleClass)

    // ---------------------------------------------------------------------------
    // Phase 5 — Pre-declaration maps
    // ---------------------------------------------------------------------------

    // Maps: Amethyst class name → Cecil TypeDefinition
    let classDefMap = System.Collections.Generic.Dictionary<string, TypeDefinition>()
    // Maps method key → Cecil MethodDefinition
    // Key: "::MethodName" for top-level, "ClassName::MethodName" for class methods
    let methodDefMap = System.Collections.Generic.Dictionary<string, MethodDefinition>()

    // resolveToClrType as a local function so it can close over classDefMap
    let resolveToClrType (t: TypeRef) : TypeReference =
        match t with
        | Named("Int",    _) -> md.TypeSystem.Int32
        | Named("Long",   _) -> md.TypeSystem.Int64
        | Named("Float",  _) -> md.TypeSystem.Double   // Amethyst Float = 64-bit
        | Named("Double", _) -> md.TypeSystem.Double
        | Named("Bool",   _) -> md.TypeSystem.Boolean
        | Named("String", _) -> md.TypeSystem.String
        | Named("Char",   _) ->
            resolve md "System.Char, System.Private.CoreLib"
        | Named("Void",   _) -> md.TypeSystem.Void
        | Named(name,     _) ->
            match classDefMap.TryGetValue(name) with
            | true, def -> def :> TypeReference
            | _         -> md.TypeSystem.Object
        | _                   -> md.TypeSystem.Object

    // ---------------------------------------------------------------------------
    // Pre-pass 1: TypeDefinition shells (so cross-referencing types work in pass 2)
    // ---------------------------------------------------------------------------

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

    // ---------------------------------------------------------------------------
    // Pre-pass 2: backing fields + method shells (classDefMap now populated)
    // ---------------------------------------------------------------------------

    for decl in program.Declarations do
        match decl with
        | ClassDecl c ->
            let classDef = classDefMap[c.Name]
            for mem in c.Members do
                match mem with
                | PropertyDecl p ->
                    let fieldDef = FieldDefinition(
                        backingFieldName p.Name,
                        FieldAttributes.Private,
                        resolveToClrType p.TypeAnnot)
                    classDef.Fields.Add(fieldDef)
                | MethodDecl m ->
                    let (ilName, attrs, retType) =
                        if m.Name = "initialize" then
                            ".ctor",
                            MethodAttributes.Public ||| MethodAttributes.SpecialName ||| MethodAttributes.RTSpecialName,
                            voidType
                        else
                            let n, _ = mangleName m.Name
                            n,
                            MethodAttributes.Public ||| MethodAttributes.HideBySig ||| MethodAttributes.NewSlot ||| MethodAttributes.Virtual,
                            resolveToClrType m.ReturnType
                    let methDef = MethodDefinition(ilName, attrs, retType)
                    for p in m.Params do
                        methDef.Parameters.Add(
                            ParameterDefinition(p.Name, ParameterAttributes.None, resolveToClrType p.TypeAnnot))
                    classDef.Methods.Add(methDef)
                    methodDefMap[c.Name + "::" + m.Name] <- methDef
                | _ -> ()
        | MethodDecl m ->
            let ilName, _ = mangleName m.Name
            let methDef = MethodDefinition(
                ilName,
                MethodAttributes.Public ||| MethodAttributes.Static,
                resolveToClrType m.ReturnType)
            for p in m.Params do
                methDef.Parameters.Add(
                    ParameterDefinition(p.Name, ParameterAttributes.None, resolveToClrType p.TypeAnnot))
            moduleClass.Methods.Add(methDef)
            methodDefMap["::" + m.Name] <- methDef
        | _ -> ()

    // ---------------------------------------------------------------------------
    // clrValueTypeOf: determine if an expression produces a value type
    // Extended in Phase 5 to handle method call return types.
    // Must be called BEFORE emitting the expression.
    // ---------------------------------------------------------------------------

    let clrValueTypeOf (ctx: EmitContext) (expr: Expr) : TypeReference option =
        match expr with
        | IntLiteral _   -> Some (md.TypeSystem.Int32    :> TypeReference)
        | FloatLiteral _ -> Some (md.TypeSystem.Double   :> TypeReference)
        | BoolLiteral _  -> Some (md.TypeSystem.Boolean  :> TypeReference)
        | LocalRef(name, _) ->
            match ctx.Locals.TryGetValue(name) with
            | true, v when v.VariableType.IsValueType -> Some v.VariableType
            | _ -> None
        // Phase 5: static user-defined method return type
        | Call(None, name, _, _, _, _) ->
            match methodDefMap.TryGetValue("::" + name) with
            | true, m when m.ReturnType.IsValueType -> Some m.ReturnType
            | _ -> None
        // Phase 5: instance method return type (via known receiver type)
        | Call(Some (LocalRef(n, _)), name, _, _, _, _) ->
            match ctx.Locals.TryGetValue(n) with
            | true, v ->
                match classDefMap.TryGetValue(v.VariableType.Name) with
                | true, cd ->
                    let ilName, _ = mangleName name
                    match cd.Methods |> Seq.tryFind (fun m -> m.Name = ilName) with
                    | Some m when m.ReturnType.IsValueType -> Some m.ReturnType
                    | _ -> None
                | _ -> None
            | _ -> None
        | _ -> None  // reference type or unknown

    // ---------------------------------------------------------------------------
    // Core emitExpr
    // ---------------------------------------------------------------------------

    let rec emitExpr (ctx: EmitContext) (expr: Expr) =
        let il = ctx.IL
        match expr with

        // --- Literals ---
        | IntLiteral(v, _) ->
            il.Emit(OpCodes.Ldc_I4, int v)
        | FloatLiteral(v, _) ->
            il.Emit(OpCodes.Ldc_R8, v)
        | BoolLiteral(b, _) ->
            il.Emit(if b then OpCodes.Ldc_I4_1 else OpCodes.Ldc_I4_0)
        | NilLiteral _ ->
            il.Emit(OpCodes.Ldnull)

        // --- Slice 8: String literals with interpolation ---
        | StringLiteral(parts, _) ->
            let mutable partsOnStack = 0
            for part in parts do
                match part with
                | TextPart t ->
                    il.Emit(OpCodes.Ldstr, t)
                    partsOnStack <- partsOnStack + 1
                | InterpPart exprs ->
                    // Emit last expression in the interpolation block
                    let lastExpr = exprs |> List.last
                    let vt = clrValueTypeOf ctx lastExpr
                    emitExpr ctx lastExpr
                    // Box value types with correct type before calling ToString
                    match vt with
                    | Some t -> il.Emit(OpCodes.Box, t)
                    | None   -> ()
                    il.Emit(OpCodes.Callvirt, objectToString)
                    partsOnStack <- partsOnStack + 1
                // Concat pairwise while we have >= 2 strings on the stack
                if partsOnStack >= 2 then
                    il.Emit(OpCodes.Call, stringConcat2)
                    partsOnStack <- partsOnStack - 1
            // If no parts at all, push empty string
            if partsOnStack = 0 then
                il.Emit(OpCodes.Ldstr, "")

        // --- Variables ---
        | LocalRef(name, _) ->
            match ctx.Locals.TryGetValue(name) with
            | true, v -> il.Emit(OpCodes.Ldloc, v)
            | _ ->
                // Fall back: method parameter, then property getter on self
                let paramIdx = ctx.Method.Parameters |> Seq.tryFindIndex (fun p -> p.Name = name)
                match paramIdx with
                | Some i ->
                    // +1 for instance methods because arg 0 = `this`
                    let argIdx = if ctx.CurrentType.IsSome then i + 1 else i
                    il.Emit(OpCodes.Ldarg, argIdx)
                | None ->
                    match ctx.CurrentType with
                    | Some classDef ->
                        let (_, getterName, _) = propertyAccessors name
                        let getter = classDef.Methods |> Seq.tryFind (fun m -> m.Name = getterName)
                        match getter with
                        | Some g ->
                            il.Emit(OpCodes.Ldarg_0)
                            il.Emit(OpCodes.Call, g)
                        | None -> il.Emit(OpCodes.Ldnull)
                    | None -> il.Emit(OpCodes.Ldnull)

        // --- Phase 5: instance variable read ---
        | InstanceVar(name, _) ->
            let ivarName = if name.StartsWith("@") then name.[1..] else name
            match ctx.CurrentType with
            | Some classDef ->
                let fieldDef = classDef.Fields |> Seq.tryFind (fun f -> f.Name = backingFieldName ivarName)
                match fieldDef with
                | Some f ->
                    il.Emit(OpCodes.Ldarg_0)
                    il.Emit(OpCodes.Ldfld, f)
                | None -> il.Emit(OpCodes.Ldnull)
            | None -> il.Emit(OpCodes.Ldnull)

        | SelfRef _ ->
            il.Emit(OpCodes.Ldarg_0)

        | SuperRef _ ->
            il.Emit(OpCodes.Ldnull)  // Phase 6

        // --- Variable declaration ---
        | VarDecl(name, typeAnnot, value, _) ->
            let clrType = resolveToClrType typeAnnot
            emitExpr ctx value
            let varDef = VariableDefinition(clrType)
            ctx.Method.Body.Variables.Add(varDef)
            ctx.Locals[name] <- varDef
            il.Emit(OpCodes.Stloc, varDef)

        // --- Assignment ---
        | Assign(LocalTarget name, value, _) ->
            emitExpr ctx value
            match ctx.Locals.TryGetValue(name) with
            | true, v -> il.Emit(OpCodes.Stloc, v)
            | _       -> il.Emit(OpCodes.Pop)  // discard; type checker should catch undefined

        // --- Phase 5: instance variable write ---
        | Assign(InstanceVarTarget name, value, _) ->
            let ivarName = if name.StartsWith("@") then name.[1..] else name
            match ctx.CurrentType with
            | Some classDef ->
                let fieldDef = classDef.Fields |> Seq.tryFind (fun f -> f.Name = backingFieldName ivarName)
                match fieldDef with
                | Some f ->
                    il.Emit(OpCodes.Ldarg_0)
                    emitExpr ctx value
                    il.Emit(OpCodes.Stfld, f)
                | None ->
                    emitExpr ctx value
                    il.Emit(OpCodes.Pop)
            | None ->
                emitExpr ctx value
                il.Emit(OpCodes.Pop)

        | Assign _ ->
            il.Emit(OpCodes.Ldnull)  // other assign targets (property, index): Phase 6

        // --- Arithmetic and comparison ---
        | BinaryOp(op, l, r, _) ->
            emitExpr ctx l
            emitExpr ctx r
            match op with
            | "+"  -> il.Emit(OpCodes.Add)
            | "-"  -> il.Emit(OpCodes.Sub)
            | "*"  -> il.Emit(OpCodes.Mul)
            | "/"  -> il.Emit(OpCodes.Div)
            | "%"  -> il.Emit(OpCodes.Rem)
            | ">"  -> il.Emit(OpCodes.Cgt)
            | "<"  -> il.Emit(OpCodes.Clt)
            | "==" -> il.Emit(OpCodes.Ceq)
            | ">=" ->
                il.Emit(OpCodes.Clt)
                il.Emit(OpCodes.Ldc_I4_0)
                il.Emit(OpCodes.Ceq)
            | "<=" ->
                il.Emit(OpCodes.Cgt)
                il.Emit(OpCodes.Ldc_I4_0)
                il.Emit(OpCodes.Ceq)
            | "!=" ->
                il.Emit(OpCodes.Ceq)
                il.Emit(OpCodes.Ldc_I4_0)
                il.Emit(OpCodes.Ceq)
            | "&&" | "and" ->
                // Non-short-circuit for Phase 5 (both sides already emitted above)
                il.Emit(OpCodes.And)
            | "||" | "or" ->
                il.Emit(OpCodes.Or)
            | _ ->
                il.Emit(OpCodes.Pop)
                il.Emit(OpCodes.Pop)
                il.Emit(OpCodes.Ldnull)

        | UnaryOp("-", operand, _) ->
            emitExpr ctx operand
            il.Emit(OpCodes.Neg)
        | UnaryOp("!", operand, _) | UnaryOp("not", operand, _) ->
            emitExpr ctx operand
            il.Emit(OpCodes.Ldc_I4_0)
            il.Emit(OpCodes.Ceq)
        | UnaryOp("~", operand, _) ->
            emitExpr ctx operand
            il.Emit(OpCodes.Not)
        | UnaryOp(_, operand, _) ->
            emitExpr ctx operand   // emit operand, ignore unknown unary op

        // --- .to_s / .to_i / .to_f method calls ---
        | Call(Some recv, "to_s", [], [], None, _) ->
            let vt = clrValueTypeOf ctx recv
            emitExpr ctx recv
            // Box value types with the CORRECT CLR type before calling ToString.
            match vt with
            | Some t -> il.Emit(OpCodes.Box, t)
            | None   -> ()  // Already a reference type
            il.Emit(OpCodes.Callvirt, objectToString)

        | Call(Some recv, "to_i", [], [], None, _) ->
            emitExpr ctx recv
            il.Emit(OpCodes.Conv_I4)

        | Call(Some recv, "to_f", [], [], None, _) ->
            emitExpr ctx recv
            il.Emit(OpCodes.Conv_R8)

        // --- puts / print: route to the appropriate Console overload ---
        | Call(None, "puts", [], [PosArg arg], None, _) ->
            match clrValueTypeOf ctx arg with
            | Some vt ->
                // Value type (int, bool, etc.) — box with correct CLR type
                emitExpr ctx arg
                il.Emit(OpCodes.Box, vt)
                il.Emit(OpCodes.Call, consoleWriteLineObj)
            | None ->
                // Reference type (String, to_s result, etc.) — use string overload
                emitExpr ctx arg
                il.Emit(OpCodes.Call, consoleWriteLineStr)

        | Call(None, "print", [], [PosArg arg], None, _) ->
            match clrValueTypeOf ctx arg with
            | Some vt ->
                emitExpr ctx arg
                il.Emit(OpCodes.Box, vt)
                il.Emit(OpCodes.Call, consoleWriteObj)
            | None ->
                emitExpr ctx arg
                il.Emit(OpCodes.Call, consoleWriteStr)

        // puts / print with no args
        | Call(None, "puts", [], [], None, _) ->
            il.Emit(OpCodes.Call, importMethod md typeof<System.Console> "WriteLine" [||])
        | Call(None, "print", [], [], None, _) ->
            ()

        // --- Phase 5: user-defined static method call ---
        | Call(None, name, _, args, _, _) when methodDefMap.ContainsKey("::" + name) ->
            let methRef = methodDefMap["::" + name]
            for arg in args do
                match arg with
                | PosArg e -> emitExpr ctx e
                | _ -> ()
            il.Emit(OpCodes.Call, methRef)

        // --- Phase 5: ClassName.new(args) → newobj .ctor ---
        | Call(Some (LocalRef(className, _)), "new", _, args, None, _)
            when classDefMap.ContainsKey(className) ->
            let classDef = classDefMap[className]
            let ctor = classDef.Methods |> Seq.tryFind (fun m -> m.Name = ".ctor")
            match ctor with
            | Some ctorDef ->
                for arg in args do
                    match arg with
                    | PosArg e -> emitExpr ctx e
                    | _ -> ()
                il.Emit(OpCodes.Newobj, ctorDef)
            | None ->
                // No explicit initialize — allocate via parameterless Object..ctor
                let objCtor = importCtor md typeof<obj> [||]
                il.Emit(OpCodes.Newobj, objCtor)

        // --- Phase 5: instance method call on known class ---
        | Call(Some recv, name, _, args, _, _) ->
            emitExpr ctx recv
            for arg in args do
                match arg with
                | PosArg e -> emitExpr ctx e
                | _ -> ()
            // Find the receiver's class TypeDefinition
            let recvClassDef =
                match recv with
                | LocalRef(n, _) ->
                    match ctx.Locals.TryGetValue(n) with
                    | true, v ->
                        match classDefMap.TryGetValue(v.VariableType.Name) with
                        | true, cd -> Some cd
                        | _ -> None
                    | _ -> None
                | SelfRef _ -> ctx.CurrentType
                | _ -> None
            match recvClassDef with
            | Some cd ->
                let ilName, _ = mangleName name
                // Try method name; fall back to getter name for property access
                let m =
                    cd.Methods |> Seq.tryFind (fun m -> m.Name = ilName)
                    |> Option.orElse (cd.Methods |> Seq.tryFind (fun m -> m.Name = "get_" + ilName))
                match m with
                | Some methDef -> il.Emit(OpCodes.Callvirt, methDef)
                | None ->
                    il.Emit(OpCodes.Pop)  // pop receiver + args off stack
                    il.Emit(OpCodes.Ldnull)
            | None ->
                il.Emit(OpCodes.Pop)
                il.Emit(OpCodes.Ldnull)

        // Safe navigation — Phase 6
        | SafeNavCall _ ->
            il.Emit(OpCodes.Ldnull)

        // Index — Phase 6
        | Index _ | SafeIndex _ ->
            il.Emit(OpCodes.Ldnull)

        // --- If/Unless branching ---
        | If(cond, thenBranch, elsifs, elseBranch, _) ->
            emitIfChain ctx cond thenBranch elsifs elseBranch

        | Unless(cond, body, elseBranch, _) ->
            // unless cond ↔ if !cond
            emitExpr ctx cond
            let elseInstr = il.Create(OpCodes.Nop)
            let endInstr  = il.Create(OpCodes.Nop)
            il.Emit(OpCodes.Brtrue, elseInstr)   // true = cond was true = skip unless body
            body |> List.iter (fun e -> emitExpr ctx e)
            il.Emit(OpCodes.Br, endInstr)
            il.Append(elseInstr)
            match elseBranch with
            | Some eb -> eb |> List.iter (fun e -> emitExpr ctx e)
            | None    -> ()
            il.Append(endInstr)

        // --- Control flow ---
        | Return(Some v, _) ->
            emitExpr ctx v
            il.Emit(OpCodes.Ret)
        | Return(None, _) ->
            il.Emit(OpCodes.Ret)

        | Break _ | Next _ | Retry _ ->
            ()  // Phase 6

        // --- Error handling ---
        | Raise(exn, _) ->
            emitExpr ctx exn
            il.Emit(OpCodes.Throw)
        | BeginRescue _ | InlineRescue _ ->
            il.Emit(OpCodes.Ldnull)  // Phase 6

        // --- Loops ---
        | While(cond, body, _) ->
            let condInstr = il.Create(OpCodes.Nop)
            let endInstr  = il.Create(OpCodes.Nop)
            il.Append(condInstr)
            emitExpr ctx cond
            il.Emit(OpCodes.Brfalse, endInstr)
            body |> List.iter (fun e -> emitExpr ctx e)
            il.Emit(OpCodes.Br, condInstr)
            il.Append(endInstr)

        | Until(cond, body, _) ->
            let condInstr = il.Create(OpCodes.Nop)
            let endInstr  = il.Create(OpCodes.Nop)
            il.Append(condInstr)
            emitExpr ctx cond
            il.Emit(OpCodes.Brtrue, endInstr)
            body |> List.iter (fun e -> emitExpr ctx e)
            il.Emit(OpCodes.Br, condInstr)
            il.Append(endInstr)

        | Loop(body, _) ->
            let loopInstr = il.Create(OpCodes.Nop)
            il.Append(loopInstr)
            body |> List.iter (fun e -> emitExpr ctx e)
            il.Emit(OpCodes.Br, loopInstr)

        // Postfix forms
        | PostfixIf(body, cond, _) ->
            let endInstr = il.Create(OpCodes.Nop)
            emitExpr ctx cond
            il.Emit(OpCodes.Brfalse, endInstr)
            emitExpr ctx body
            il.Append(endInstr)

        | PostfixUnless(body, cond, _) ->
            let endInstr = il.Create(OpCodes.Nop)
            emitExpr ctx cond
            il.Emit(OpCodes.Brtrue, endInstr)
            emitExpr ctx body
            il.Append(endInstr)

        // --- Not-yet-implemented → push null placeholder ---
        | _ ->
            il.Emit(OpCodes.Ldnull)

    // Emit an if/elsif/else chain
    and emitIfChain (ctx: EmitContext) cond thenBranch elsifs elseBranch =
        let il = ctx.IL
        let endInstr = il.Create(OpCodes.Nop)

        // Emit condition
        emitExpr ctx cond
        let skipThen = il.Create(OpCodes.Nop)
        il.Emit(OpCodes.Brfalse, skipThen)
        // Then branch
        thenBranch |> List.iter (fun e -> emitExpr ctx e)
        il.Emit(OpCodes.Br, endInstr)
        il.Append(skipThen)

        // Elsif branches
        for (elsifCond, elsifBody) in elsifs do
            let skipElsif = il.Create(OpCodes.Nop)
            emitExpr ctx elsifCond
            il.Emit(OpCodes.Brfalse, skipElsif)
            elsifBody |> List.iter (fun e -> emitExpr ctx e)
            il.Emit(OpCodes.Br, endInstr)
            il.Append(skipElsif)

        // Else branch
        match elseBranch with
        | Some eb -> eb |> List.iter (fun e -> emitExpr ctx e)
        | None    -> ()

        il.Append(endInstr)

    // ---------------------------------------------------------------------------
    // Body-emission pass: fill method bodies and emit property accessors
    // ---------------------------------------------------------------------------

    let rec emitDecl (ownerType: TypeDefinition) (d: Decl) =
        match d with

        | MethodDecl m ->
            let key = if ownerType = moduleClass then "::" + m.Name else ownerType.Name + "::" + m.Name
            match methodDefMap.TryGetValue(key) with
            | true, methDef ->
                methDef.Body.InitLocals <- true
                let il = methDef.Body.GetILProcessor()
                let isInstance = (ownerType <> moduleClass)
                let ctx = {
                    IL          = il
                    Method      = methDef
                    Locals      = System.Collections.Generic.Dictionary<string, VariableDefinition>()
                    Module      = md
                    CurrentType = if isInstance then Some ownerType else None
                }
                // For .ctor: call the base Object constructor first
                if m.Name = "initialize" then
                    let objCtor = importCtor md typeof<obj> [||]
                    il.Emit(OpCodes.Ldarg_0)
                    il.Emit(OpCodes.Call, objCtor)
                match m.Body with
                | Some body -> body |> List.iter (fun expr -> emitExpr ctx expr)
                | None -> ()
                il.Emit(OpCodes.Ret)
            | _ -> ()

        | PropertyDecl p ->
            // Emit getter and (for PropertyRW) setter for the backing field
            let fieldDef = ownerType.Fields |> Seq.tryFind (fun f -> f.Name = backingFieldName p.Name)
            match fieldDef with
            | None -> ()
            | Some field ->
                let (_, getterName, setterName) = propertyAccessors p.Name
                let fieldType = resolveToClrType p.TypeAnnot
                // Getter
                let getter = MethodDefinition(
                    getterName,
                    MethodAttributes.Public ||| MethodAttributes.HideBySig ||| MethodAttributes.SpecialName,
                    fieldType)
                ownerType.Methods.Add(getter)
                let getterIl = getter.Body.GetILProcessor()
                getterIl.Emit(OpCodes.Ldarg_0)
                getterIl.Emit(OpCodes.Ldfld, field)
                getterIl.Emit(OpCodes.Ret)
                // Setter (PropertyRW only)
                if p.Kind = PropertyRW then
                    let setter = MethodDefinition(
                        setterName,
                        MethodAttributes.Public ||| MethodAttributes.HideBySig ||| MethodAttributes.SpecialName,
                        voidType)
                    setter.Parameters.Add(ParameterDefinition("value", ParameterAttributes.None, fieldType))
                    ownerType.Methods.Add(setter)
                    let setterIl = setter.Body.GetILProcessor()
                    setterIl.Emit(OpCodes.Ldarg_0)
                    setterIl.Emit(OpCodes.Ldarg_1)
                    setterIl.Emit(OpCodes.Stfld, field)
                    setterIl.Emit(OpCodes.Ret)

        | ClassDecl c ->
            let classDef = classDefMap[c.Name]
            // Emit property accessor methods first so method bodies can reference them
            c.Members |> List.iter (fun m ->
                match m with PropertyDecl _ -> emitDecl classDef m | _ -> ())
            // Then emit method bodies
            c.Members |> List.iter (fun m ->
                match m with MethodDecl _ -> emitDecl classDef m | _ -> ())

        | _ -> ()

    // Body-emission pass: walk all top-level declarations
    program.Declarations |> List.iter (emitDecl moduleClass)

    // If there's a `main` method, set it as the entry point and switch to Console module
    let mainMethod =
        moduleClass.Methods |> Seq.tryFind (fun m -> m.Name = "Main" || m.Name = "main")
    match mainMethod with
    | Some m ->
        m.Attributes <- m.Attributes ||| MethodAttributes.Static
        asm.EntryPoint <- m
        // Switch from Dll to Console executable
        md.Kind <- ModuleKind.Console
    | None -> ()

    { Assembly = asm; Diagnostics = diags |> Seq.toList }

/// Writes the assembly to a file.
let writeAssembly (result: EmitResult) (outputPath: string) =
    let writerParams = WriterParameters()
    result.Assembly.Write(outputPath, writerParams)
