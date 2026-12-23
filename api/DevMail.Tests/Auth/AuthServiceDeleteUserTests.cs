using DevMail.Auth;
using DevMail.Users.Entities;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Auth;

public sealed class AuthServiceDeleteUserTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Email = "user@devmail.test";
    private const string OtherEmail = "other@devmail.test";

    public async Task InitializeAsync()
    {
        await using var db = postgres.CreateContext();
        await db.Users.ExecuteDeleteAsync();

        db.Add(new UsersEntity { Email = Email, Name = "Seed", Password = "hash" });
        db.Add(new UsersEntity { Email = OtherEmail, Name = "Other", Password = "hash" });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Email)]
    [InlineData(" User@DevMail.TEST ")] // SU4
    public async Task DeleteUser_KnownEmail_DeletesOnlyThatAccount(string email)
    {
        Assert.True(await DeleteUser(email));

        Assert.Equal([OtherEmail], await Emails());
    }

    [Theory]
    [InlineData("nobody@devmail.test")]
    [InlineData("")]
    [InlineData("%@devmail.test")]
    public async Task DeleteUser_UnknownEmail_ReturnsFalseAndKeepsAccounts(string email)
    {
        Assert.False(await DeleteUser(email));

        Assert.Equal([OtherEmail, Email], await Emails());
    }

    [Fact]
    public async Task DeleteUser_SecondCall_ReturnsFalse()
    {
        await DeleteUser(Email);

        Assert.False(await DeleteUser(Email));
    }

    private async Task<bool> DeleteUser(string email)
    {
        await using var db = postgres.CreateContext();
        return await new AuthService(db).DeleteUser(email, default);
    }

    private async Task<List<string>> Emails()
    {
        await using var db = postgres.CreateContext();
        return await db.Users.Select(u => u.Email).OrderBy(e => e).ToListAsync();
    }
}
