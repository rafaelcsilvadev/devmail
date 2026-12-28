using System.Security.Claims;
using DevMail.Auth.DTOs;
using DevMail.Auth.JWT;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;

namespace DevMail.Auth;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth");

        group.MapPost("/signIn", async (
                [FromBody] SignInDTO request,
                IValidator<SignInDTO> validator,
                IAuthServices service,
                ITokenService tokens,
                ILogger<Program> logger,
                CancellationToken ct) =>
            {
                var result = await validator.ValidateAsync(request, ct);
                if (!result.IsValid)
                {
                    return Results.ValidationProblem(result.ToDictionary());
                }

                try
                {
                    var user = await service.SignInAsync(request.Email, request.Password, ct);
                    return Results.Ok(
                        new
                        {
                            AccessToken = tokens.Create(user),
                            user = new
                            {
                                email = user.Email,
                                name = user.Name,
                            }
                        });
                }
                catch (ValidationException e) when (e.Message == StatusCodes.Status401Unauthorized.ToString())
                {
                    logger.LogWarning(e.Message);
                    return Results.Unauthorized();
                }
            })
            .RequireRateLimiting("signIn");

        group.MapPost("/signUp", async (
                [FromBody] SignUpDTO request,
                IValidator<SignUpDTO> validator,
                IAuthServices service,
                ILogger<Program> logger,
                CancellationToken ct) =>
            {
                var result = await validator.ValidateAsync(request, ct);
                if (!result.IsValid)
                {
                    return Results.ValidationProblem(result.ToDictionary());
                }

                try
                {
                    await service.SignUpAsync(request.Email, request.Password, request.Name, ct);
                    return Results.Created();
                }
                catch (ValidationException e) when (e.Message == StatusCodes.Status409Conflict.ToString())
                {
                    logger.LogWarning(e, e.Message);
                    return Results.Conflict();
                }
            })
            .RequireRateLimiting("signUp");

        group.MapPost("/changePassword", async (
                [FromBody] ChangePasswordDTO request,
                ClaimsPrincipal principal,
                IValidator<ChangePasswordDTO> validator,
                IAuthServices service,
                ILogger<Program> logger,
                CancellationToken ct) =>
            {
                var result = await validator.ValidateAsync(request, ct);
                if (!result.IsValid)
                {
                    return Results.ValidationProblem(result.ToDictionary());
                }

                var userId = Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);

                try
                {
                    await service.ChangePasswordAsync(userId, request.NewPassword, request.Password, ct);
                    return Results.Ok();
                }
                catch (ValidationException e) when (e.Message == StatusCodes.Status401Unauthorized.ToString())
                {
                    logger.LogWarning(e, e.Message);
                    return Results.Unauthorized();
                }
            })
            .RequireAuthorization()
            .RequireRateLimiting("changePassword");

        group.MapDelete("/delete", async (
                [FromBody] DeleteDTO request,
                ClaimsPrincipal principal,
                IValidator<DeleteDTO> validator,
                IAuthServices service,
                ILogger<Program> logger,
                CancellationToken ct) =>
            {
                var result = await validator.ValidateAsync(request, ct);
                if (!result.IsValid)
                {
                    return Results.ValidationProblem(result.ToDictionary());
                }

                var userId = Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);

                try
                {
                    var wasDeleted = await service.DeleteUserAsync(userId, request.Password, ct);
                    if (!wasDeleted)
                    {
                        logger.LogWarning(StatusCodes.Status401Unauthorized.ToString());
                        return Results.Unauthorized();
                    }

                    return Results.Ok();
                }
                catch (ValidationException e) when (e.Message == StatusCodes.Status401Unauthorized.ToString())
                {
                    logger.LogWarning(e, e.Message);
                    return Results.Unauthorized();
                }
            })
            .RequireAuthorization()
            .RequireRateLimiting("deleteUser");
    }
}