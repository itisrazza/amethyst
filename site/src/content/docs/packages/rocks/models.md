---
title: Strata (models)
description: Models, queries and migrations.
sidebar:
  order: 3
  badge: { text: Proposed, variant: caution }
---

:::caution[Proposed design]
Amethyst on the Rocks doesn't exist yet. This page describes how it would work.
:::

Strata is Rocks' object-relational mapper. Each model is a class that inherits from
`Strata::Record` and maps to a database table. Strata is built on Entity Framework Core,
so you get its database providers and its query translation, without its fondness for
the word "Async".

## Models

```amethyst title="app/models/post.am"
class Post < Strata::Record
  @[Required]
  @[Length(max: 120)]
  property title: String

  property body: String
  property published: Bool = false

  @[HasMany(Comment)]
  getter comments: Strata::Relation[Comment]

  def excerpt: String
    body.length > 100 ? body.substring(0, 100) + "…" : body
  end
end
```

By convention, `Post` maps to the `posts` table, `title` to the `title` column, and
every model gets `id`, `created_at` and `updated_at`. Override the conventions with
`@[Table("...")]` and `@[Column("...")]` when your schema predates your good taste.

## Queries

Queries are built by chaining, and only run when you ask for results:

```amethyst
recent = Post.where(published: true).order(:created_at, :desc).limit(10)

recent.all      # Array[Post]
recent.first    # Post?
recent.count    # Int
recent.any?     # Bool
```

Column names are checked against the model at compile time.
`Post.where(pubilshed: true)` doesn't compile, saving you from a query that would
politely return nothing forever.

### Finding one record

```amethyst
Post.find(42)       # Post? (nil if there's no such post)
Post.find!(42)      # Post, or raises RecordNotFoundException
```

:::note[About `find` and `find!`]
Both compile to `Find` in .NET, which the language spec
[doesn't allow](../../reference/overview.md#net-naming-interop) without an `@[Alias]`. So
`find!` is declared as `@[Alias("FindOrRaise")]`. Even frameworks have to follow the
rules. Especially frameworks.
:::

## Saving

```amethyst
post = Post.new(title: "Hello", body: "First!")
post.save       # Bool: false if validation failed
post.save!      # Void, or raises RecordInvalidException

post.errors     # Array[ValidationError], for the false case
```

Validations are attributes on properties: `@[Required]`, `@[Length(min:, max:)]`,
`@[Format(/regex/)]`, `@[Unique]` and `@[Range(min:, max:)]`.

## Associations

| Attribute | Means |
|---|---|
| `@[HasMany(Comment)]` | This record has many comments |
| `@[HasOne(Profile)]` | This record has one profile |
| `@[BelongsTo(Post)]` | This record has a `post_id` and a `post` |

```amethyst
post.comments.where(approved: true).count
comment.post.title
```

## Migrations

Migrations change your schema gradually, one layer at a time. Like erosion, but on
purpose.

```bash
rocks generate migration CreatePosts
```

```amethyst title="db/migrations/20261204120000_create_posts.am"
class CreatePosts < Strata::Migration
  def up
    create_table :posts do
      string  :title, null: false
      text    :body
      boolean :published, default: false
      timestamps
    end
  end

  def down
    drop_table :posts
  end
end
```

```bash
rocks db migrate    # apply pending migrations
rocks db rollback   # undo the last one
```

`create_table`'s block is a [receiver block](../../reference/closures.md#receiver-blocks)
whose `self` is a `Strata::TableBuilder`, so column types are methods and misspelling
`string` is a compile error.
