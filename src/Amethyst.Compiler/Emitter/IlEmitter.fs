module Amethyst.Compiler.Emitter.IlEmitter

open Mono.Cecil
open Mono.Cecil.Cil
open Amethyst.Compiler.Parser.Ast
open Amethyst.Compiler.Diagnostics
open Amethyst.Compiler.CompilerOptions
open NameMangler

// ---------------------------------------------------------------------------
// IL Emitter (Phase 3 stub — hello world capable)
// ---------------------------------------------------------------------------
// Uses Mono.Cecil to build an AssemblyDefinition in memory, then writes to disk.
// This stub can emit a simple program that calls Console.WriteLine.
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
    if m = null then failwith $"Method not found: {declaringType.FullName}.{methodName}"
    md.ImportReference(m)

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
    let boolType   = md.TypeSystem.Boolean

    // Import Console.WriteLine(string)
    let consoleWriteLine =
        importMethod md typeof<System.Console> "WriteLine" [| typeof<string> |]

    // Create a top-level module class (holds top-level methods)
    let moduleClass = TypeDefinition(
        defaultArg options.RootNamespace "",
        options.AssemblyName + "Module",
        TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed,  // static class
        objType)
    md.Types.Add(moduleClass)

    // ---------------------------------------------------------------------------
    // Emit expressions (Phase 3 subset: literals + puts/Console.WriteLine calls)
    // ---------------------------------------------------------------------------

    let emitExpr (il: ILProcessor) (expr: Expr) =
        let rec emitE expr =
            match expr with
            | IntLiteral (v, _) ->
                il.Emit(OpCodes.Ldc_I4, int v)
            | FloatLiteral (v, _) ->
                il.Emit(OpCodes.Ldc_R8, v)
            | BoolLiteral (b, _) ->
                il.Emit(if b then OpCodes.Ldc_I4_1 else OpCodes.Ldc_I4_0)
            | NilLiteral _ ->
                il.Emit(OpCodes.Ldnull)
            | StringLiteral (parts, _) ->
                // Phase 3: only plain text supported
                let text =
                    parts |> List.map (function
                        | TextPart t -> t
                        | InterpPart _ -> "<?>"  // placeholder
                    ) |> String.concat ""
                il.Emit(OpCodes.Ldstr, text)
            | Call (None, "puts", [], [PosArg arg], None, _) ->
                emitE arg
                il.Emit(OpCodes.Call, consoleWriteLine)
            | Call (None, "print", [], [PosArg arg], None, _) ->
                let writeMethod = importMethod md typeof<System.Console> "Write" [| typeof<string> |]
                emitE arg
                il.Emit(OpCodes.Call, writeMethod)
            | _ ->
                // Phase 3: unsupported expression — emit null as placeholder
                il.Emit(OpCodes.Ldnull)
        emitE expr

    // ---------------------------------------------------------------------------
    // Emit a method declaration
    // ---------------------------------------------------------------------------

    let emitMethod (ownerType: TypeDefinition) (m: MethodDef) =
        let ilName, _ = mangleName m.Name
        let attrs =
            (if m.IsStatic then MethodAttributes.Static else MethodAttributes.HideBySig) |||
            MethodAttributes.Public
        let methDef = MethodDefinition(ilName, attrs, voidType)  // return type stub
        ownerType.Methods.Add(methDef)

        let il = methDef.Body.GetILProcessor()
        match m.Body with
        | Some body ->
            body |> List.iter (fun expr -> emitExpr il expr)
        | None -> ()
        il.Emit(OpCodes.Ret)

    // ---------------------------------------------------------------------------
    // Walk top-level declarations
    // ---------------------------------------------------------------------------

    let rec emitDecl (ownerType: TypeDefinition) (d: Decl) =
        match d with
        | MethodDecl m ->
            emitMethod ownerType { m with IsStatic = true }  // top-level methods are static
        | ExprStatement expr ->
            // Top-level expressions: emit into a synthetic __Main method
            ()  // handled below
        | ClassDecl c ->
            let classDef = TypeDefinition(
                defaultArg options.RootNamespace "",
                c.Name,
                TypeAttributes.Public ||| TypeAttributes.Class,
                objType)
            md.Types.Add(classDef)
            c.Members |> List.iter (emitDecl classDef)
        | _ -> ()  // Other declarations stubbed for Phase 3

    program.Declarations |> List.iter (emitDecl moduleClass)

    // If there's a `main` method in the module class, set it as entry point.
    let mainMethod =
        moduleClass.Methods |> Seq.tryFind (fun m -> m.Name = "Main" || m.Name = "main")
    match mainMethod with
    | Some m ->
        m.Attributes <- m.Attributes ||| MethodAttributes.Static
        asm.EntryPoint <- m
    | None -> ()

    { Assembly = asm; Diagnostics = diags |> Seq.toList }

/// Writes the assembly to a file.
let writeAssembly (result: EmitResult) (outputPath: string) =
    let writerParams = WriterParameters()
    result.Assembly.Write(outputPath, writerParams)
