# Software Design

Layered design for the DevMail API. A request flows through five pieces:

```
HTTP request
   │
   ▼
DTO  ──►  Endpoint  ──►  Service  ──►  Repository  ──►  Entity  ──►  PostgreSQL
(contract) (HTTP)       (rules)       (persistence)    (model)
```

The example below uses a `Message` feature. Replace it with the real domain terms (see the project glossary).

## 1. Rules of the road

| Layer      | Responsibility                                        | Knows about                | Must NOT know about          |
|------------|-------------------------------------------------------|----------------------------|------------------------------|
| DTO        | Shape of data going in/out of the API                 | nothing                    | Entities, EF Core            |
| Endpoint   | HTTP: routing, status codes, binding, validation call | DTOs, Service interface    | Repositories, Entities, EF   |
| Service    | Business rules, orchestration, DTO ↔ Entity mapping   | DTOs, Entities, Repository interface | HTTP (`HttpContext`, status codes) |
| Repository | Data access (queries, save)                           | Entities, `DbContext`      | DTOs, business rules         |
| Entity     | Domain model persisted in the database                | nothing                    | DTOs, EF Core types          |

Dependency direction is one way: **Endpoint → Service → Repository → Entity**. DTOs live at the edge and are mapped to entities inside the Service.

Key rules:

- An Entity is never returned from an endpoint. Always map to a response DTO.
- Services and repositories are exposed through interfaces and registered in DI.
- Business rules live only in the Service. Endpoints stay thin; repositories stay dumb.
- Services return domain results or throw domain exceptions. They never return HTTP status codes.

## 2. Folder layout (by layer)

One directory per layer. Each file is named after its feature (`Message...`). The namespace follows the directory.

```
DevMail/
├── Program.cs
├── DTOs/
│   ├── CreateMessageRequest.cs
│   └── MessageResponse.cs
├── Endpoints/
│   └── MessageEndpoints.cs
├── Services/
│   ├── IMessageService.cs
│   └── MessageService.cs
├── Repositories/
│   ├── IMessageRepository.cs
│   └── MessageRepository.cs
├── Entities/
│   └── Message.cs
└── Data/
    └── AppDbContext.cs
```

Notes:

- `Endpoints/` and `Data/` are not in the original list. They are needed: the endpoints are layer 2 of the flow, and the `DbContext` has to live somewhere.
- Interface and implementation share the same directory (`IMessageService` next to `MessageService`).
- Trade-off: with many features, each directory grows and one feature is spread across six folders. If that hurts later, move to feature folders with layers inside. Not needed now.

Tests go in a separate project (`DevMail.Tests`), never inside `DevMail/`.

## 3. Layer by layer, with code

### 3.1 Entity

Plain class that maps to a table. No DTO or HTTP concerns.

```csharp
namespace DevMail.Entities;

public class Message
{
    public Guid Id { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}
```

### 3.2 DTOs

Records, one file per direction. Request DTOs carry input only; response DTOs expose only what the client should see.

```csharp
// DTOs/CreateMessageRequest.cs
namespace DevMail.DTOs;

public record CreateMessageRequest(string Subject, string Body);
```

```csharp
// DTOs/MessageResponse.cs
namespace DevMail.DTOs;

public record MessageResponse(Guid Id, string Subject, string Body, DateTime CreatedAt);
```

### 3.3 Repository

Talks to the database through `DbContext`. Returns entities. No business rules.

```csharp
// Repositories/IMessageRepository.cs and MessageRepository.cs
using DevMail.Data;
using DevMail.Entities;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Repositories;

public interface IMessageRepository
{
    Task<Message?> GetByIdAsync(Guid id, CancellationToken ct);
    Task AddAsync(Message message, CancellationToken ct);
}

public class MessageRepository(AppDbContext db) : IMessageRepository
{
    public Task<Message?> GetByIdAsync(Guid id, CancellationToken ct) =>
        db.Messages.FirstOrDefaultAsync(m => m.Id == id, ct);

    public async Task AddAsync(Message message, CancellationToken ct)
    {
        db.Messages.Add(message);
        await db.SaveChangesAsync(ct);
    }
}
```

### 3.4 Service

Holds the rules and does the mapping. Receives a request DTO, returns a response DTO.

```csharp
// Services/IMessageService.cs and MessageService.cs
using DevMail.DTOs;
using DevMail.Entities;
using DevMail.Repositories;

namespace DevMail.Services;

public interface IMessageService
{
    Task<MessageResponse> CreateAsync(CreateMessageRequest request, CancellationToken ct);
    Task<MessageResponse?> GetByIdAsync(Guid id, CancellationToken ct);
}

public class MessageService(IMessageRepository repository) : IMessageService
{
    public async Task<MessageResponse> CreateAsync(CreateMessageRequest request, CancellationToken ct)
    {
        // Business rule example: subject is required.
        if (string.IsNullOrWhiteSpace(request.Subject))
            throw new ArgumentException("Subject is required.", nameof(request));

        var message = new Message
        {
            Id = Guid.NewGuid(),
            Subject = request.Subject.Trim(),
            Body = request.Body,
            CreatedAt = DateTime.UtcNow
        };

        await repository.AddAsync(message, ct);
        return ToResponse(message);
    }

    public async Task<MessageResponse?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        var message = await repository.GetByIdAsync(id, ct);
        return message is null ? null : ToResponse(message);
    }

    private static MessageResponse ToResponse(Message m) =>
        new(m.Id, m.Subject, m.Body, m.CreatedAt);
}
```

### 3.5 Endpoints

Minimal API, grouped per feature through an extension method. Only translates HTTP ↔ Service.

```csharp
// Endpoints/MessageEndpoints.cs
using DevMail.DTOs;
using DevMail.Services;

namespace DevMail.Endpoints;

public static class MessageEndpoints
{
    public static IEndpointRouteBuilder MapMessageEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/messages").WithTags("Messages");

        group.MapPost("/", async (CreateMessageRequest request, IMessageService service, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(request, ct);
            return Results.Created($"/api/messages/{created.Id}", created);
        });

        group.MapGet("/{id:guid}", async (Guid id, IMessageService service, CancellationToken ct) =>
        {
            var message = await service.GetByIdAsync(id, ct);
            return message is null ? Results.NotFound() : Results.Ok(message);
        });

        return app;
    }
}
```

### 3.6 DbContext

```csharp
// Data/AppDbContext.cs
using DevMail.Entities;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Message> Messages => Set<Message>();
}
```

### 3.7 Wiring in `Program.cs`

```csharp
using DevMail.Data;
using DevMail.Endpoints;
using DevMail.Repositories;
using DevMail.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Default")));

builder.Services.AddScoped<IMessageRepository, MessageRepository>();
builder.Services.AddScoped<IMessageService, MessageService>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.MapMessageEndpoints();

app.Run();
```

## 4. Request walkthrough: `POST /api/messages`

1. The endpoint binds the JSON body into `CreateMessageRequest` (DTO).
2. The endpoint calls `IMessageService.CreateAsync`.
3. The service checks the rules, builds a `Message` (Entity) and calls `IMessageRepository.AddAsync`.
4. The repository saves it through `AppDbContext`.
5. The service maps the entity to `MessageResponse` and returns it.
6. The endpoint answers `201 Created` with the response DTO.

## 5. Open items (to decide before the first feature)

These are proposals, not decisions. Each one needs a yes/no.

| # | Topic | Recommendation | Why |
|---|-------|----------------|-----|
| 1 | Validation | Start with simple checks in the Service; adopt FluentValidation when rules grow | Avoids a dependency before it pays off |
| 2 | Error handling | Domain exceptions + one global `IExceptionHandler` mapping to `ProblemDetails` | Keeps endpoints free of try/catch and status-code logic |
| 3 | Mapping | Manual mapping methods (as above) | Few fields, explicit, no library to maintain. Revisit if mapping becomes repetitive |
| 4 | Database access | EF Core + Npgsql, migrations in the project | Matches the Postgres in `docker-compose.yml` |
| 5 | Repository over `DbContext` | Keep the repository layer | Requested design; also isolates queries and eases service tests with fakes |
| 6 | Tests | `DevMail.Tests` project: unit tests for Services (fake repository), integration tests for Endpoints | Follows the "tests live apart" rule |
