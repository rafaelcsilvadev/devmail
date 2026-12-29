using System.Buffers.Text;
using System.Security.Claims;
using System.Text;
using DevMail.Data;
using DevMail.Email.DataType;
using DevMail.Email.DTOs;
using DevMail.Email.Enum;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Email;

public static class EmailEndpoints
{
    private const int MaxIdempotencyKeyLength = 100;

    public static void MapEmailEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/emails")
            .RequireAuthorization()
            .AddEndpointFilter(RequireExistingUser);

        group.MapPost("/", async (
                [FromBody] SendEmailDTO request,
                [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
                ClaimsPrincipal principal,
                IValidator<SendEmailDTO> validator,
                IEmailService service,
                CancellationToken ct) =>
            {
                if (!IsValidKey(idempotencyKey))
                {
                    return InvalidKey();
                }

                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                {
                    return Results.ValidationProblem(validation.ToDictionary());
                }

                var result = await service.SendEmailAsync(
                    request.To, idempotencyKey!, UserId(principal), request.Subject, request.Body, ct);

                return Queued(result);
            })
            .RequireRateLimiting("sendEmail");

        group.MapGet("/", async (
                [FromQuery] string? box,
                [FromQuery] string? cursor,
                [FromQuery] int? limit,
                ClaimsPrincipal principal,
                IEmailService service,
                CancellationToken ct) =>
            {
                if (!TryParseBox(box, out var emailBox))
                {
                    return Invalid("box", "Use inbox, sent or drafts.");
                }

                EmailCursorDataType? after = null;
                if (cursor is not null && !TryDecodeCursor(cursor, out after))
                {
                    return Invalid("cursor", "The cursor is not valid.");
                }

                try
                {
                    var page = await service.GetEmailsAsync(UserId(principal), emailBox, after, limit, ct);
                    var next = page.NextCursor is null ? null : EncodeCursor(page.NextCursor);
                    return Results.Ok(new { items = page.Items, nextCursor = next });
                }
                catch (ValidationException e) when (e.Message == StatusCodes.Status400BadRequest.ToString())
                {
                    return Invalid("limit", "Use a value from 1 to 50.");
                }
            });

        group.MapGet("/{id:guid}", async (
                Guid id,
                ClaimsPrincipal principal,
                IEmailService service,
                CancellationToken ct) =>
            {
                try
                {
                    var email = await service.GetOneEmailAsync(UserId(principal), id, ct);
                    return Results.Ok(new
                    {
                        email.Id,
                        email.SenderName,
                        email.SenderEmail,
                        email.Recipients,
                        email.Subject,
                        email.Body,
                        Status = email.Status.ToString().ToLowerInvariant(),
                        email.Date,
                    });
                }
                catch (ValidationException e) when (e.Message == StatusCodes.Status404NotFound.ToString())
                {
                    return Results.NotFound();
                }
            });

        group.MapPut("/{id:guid}", async (
                Guid id,
                [FromBody] SendEmailDTO request,
                ClaimsPrincipal principal,
                IValidator<SendEmailDTO> validator,
                IEmailService service,
                CancellationToken ct) =>
            {
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                {
                    return Results.ValidationProblem(validation.ToDictionary());
                }

                try
                {
                    await service.UpdateDraftAsync(
                        request.To, UserId(principal), id, request.Subject, request.Body, ct);
                    return Results.NoContent();
                }
                catch (ValidationException e) when (e.Message == StatusCodes.Status404NotFound.ToString())
                {
                    return Results.NotFound();
                }
                catch (ValidationException e) when (e.Message == StatusCodes.Status409Conflict.ToString())
                {
                    return Results.Conflict();
                }
            });

        group.MapPost("/{id:guid}/send", async (
                Guid id,
                [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
                ClaimsPrincipal principal,
                IEmailService service,
                CancellationToken ct) =>
            {
                if (!IsValidKey(idempotencyKey))
                {
                    return InvalidKey();
                }

                try
                {
                    var result = await service.SendDraftAsync(UserId(principal), id, idempotencyKey!, ct);
                    return Queued(result);
                }
                catch (ValidationException e) when (e.Message == StatusCodes.Status404NotFound.ToString())
                {
                    return Results.NotFound();
                }
            })
            .RequireRateLimiting("sendEmail");

        group.MapDelete("/{id:guid}", async (
                Guid id,
                [FromQuery] string? box,
                ClaimsPrincipal principal,
                IEmailService service,
                CancellationToken ct) =>
            {
                if (!TryParseBox(box, out var emailBox))
                {
                    return Invalid("box", "Use inbox, sent or drafts.");
                }

                try
                {
                    await service.DeleteEmailAsync(UserId(principal), id, emailBox, ct);
                    return Results.NoContent();
                }
                catch (ValidationException e) when (e.Message == StatusCodes.Status404NotFound.ToString())
                {
                    return Results.NotFound();
                }
            });

        group.MapGet("/stream", (
                ClaimsPrincipal principal,
                IEmailService service,
                HttpResponse response,
                CancellationToken ct) =>
            {
                // ST3: the service closes the stream when the token expires.
                var expiresAt = DateTimeOffset.FromUnixTimeSeconds(long.Parse(principal.FindFirstValue("exp")!));

                // Tells reverse proxies not to hold events back.
                response.Headers["X-Accel-Buffering"] = "no";

                return TypedResults.ServerSentEvents(service.EmailStreamAsync(UserId(principal), expiresAt, ct));
            })
            .RequireRateLimiting("emailStream");
    }

    private static Guid UserId(ClaimsPrincipal principal) =>
        Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    private static bool IsValidKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.Length <= MaxIdempotencyKeyLength;

    private static IResult InvalidKey() =>
        Invalid("Idempotency-Key", "The header is required, up to 100 characters.");

    private static IResult Queued(EmailSendDataType result) =>
        result.Status == EmailSendStatusEnum.KeyConflict
            ? Results.UnprocessableEntity()
            : Results.Accepted(value: new { id = result.Id });

    private static bool TryParseBox(string? value, out EmailBoxEnum box)
    {
        EmailBoxEnum? parsed = value switch
        {
            "inbox" => EmailBoxEnum.Inbox,
            "sent" => EmailBoxEnum.Sent,
            "drafts" => EmailBoxEnum.Draft,
            _ => null,
        };
        box = parsed.GetValueOrDefault();
        return parsed is not null;
    }

    private static string EncodeCursor(EmailCursorDataType cursor) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"{cursor.Date.Ticks}:{cursor.Id}"));

    private static bool TryDecodeCursor(string value, out EmailCursorDataType? cursor)
    {
        cursor = null;
        if (!Base64Url.IsValid(value))
        {
            return false;
        }

        var parts = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(value)).Split(':');
        if (parts.Length != 2
            || !long.TryParse(parts[0], out var ticks)
            || ticks < 0 || ticks > DateTime.MaxValue.Ticks
            || !Guid.TryParse(parts[1], out var id))
        {
            return false;
        }

        // Npgsql only accepts UTC for timestamptz.
        cursor = new EmailCursorDataType(new DateTime(ticks, DateTimeKind.Utc), id);
        return true;
    }

    // A token stays valid after its account is deleted, so every route checks that the user still exists.
    private static async ValueTask<object?> RequireExistingUser(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var userId = UserId(http.User);
        var db = http.RequestServices.GetRequiredService<AppDbContext>();

        return await db.Users.AnyAsync(u => u.Id == userId, http.RequestAborted)
            ? await next(context)
            : Results.Unauthorized();
    }
}
