# Software Design (example)

> **This document is an example, not a specification.** It illustrates one possible way to organize the code. Names, layers, rules and snippets are not binding; feature plans and decisions made during development take precedence.

Layered design for the DevMail API, organized by feature. There is one API project, `DevMail.csproj`, in `api/DevMail/`, next to `Program.cs` and `appsettings.json`. Each feature is a folder under `src/` and holds its own layers. A request flows through five pieces:

```
HTTP request
   │
   ▼
DTO  ──►  Endpoint  ──►  Service  ──►  Repository  ──►  Entity  ──►  PostgreSQL
(contract) (HTTP)       (rules)       (persistence)    (model)
```

The example below uses a `Users` feature. Replace it with the real domain terms (see the project glossary).

## 1. Rules of the road

| Layer      | Responsibility                                        | Knows about                           | Must NOT know about                |
|------------|-------------------------------------------------------|---------------------------------------|------------------------------------|
| DTO        | Shape of data going in/out of the API                 | nothing                               | Entities, EF Core                  |
| Endpoint   | HTTP: routing, status codes, binding                  | DTOs, Service interface               | Repositories, Entities, EF Core    |
| Service    | Business rules, orchestration, DTO ↔ Entity mapping   | DTOs, Entities, Repository interface  | HTTP (`HttpContext`, status codes) |
| Repository | Data access (queries, save)                           | Entities, `DbContext`                 | DTOs, business rules               |
| Entity     | Domain model persisted in the database                | nothing                               | DTOs, EF Core types                |

Dependency direction inside a feature is one way: **Endpoint → Service → Repository → Entity**. DTOs live at the edge and are mapped to entities inside the Service.

Key rules:

- An Entity is never returned from an endpoint. Always map to a response DTO.
- Services and repositories are exposed through interfaces and registered in DI.
- Business rules live only in the Service. Endpoints stay thin; repositories stay dumb.
- Services return domain results or throw domain exceptions. They never return HTTP status codes.
- A feature does not reach into another feature's Repository or Entity. It calls the other feature's Service interface.
- Each feature exposes one DI extension (`AddUsers`), so `Program.cs` does not name concrete classes.

## 2. Folder layout

```
api/
├── DevMail.sln
├── compose.yaml
├── DevMail/
│   ├── DevMail.csproj
│   ├── Dockerfile
│   ├── Program.cs
│   ├── appsettings.json
│   └── src/
│       ├── Data/
│       │   └── AppDbContext.cs
│       └── Users/
│           ├── DependencyInjection.cs
│           ├── DTOs/
│           │   ├── CreateUserRequest.cs
│           │   └── UserResponse.cs
│           ├── Endpoints/
│           │   └── UserEndpoints.cs
│           ├── Entities/
│           │   └── User.cs
│           ├── Repositories/
│           │   ├── IUserRepository.cs
│           │   └── UserRepository.cs
│           └── Services/
│               ├── IUserService.cs
│               └── UserService.cs
└── DevMail.Tests/
    ├── DevMail.Tests.csproj
    └── Users/
        └── UserServiceTests.cs
```

A new feature (for example `Messages/`) is a sibling of `Users/` with the same five subfolders.

Notes:

- The folder and namespace are `Users` (plural), not `User`. A namespace named `User` clashes with the `User` entity inside it: `User` would resolve to the namespace, not the class.
- `Data/` holds what is shared by all features: the `DbContext`. Each feature adds its `DbSet` there.
- Interface and implementation share a directory (`IUserService` next to `UserService`).
- Namespaces follow the folders: `DevMail.Users.Services`, `DevMail.Users.Entities`, and so on.
- `DevMail.csproj`, `Program.cs` and `appsettings.json` stay at the project root, outside `src/`. `src/` holds only feature code and shared code (`Data/`).
- Everything backend lives under `api/`. The solution and `compose.yaml` sit at `api/`; the API project is `api/DevMail/` and the tests are `api/DevMail.Tests/`.
- Tests go in a separate project, `DevMail.Tests`, a sibling of `DevMail/` that mirrors the feature folders. Never inside `src/`. Since it is outside the API project folder, the SDK does not compile it into the API.
- Trade-off: it is one project, so the compiler does not block a forbidden reference (for example an Endpoint using a Repository). The rules in section 1 are kept by convention and code review. If that fails in practice, add architecture tests (see open items).
- The scaffold already has this layout: the solution at `api/`, the API project in `api/DevMail/` and the tests in `api/DevMail.Tests/`. Feature and shared code is added under `api/DevMail/src/`.

## 3. Layer by layer, with code

### 3.1 Entity

Plain class that maps to a table. No DTO, HTTP or EF Core concerns.

```csharp
// src/Users/Entities/User.cs
namespace DevMail.Users.Entities;

public class User
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}
```

### 3.2 DTOs

Records, one file per direction. Request DTOs carry input only; response DTOs expose only what the client should see.

```csharp
// src/Users/DTOs/CreateUserRequest.cs
namespace DevMail.Users.DTOs;

public record CreateUserRequest(string Name, string Email);
```

```csharp
// src/Users/DTOs/UserResponse.cs
namespace DevMail.Users.DTOs;

public record UserResponse(Guid Id, string Name, string Email, DateTime CreatedAt);
```

### 3.3 Repository

Talks to the database through `DbContext`. Returns entities. No business rules.

```csharp
// src/Users/Repositories/IUserRepository.cs and UserRepository.cs
using DevMail.Data;
using DevMail.Users.Entities;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Users.Repositories;

public interface IUserRepository
{
    Task<User?> GetByIdAsync(Guid id, CancellationToken ct);
    Task AddAsync(User user, CancellationToken ct);
}

public class UserRepository(AppDbContext db) : IUserRepository
{
    public Task<User?> GetByIdAsync(Guid id, CancellationToken ct) =>
        db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);

    public async Task AddAsync(User user, CancellationToken ct)
    {
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
    }
}
```

### 3.4 Service

Holds the rules and does the mapping. Receives a request DTO, returns a response DTO.

```csharp
// src/Users/Services/IUserService.cs and UserService.cs
using DevMail.Users.DTOs;
using DevMail.Users.Entities;
using DevMail.Users.Repositories;

namespace DevMail.Users.Services;

public interface IUserService
{
    Task<UserResponse> CreateAsync(CreateUserRequest request, CancellationToken ct);
    Task<UserResponse?> GetByIdAsync(Guid id, CancellationToken ct);
}

public class UserService(IUserRepository repository) : IUserService
{
    public async Task<UserResponse> CreateAsync(CreateUserRequest request, CancellationToken ct)
    {
        // Business rule example: email is required.
        if (string.IsNullOrWhiteSpace(request.Email))
            throw new ArgumentException("Email is required.", nameof(request));

        var user = new User
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            Email = request.Email.Trim().ToLowerInvariant(),
            CreatedAt = DateTime.UtcNow
        };

        await repository.AddAsync(user, ct);
        return ToResponse(user);
    }

    public async Task<UserResponse?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        var user = await repository.GetByIdAsync(id, ct);
        return user is null ? null : ToResponse(user);
    }

    private static UserResponse ToResponse(User u) =>
        new(u.Id, u.Name, u.Email, u.CreatedAt);
}
```

### 3.5 Endpoints

Minimal API, grouped per feature through an extension method. Only translates HTTP ↔ Service.

```csharp
// src/Users/Endpoints/UserEndpoints.cs
using DevMail.Users.DTOs;
using DevMail.Users.Services;

namespace DevMail.Users.Endpoints;

public static class UserEndpoints
{
    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/users").WithTags("Users");

        group.MapPost("/", async (CreateUserRequest request, IUserService service, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(request, ct);
            return Results.Created($"/api/users/{created.Id}", created);
        });

        group.MapGet("/{id:guid}", async (Guid id, IUserService service, CancellationToken ct) =>
        {
            var user = await service.GetByIdAsync(id, ct);
            return user is null ? Results.NotFound() : Results.Ok(user);
        });

        return app;
    }
}
```

### 3.6 DbContext

Shared by all features. Each feature adds its `DbSet`.

```csharp
// src/Data/AppDbContext.cs
using DevMail.Users.Entities;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
}
```

### 3.7 Feature DI

Each feature registers its own pieces.

```csharp
// src/Users/DependencyInjection.cs
using DevMail.Users.Repositories;
using DevMail.Users.Services;

namespace DevMail.Users;

public static class DependencyInjection
{
    public static IServiceCollection AddUsers(this IServiceCollection services)
    {
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IUserService, UserService>();
        return services;
    }
}
```

### 3.8 Wiring in `Program.cs`

```csharp
// Program.cs
using DevMail.Data;
using DevMail.Users;
using DevMail.Users.Endpoints;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Default")));

builder.Services.AddUsers();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.MapUserEndpoints();

app.Run();
```

## 4. Request walkthrough: `POST /api/users`

1. The endpoint binds the JSON body into `CreateUserRequest` (DTO).
2. The endpoint calls `IUserService.CreateAsync`.
3. The service checks the rules, builds a `User` (Entity) and calls `IUserRepository.AddAsync`.
4. The repository saves it through `AppDbContext`.
5. The service maps the entity to `UserResponse` and returns it.
6. The endpoint answers `201 Created` with the response DTO.

## 5. Open items (to decide before the first feature)

These are proposals, not decisions. Each one needs a yes/no.

| # | Topic | Recommendation | Why |
|---|-------|----------------|-----|
| 1 | Validation | FluentValidation for request DTOs | Rules live in validator classes, out of controllers and services |
| 2 | Error handling | Domain exceptions + one global `IExceptionHandler` mapping to `ProblemDetails` | Keeps endpoints free of try/catch and status-code logic |
| 3 | Mapping | Manual mapping methods (as above) | Few fields, explicit, no library to maintain. Revisit if mapping becomes repetitive |
| 4 | Database access | EF Core + Npgsql, migrations in the project | Matches the Postgres in `compose.yaml` |
| 5 | Repository over `DbContext` | Keep the repository layer | Requested design; also isolates queries and eases service tests with fakes |
| 6 | Tests | `DevMail.Tests`: unit tests for Services (fake repository), integration tests for Endpoints, mirroring the feature folders | Follows the "tests live apart" rule |
| 7 | Layer rules | Convention + code review now; add architecture tests (NetArchTest) if a rule gets broken | One project cannot block forbidden references at compile time |
