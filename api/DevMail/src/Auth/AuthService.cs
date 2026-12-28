using DevMail.Data;
using DevMail.Share.Utils;
using DevMail.Users.Entities;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DevMail.Auth;

public interface IAuthServices
{
    Task<UsersEntity> SignInAsync(string email, string password, CancellationToken ct);
    Task<UsersEntity> SignUpAsync(string email, string password, string name, CancellationToken ct);
    Task<UsersEntity> ChangePasswordAsync(Guid id, string newPassword, string currentPassword, CancellationToken ct);
    Task<bool> DeleteUserAsync(Guid id, string password, CancellationToken ct);
}

public class AuthService(AppDbContext db) : IAuthServices
{
    public async Task<UsersEntity> SignInAsync(string email, string password, CancellationToken ct)
    {
        var hasher = new PasswordHasher<UsersEntity>();

        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email.EmailNormalize(), ct);

        if (user is null)
        {
            throw new ValidationException(StatusCodes.Status401Unauthorized.ToString());
        }

        var checkPassword = hasher.VerifyHashedPassword(user, user.Password, password);

        if (checkPassword == PasswordVerificationResult.Failed)
        {
            throw new ValidationException(StatusCodes.Status401Unauthorized.ToString());
        }

        return user;
    }

    public async Task<UsersEntity> SignUpAsync(string email, string password, string name, CancellationToken ct)
    {
        var checkUser = await db.Users.FirstOrDefaultAsync(u => u.Email == email.EmailNormalize(), ct);

        if (checkUser != null)
        {
            throw new ValidationException(StatusCodes.Status409Conflict.ToString());
        }

        var user = new UsersEntity
        {
            Email = email.EmailNormalize(),
            Name = name,
        };

        var hasher = new PasswordHasher<UsersEntity>();
        var passwordHash = hasher.HashPassword(user, password);

        user.Password = passwordHash;
        db.Add(user);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
                                          {
                                              SqlState: PostgresErrorCodes.UniqueViolation
                                          })
        {
            throw new ValidationException(StatusCodes.Status409Conflict.ToString());
        }

        return user;
    }

    public async Task<UsersEntity> ChangePasswordAsync(Guid id, string newPassword, string currentPassword,
        CancellationToken ct)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);

        if (user == null)
        {
            throw new ValidationException(StatusCodes.Status401Unauthorized.ToString());
        }

        var hasher = new PasswordHasher<UsersEntity>();
        var checkPassword = hasher.VerifyHashedPassword(user, user.Password, currentPassword);

        if (checkPassword == PasswordVerificationResult.Failed)
        {
            throw new ValidationException(StatusCodes.Status401Unauthorized.ToString());
        }

        user.Password = hasher.HashPassword(user, newPassword);
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return user;
    }

    public async Task<bool> DeleteUserAsync(Guid id, string password, CancellationToken ct)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (user == null)
        {
            return false;
        }

        var hasher = new PasswordHasher<UsersEntity>();
        var checkPassword = hasher.VerifyHashedPassword(user, user.Password, password);
        if (checkPassword == PasswordVerificationResult.Failed)
        {
            throw new ValidationException(StatusCodes.Status401Unauthorized.ToString());
        }

        var deleted = await db.Users.Where(u => u.Id == id).ExecuteDeleteAsync(ct);
        return deleted > 0;
    }
}