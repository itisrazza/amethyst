---
title: Amethyst on the Rocks
description: A batteries-included web framework for Amethyst. Serve chilled.
sidebar:
  label: Overview
  order: 0
  badge: { text: Proposed, variant: caution }
---

:::caution[Proposed design]
Amethyst on the Rocks doesn't exist yet. These pages are a design sketch, written as if
it did. Please develop responsibly.
:::

**Amethyst on the Rocks** (just **Rocks** to its friends) is a web framework for
Amethyst in the spirit of Ruby on Rails: conventions over configuration, generators for
the boring parts, and one obvious place for everything.

Underneath it is ASP.NET Core, so Rocks gets Kestrel, dependency injection and
middleware for free. Rocks supplies the conventions and the good vibes. ASP.NET does the
heavy lifting, as it has for years, mostly without complaint.

:::tip[Why "on the Rocks"?]
"Amethyst" comes from the Greek _amethystos_, "not intoxicated". The ancient Greeks
believed the stone kept you sober, and drank from amethyst cups to prove it. So this is
a web framework named after a drink, built on a rock that was supposed to stop you
having one. We think that's balance.
:::

## A taste

```amethyst title="config/routes.am"
Rocks.routes do
  root "posts#index"

  resources :posts do
    resources :comments, only: [:create]
  end
end
```

```amethyst title="app/controllers/posts_controller.am"
class PostsController < Rocks::Controller
  def index: Response
    render :index, posts: Post.order(:created_at, :desc).all
  end

  def show(id: Int): Response
    post = Post.find(id)
    return not_found unless post
    render :show, post: post
  end
end
```

```amethyst title="app/models/post.am"
class Post < Strata::Record
  @[Required]
  property title: String

  property body: String
end
```

## The parts

Every good rock has layers. Rocks has five:

| Part | Does | Rails equivalent | |
|---|---|---|---|
| [Veins](routing.md) | Routing | Routes | Veins are how things travel through rock. |
| [Controllers](controllers.md) | Handle requests | Action Controller | No pun. We tried. |
| [Strata](models.md) | Models, queries, migrations | Active Record | Your data, settled in layers. |
| [Facet](views.md) | Templates | Action View / ERB | Every page has many facets. |
| [Tumbler](jobs.md) | Background jobs | Active Job | Polishes things slowly, out of sight. |

## Getting started

Install the `rocks` command, create an app, and serve it:

```bash
dotnet tool install --global Amethyst.Rocks.Cli
rocks new blog
cd blog
rocks generate scaffold Post title:String body:Text
rocks db migrate
rocks serve
```

Your app is now running at `http://localhost:5000`, served chilled.

## Project layout

```
blog/
├── blog.amethystproj
├── project.am            # dependencies, including Amethyst.Rocks
├── app/
│   ├── controllers/
│   ├── models/
│   ├── views/
│   └── jobs/
├── config/
│   ├── routes.am
│   └── database.am
└── db/
    └── migrations/
```

Rocks finds things by convention: `PostsController` lives in
`app/controllers/posts_controller.am`, and its `index` action renders
`app/views/posts/index.facet`. Put things where Rocks expects them and you'll rarely
write configuration. Put them anywhere else and you'll write configuration, and also an
apology.

## Configuration

Configuration is plain Amethyst, using a [receiver block](../../reference/closures.md#receiver-blocks):

```amethyst title="config/database.am"
Rocks.configure do
  database adapter: :postgres, url: env("DATABASE_URL")

  environment :test do
    database adapter: :sqlite, url: "db/test.sqlite3"
  end
end
```

## The Rocks doctrine

1. **Convention over configuration.** Sensible defaults, so you only configure what's
   actually unusual about your app.
2. **Types all the way down.** Routes, parameters, models and templates are all
   checked by the compiler. A typo in a view is a build error, not a support ticket.
3. **It's just .NET.** Any ASP.NET Core middleware, NuGet package or C# library works.
   Rocks is a dialect, not a walled garden.
4. **Stay sober.** No magic you can't find with Go to Definition.
