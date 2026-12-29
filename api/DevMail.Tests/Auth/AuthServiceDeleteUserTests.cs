using DevMail.Auth;
using DevMail.Users.Entities;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Auth;

public sealed class AuthServiceDeleteUserTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Email = "user@devmail.test";
    private const string OtherEmail = "other@devmail.test";
    private const string Password = "correct-password";
    private Guid _userId;

    public async Task InitializeAsync()
    {
        await using var db = postgres.CreateContext();
        await db.Users.ExecuteDeleteAsync();

        var user = new UsersEntity { Email = Email, Name = "Seed", Password = "" };
        user.Password = new PasswordHasher<UsersEntity>().HashPassword(user, Password);
        db.Add(user);
        db.Add(new UsersEntity { Email = OtherEmail, Name = "Other", Password = "hash" });
        await db.SaveChangesAsync();
        _userId = user.Id;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task DeleteUser_KnownId_DeletesOnlyThatAccount()
    {
        Assert.True(await DeleteUser(_userId));

        Assert.Equal([OtherEmail], await Emails());
    }

    [Fact]
    public async Task DeleteUser_UnknownId_ReturnsFalseAndKeepsAccounts()
    {
        Assert.False(await DeleteUser(Guid.NewGuid()));

        Assert.Equal([OtherEmail, Email], await Emails());
    }

    [Fact]
    public async Task DeleteUser_SecondCall_ReturnsFalse()
    {
        await DeleteUser(_userId);

        Assert.False(await DeleteUser(_userId));
    }

    [Fact]
    public async Task DeleteUser_WrongPassword_ThrowsAndKeepsAccounts() // DA4
    {
        await Assert.ThrowsAsync<ValidationException>(() => DeleteUser(_userId, "wrong-password"));

        Assert.Equal([OtherEmail, Email], await Emails());
    }

    private async Task<bool> DeleteUser(Guid id, string password = Password)
    {
        await using var db = postgres.CreateContext();
        return await new AuthService(db).DeleteUserAsync(id, password, default);
    }

    private async Task<List<string>> Emails()
    {
        await using var db = postgres.CreateContext();
        return await db.Users.Select(u => u.Email).OrderBy(e => e).ToListAsync();
    }
}
