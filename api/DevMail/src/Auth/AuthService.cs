using DevMail.Data;
using DevMail.Share.Enums;
using DevMail.Users.Entities;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Auth;
public interface IAuthServices
{
     Task<UsersEntity> SignIn(string email, string password, CancellationToken ct);
     Task<UsersEntity> SignUp(string email, string password, string name, CancellationToken ct);
     Task<UsersEntity> ForgotPassword(string email, string password, CancellationToken ct);
     Task<bool> DeleteUser(string email, CancellationToken ct);
}
public class AuthService(AppDbContext db) : IAuthServices 
{
    private string NormalizeEmail(string email)
    {
        return email.Trim().ToLowerInvariant();
    }
    public async Task<UsersEntity> SignIn(string email, string newPassword, CancellationToken ct)
    {
        var hasher = new PasswordHasher<UsersEntity>();
        
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == NormalizeEmail(email), ct);

        if (user is null)
        {
            throw new ValidationException(ErrosStatus.Unauthorized.ToMessage());
        }

        var checkPassword = hasher.VerifyHashedPassword(user, user.Password, newPassword);

        if (checkPassword == PasswordVerificationResult.Failed)
        {
            throw new ValidationException(ErrosStatus.Unauthorized.ToMessage());
        }

        return user;
    }

    public async Task<UsersEntity> SignUp(string email, string password, string name, CancellationToken ct)
    {
        var checkUser = await db.Users.FirstOrDefaultAsync(u => u.Email == NormalizeEmail(email), ct);

        if (checkUser != null)
        {
            throw new ValidationException(ErrosStatus.Conflict.ToMessage());
        }

        var user = new UsersEntity
        {
            Email = NormalizeEmail(email),
            Name = name,
        };

        var hasher = new PasswordHasher<UsersEntity>();
        var passwordHash = hasher.HashPassword(user, password);

        user.Password = passwordHash;
        db.Add(user);
        await db.SaveChangesAsync(ct);
        return user;

    }

    public async Task<UsersEntity> ForgotPassword(string email, string password, CancellationToken ct)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == NormalizeEmail(email), ct);

        if (user == null)
        {
            throw new ValidationException(ErrosStatus.Unauthorized.ToMessage());
        }

        var hasher = new PasswordHasher<UsersEntity>();

        user.Password = hasher.HashPassword(user, password);
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return user;

    }

    public async Task<bool> DeleteUser(string email, CancellationToken ct)
    {
        var deleted = await db.Users.Where(u => u.Email == NormalizeEmail(email)).ExecuteDeleteAsync(ct);
        return deleted > 0;
    }
}