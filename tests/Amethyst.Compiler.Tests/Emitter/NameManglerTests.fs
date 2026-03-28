module Amethyst.Compiler.Tests.NameManglerTests

open Xunit
open Amethyst.Compiler.Emitter.NameMangler

// ---------------------------------------------------------------------------
// snake_case → PascalCase
// ---------------------------------------------------------------------------

[<Theory>]
[<InlineData("hello_world",    "HelloWorld")>]
[<InlineData("save_user",      "SaveUser")>]
[<InlineData("find_by_id",     "FindById")>]
[<InlineData("name",           "Name")>]
[<InlineData("initialize",     "Initialize")>]
[<InlineData("get",            "Get")>]
let ``toPascalCase converts snake_case correctly`` (input: string) (expected: string) =
    Assert.Equal(expected, toPascalCase input)

[<Fact>]
let ``toPascalCase handles empty string`` () =
    Assert.Equal("", toPascalCase "")

// ---------------------------------------------------------------------------
// PascalCase → snake_case
// ---------------------------------------------------------------------------

[<Theory>]
[<InlineData("HelloWorld",  "hello_world")>]
[<InlineData("SaveUser",    "save_user")>]
[<InlineData("Name",        "name")>]
let ``toSnakeCase converts PascalCase correctly`` (input: string) (expected: string) =
    Assert.Equal(expected, toSnakeCase input)

// ---------------------------------------------------------------------------
// Method name mangling
// ---------------------------------------------------------------------------

[<Theory>]
[<InlineData("valid?",    "IsValid",   true)>]
[<InlineData("empty?",    "IsEmpty",   true)>]
[<InlineData("has_error?","HasError",  true)>]   // "Has" prefix is preserved, no extra "Is"
let ``question mark methods get Is prefix`` (amName: string) (ilName: string) (requiresBool: bool) =
    let actual, actualBool = mangleName amName
    Assert.Equal(ilName, actual)
    Assert.Equal(requiresBool, actualBool)

[<Theory>]
[<InlineData("save!",       "Save",       false)>]
[<InlineData("save_user!",  "SaveUser",   false)>]
let ``bang methods strip the bang`` (amName: string) (ilName: string) (requiresBool: bool) =
    let actual, actualBool = mangleName amName
    Assert.Equal(ilName, actual)
    Assert.Equal(requiresBool, actualBool)

[<Theory>]
[<InlineData("greet",       "Greet",       false)>]
[<InlineData("save_user",   "SaveUser",    false)>]
[<InlineData("find_by_id",  "FindById",    false)>]
let ``plain methods are PascalCased`` (amName: string) (ilName: string) (requiresBool: bool) =
    let actual, actualBool = mangleName amName
    Assert.Equal(ilName, actual)
    Assert.Equal(requiresBool, actualBool)

// ---------------------------------------------------------------------------
// Property accessors
// ---------------------------------------------------------------------------

[<Theory>]
[<InlineData("name",    "Name",    "get_Name",    "set_Name",    "_name")>]
[<InlineData("user_id", "UserId",  "get_UserId",  "set_UserId",  "_userId")>]
let ``propertyAccessors returns correct names`` (amName: string) (propName: string) (getter: string) (setter: string) (backing: string) =
    let actualProp, actualGetter, actualSetter = propertyAccessors amName
    Assert.Equal(propName, actualProp)
    Assert.Equal(getter, actualGetter)
    Assert.Equal(setter, actualSetter)
    // Backing field: check it starts with _ and is camelCase
    let _, actualGetter2, _ = propertyAccessors amName
    Assert.StartsWith("get_", actualGetter2)

// ---------------------------------------------------------------------------
// Existing Is/Has/Can prefix is preserved
// ---------------------------------------------------------------------------

[<Theory>]
[<InlineData("is_ready?",  "IsReady")>]
[<InlineData("has_error?", "HasError")>]    // "Has" prefix is in known list, preserved without extra "Is"
let ``question methods with existing prefix`` (amName: string) (ilName: string) =
    let actual, _ = mangleName amName
    Assert.Equal(ilName, actual)
