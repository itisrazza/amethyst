module Amethyst.Compiler.Emitter.IlEmitter

open Mono.Cecil
open Mono.Cecil.Cil
open Amethyst.Compiler.Parser.Ast
open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.CompilerOptions
open NameMangler

// ---------------------------------------------------------------------------
// IL Emitter (Phase 4 — locals, arithmetic, if/else, to_s, string interp)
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

// ---------------------------------------------------------------------------
// Slice 5 — EmitContext: threads IL processor and locals dictionary
// ---------------------------------------------------------------------------

type EmitContext = {
    IL     : ILProcessor
    Method : MethodDefinition
    Locals : System.Collections.Generic.Dictionary<string, VariableDefinition>
    Module : ModuleDefinition
}

/// Resolve a TypeRef to its CLR TypeReference for IL emission.
let private resolveToClrType (md: ModuleDefinition) (t: TypeRef) : TypeReference =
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
    | _                   -> md.TypeSystem.Object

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

    // Create a top-level module class (holds top-level methods)
    let moduleClass = TypeDefinition(
        defaultArg options.RootNamespace "",
        options.AssemblyName + "Module",
        TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed,
        objType)
    md.Types.Add(moduleClass)

    // ---------------------------------------------------------------------------
    // Slice 6 — Arithmetic and Slice 7 — If/Unless helpers
    // ---------------------------------------------------------------------------

    // Return the CLR TypeReference for a value-type-producing expression, or None
    // for expressions that produce a reference type (no boxing needed).
    // Must be called BEFORE emitting the expression, using ctx.Locals for lookups.
    let clrValueTypeOf (ctx: EmitContext) (expr: Expr) : TypeReference option =
        match expr with
        | IntLiteral _   -> Some (md.TypeSystem.Int32    :> TypeReference)
        | FloatLiteral _ -> Some (md.TypeSystem.Double   :> TypeReference)
        | BoolLiteral _  -> Some (md.TypeSystem.Boolean  :> TypeReference)
        | LocalRef(name, _) ->
            match ctx.Locals.TryGetValue(name) with
            | true, v when v.VariableType.IsValueType -> Some v.VariableType
            | _ -> None
        | _ -> None  // String literal, to_s result, or other reference type

    // ---------------------------------------------------------------------------
    // Core emitExpr (Slices 5–8)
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
            | _       -> il.Emit(OpCodes.Ldnull)  // missing; type checker should have caught

        | InstanceVar _ ->
            il.Emit(OpCodes.Ldnull)  // Phase 5

        | SelfRef _ | SuperRef _ ->
            il.Emit(OpCodes.Ldnull)  // Phase 5

        // --- Slice 5: Variable declaration ---
        | VarDecl(name, typeAnnot, value, _) ->
            let clrType = resolveToClrType md typeAnnot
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
        | Assign _ ->
            il.Emit(OpCodes.Ldnull)  // Phase 5: instance var / property / index assignment

        // --- Slice 6: Arithmetic and comparison ---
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
                // Short-circuit: already emitted both sides above (non-short-circuit for Phase 4)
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

        // --- Slice 6: .to_s / .to_i / .to_f method calls ---
        | Call(Some recv, "to_s", [], [], None, _) ->
            let vt = clrValueTypeOf ctx recv
            emitExpr ctx recv
            // Box value types with the CORRECT CLR type before calling ToString.
            // (Box System.Object on an int32 is invalid and produces a null reference.)
            match vt with
            | Some t -> il.Emit(OpCodes.Box, t)
            | None   -> ()  // Already a reference type — no boxing needed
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
            () // no-op

        // Other calls — Phase 5 stub
        | Call _ ->
            il.Emit(OpCodes.Ldnull)

        // Safe navigation — Phase 5 stub
        | SafeNavCall _ ->
            il.Emit(OpCodes.Ldnull)

        // Index — Phase 5 stub
        | Index _ | SafeIndex _ ->
            il.Emit(OpCodes.Ldnull)

        // --- Slice 7: If/Unless branching ---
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
            ()  // Phase 5

        // --- Error handling ---
        | Raise(exn, _) ->
            emitExpr ctx exn
            il.Emit(OpCodes.Throw)
        | BeginRescue _ | InlineRescue _ ->
            il.Emit(OpCodes.Ldnull)  // Phase 5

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
        // If we have an else or elsif, jump forward when condition is false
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
    // Slice 6: Emit a method declaration with correct return type
    // ---------------------------------------------------------------------------

    let emitMethod (ownerType: TypeDefinition) (m: MethodDef) =
        let ilName, _ = mangleName m.Name
        let attrs =
            MethodAttributes.Public |||
            (if m.IsStatic then MethodAttributes.Static else MethodAttributes.HideBySig)
        let retType = resolveToClrType md m.ReturnType
        let methDef = MethodDefinition(ilName, attrs, retType)

        // Add parameters
        for p in m.Params do
            let pType = resolveToClrType md p.TypeAnnot
            methDef.Parameters.Add(ParameterDefinition(p.Name, ParameterAttributes.None, pType))

        ownerType.Methods.Add(methDef)

        methDef.Body.InitLocals <- true
        let il  = methDef.Body.GetILProcessor()
        let ctx = {
            IL     = il
            Method = methDef
            Locals = System.Collections.Generic.Dictionary<string, VariableDefinition>()
            Module = md
        }

        match m.Body with
        | Some body ->
            body |> List.iter (fun expr -> emitExpr ctx expr)
        | None -> ()

        il.Emit(OpCodes.Ret)

    // ---------------------------------------------------------------------------
    // Walk top-level declarations
    // ---------------------------------------------------------------------------

    let rec emitDecl (ownerType: TypeDefinition) (d: Decl) =
        match d with
        | MethodDecl m ->
            emitMethod ownerType { m with IsStatic = true }  // top-level methods are static
        | ClassDecl c ->
            let classDef = TypeDefinition(
                defaultArg options.RootNamespace "",
                c.Name,
                TypeAttributes.Public ||| TypeAttributes.Class,
                objType)
            md.Types.Add(classDef)
            c.Members |> List.iter (emitDecl classDef)
        | _ -> ()  // Other declarations deferred to Phase 5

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
