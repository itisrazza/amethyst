module Amethyst.Compiler.CompilerOptions

type CompilerOptions = {
    /// Whether null safety is on by default (can be overridden per-file with `null_safety off`).
    NullSafety        : bool
    /// Target .NET framework moniker, e.g. "net8.0".
    TargetFramework   : string
    /// Output assembly name (without extension).
    AssemblyName      : string
    /// Root namespace injected when no `namespace` directive is present.
    RootNamespace     : string option
}

let defaultOptions = {
    NullSafety      = true
    TargetFramework = "net8.0"
    AssemblyName    = "AmethystOutput"
    RootNamespace   = None
}
