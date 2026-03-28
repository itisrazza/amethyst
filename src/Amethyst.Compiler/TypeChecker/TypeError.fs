module Amethyst.Compiler.TypeChecker.TypeError

open Amethyst.Compiler.Diagnostics

type TypeError =
    | UndefinedVariable    of name: string * span: SourceSpan
    | TypeMismatch         of expected: string * got: string * span: SourceSpan
    | NotBoolCondition     of got: string * span: SourceSpan
    | NullableAccess       of name: string * span: SourceSpan
    | MethodNotFound       of typeName: string * methodName: string * span: SourceSpan
    | ReturnTypeMissing    of methodName: string * span: SourceSpan
    | QuestionMethodNotBool of methodName: string * span: SourceSpan
    | BangMethodCollision  of methodName: string * span: SourceSpan
    | AwaitOutsideAsync    of span: SourceSpan
    | AbstractInstantiation of typeName: string * span: SourceSpan
    | PrivateAccess        of typeName: string * memberName: string * span: SourceSpan
    | NotImplemented       of typeName: string * protoName: string * memberName: string * span: SourceSpan

let toDiagnostic (e: TypeError) : Diagnostic =
    match e with
    | UndefinedVariable (name, span) ->
        error "AM3001" span $"Undefined variable '{name}'"
    | TypeMismatch (expected, got, span) ->
        error "AM3002" span $"Type mismatch: expected '{expected}', got '{got}'"
    | NotBoolCondition (got, span) ->
        error "AM3003" span $"'if' condition must be 'Bool' or 'Any?', got '{got}'"
    | NullableAccess (name, span) ->
        error "AM3004" span $"'{name}' is nullable — use '&.' or check for nil first"
    | MethodNotFound (typeName, methodName, span) ->
        error "AM3005" span $"Method '{methodName}' not found on type '{typeName}'"
    | ReturnTypeMissing (methodName, span) ->
        warning "AM3006" span $"Public method '{methodName}' is missing a return type annotation"
    | QuestionMethodNotBool (methodName, span) ->
        error "AM3007" span $"'?' method '{methodName}' must return 'Bool'"
    | BangMethodCollision (methodName, span) ->
        error "AM3008" span $"'!' method '{methodName}' collides with non-'!' variant of the same name"
    | AwaitOutsideAsync span ->
        error "AM3009" span "'await' can only be used inside an 'async' method"
    | AbstractInstantiation (typeName, span) ->
        error "AM3010" span $"Cannot instantiate abstract class '{typeName}'"
    | PrivateAccess (typeName, memberName, span) ->
        error "AM3011" span $"'{memberName}' is private on '{typeName}'"
    | NotImplemented (typeName, protoName, memberName, span) ->
        error "AM3012" span $"'{typeName}' must implement '{memberName}' from protocol '{protoName}'"
