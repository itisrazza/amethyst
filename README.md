# Amethyst

a toy programming language, inspired by [Ruby] and [Crystal], but on top of .NET.

[Ruby]: https://www.ruby-lang.org/en/
[Crystal]: https://crystal-lang.org/

```ruby
class Greeter
  property name: String

  def initialize(name: String): Void
    @name = name
  end

  def greet: Void
    puts "Hi, #{name}"
  end
end

def main: Void
  greeter = Greeter.new("Razz")
  greeter.greet
end
```
