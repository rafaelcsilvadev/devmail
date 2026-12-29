using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DevMail.Auth.JWT;
using DevMail.Data;
using DevMail.Tests.Email;
using DevMail.Users.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using MongoDB.Driver;

namespace DevMail.Tests.Auth;

// Expectations come from api/.plans/auth.md. Routes are the implemented ones.
public sealed class AuthEndpointsTests(PostgresFixture postgres, MongoFixture mongo)
    : IClassFixture<PostgresFixture>, IClassFixture<MongoFixture>, IAsyncLifetime
{
    private const string SignUpRoute = "/api/auth/signUp";
    private const string SignInRoute = "/api/auth/signIn";
    private const string ChangePasswordRoute = "/api/auth/changePassword";
    private const string DeleteRoute = "/api/auth/delete";
    private const string NewPassword = "brand-new-password";
    private const string Email = "user@devmail.test";
    private const string Password = "correct-password";
    private const string Domain = "@devmail.test";
    private const string AllowedOrigin = "https://front.devmail.test";
    private const string InternalDetail = "internal-database-detail";

    public async Task InitializeAsync()
    {
        await using var db = postgres.CreateContext();
        await db.Users.ExecuteDeleteAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task SignUp_NewAccount_Returns201()
    {
        using var app = CreateApp();

        var response = await SignUp(app, Email);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData(Email)] // SU1
    [InlineData("  USER@DevMail.TEST ")] // SU4
    public async Task SignUp_RegisteredEmail_Returns409(string email)
    {
        using var app = CreateApp();
        await SignUp(app, Email);

        var response = await SignUp(app, email);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(1, await CountUsers());
    }

    [Fact]
    public async Task SignUp_LosesRaceForSameEmail_Returns409() // SU3
    {
        using var app = CreateApp(new AuthServiceSignUpTests.RivalInsert(postgres, Email));

        var response = await SignUp(app, Email);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"email":null,"password":null,"name":null}""")]
    [InlineData("""{"email":123,"password":"correct-password","name":"Ann"}""")]
    [InlineData("""{"email":"user@","password":"correct-password","name":"Ann"}""")]
    [InlineData("""{"email":"user@devmail.test","password":"short","name":"Ann"}""")]
    [InlineData("""{"email":"user@devmail.test","password":"        ","name":"Ann"}""")]
    [InlineData("""{"email":"user@devmail.test","password":"correct-password","name":"   "}""")]
    // PostgreSQL text cannot hold NUL, so it must be stopped before the database.
    [InlineData("""{"email":"us\u0000er@devmail.test","password":"correct-password","name":"Ann"}""")]
    [InlineData("""{"email":"user@devmail.test","password":"correct-password","name":"A\u0000nn"}""")]
    public async Task SignUp_InvalidBody_Returns400AndStoresNothing(string body)
    {
        using var app = CreateApp();

        var response = await PostRaw(app, SignUpRoute, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await CountUsers());
    }

    [Theory] // SU5
    [InlineData(51, 8, 3)]
    [InlineData(20, 51, 3)]
    [InlineData(20, 8, 51)]
    public async Task SignUp_FieldAboveLimit_Returns400(int emailLength, int passwordLength, int nameLength)
    {
        using var app = CreateApp();

        var response = await SignUp(app, EmailOfLength(emailLength), new string('p', passwordLength), new string('n', nameLength));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await CountUsers());
    }

    [Fact]
    public async Task SignUpThenSignIn_PasswordAtLimit_Succeeds() // SU5, SI6
    {
        using var app = CreateApp();
        var password = new string('p', 50);

        var signUp = await SignUp(app, Email, password);
        var signIn = await SignIn(app, Email, password);

        Assert.Equal(HttpStatusCode.Created, signUp.StatusCode);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
    }

    [Fact]
    public async Task SignUp_DatabaseFails_Returns500WithoutInternalDetail()
    {
        using var app = CreateApp(new FailingDatabase());

        var response = await SignUp(app, Email);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain(InternalDetail, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SignIn_ValidCredentials_ReturnsUsableTokenWithoutHash()
    {
        using var app = CreateApp();
        await SignUp(app, Email);

        var response = await SignIn(app, "  USER@DevMail.TEST ", Password); // SU4

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var token = JsonDocument.Parse(body).RootElement.GetProperty("accessToken").GetString();
        var validation = await new JsonWebTokenHandler().ValidateTokenAsync(
            token, app.Services.GetRequiredService<JwtOptions>().ValidationParameters());
        Assert.True(validation.IsValid, validation.Exception?.Message);

        await using var db = postgres.CreateContext();
        var user = await db.Users.SingleAsync();
        Assert.Equal(user.Id.ToString(), validation.Claims[JwtRegisteredClaimNames.Sub]);
        Assert.DoesNotContain(user.Password, body);
    }

    [Fact]
    public async Task SignIn_UnknownEmailAndWrongPassword_AreIndistinguishable() // SI1
    {
        using var app = CreateApp();
        await SignUp(app, Email);

        var wrongPassword = await SignIn(app, Email, "wrong-password");
        var unknownEmail = await SignIn(app, "nobody@devmail.test", Password);

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownEmail.StatusCode);
        Assert.Equal(await wrongPassword.Content.ReadAsStringAsync(), await unknownEmail.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"email":null,"password":null}""")]
    [InlineData("""{"email":"user@devmail.test","password":123}""")]
    [InlineData("""{"email":"us\u0000er@devmail.test","password":"correct-password"}""")]
    public async Task SignIn_InvalidBody_Returns400(string body)
    {
        using var app = CreateApp();

        var response = await PostRaw(app, SignInRoute, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SignIn_PasswordAboveLimit_Returns400() // SI6
    {
        using var app = CreateApp();

        var response = await SignIn(app, Email, new string('p', 51));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SignIn_DatabaseFails_Returns500WithoutInternalDetail()
    {
        using var app = CreateApp(new FailingDatabase());

        var response = await SignIn(app, Email, Password);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain(InternalDetail, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ChangePassword_CorrectCurrentPassword_Returns200AndReplacesPassword()
    {
        using var app = CreateApp();
        var token = await Register(app, Email);

        var response = await ChangePassword(app, token, Email, Password);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignIn(app, Email, NewPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn(app, Email, Password)).StatusCode);
    }

    [Fact]
    public async Task ChangePassword_WrongCurrentPassword_Returns401AndKeepsPassword()
    {
        using var app = CreateApp();
        var token = await Register(app, Email);

        var response = await ChangePassword(app, token, Email, "wrong-password");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignIn(app, Email, Password)).StatusCode);
    }

    [Fact]
    public async Task ChangePassword_WithoutToken_Returns401AndKeepsPassword()
    {
        using var app = CreateApp();
        await Register(app, Email);

        var response = await ChangePassword(app, token: null, Email, Password);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignIn(app, Email, Password)).StatusCode);
    }

    [Fact]
    public async Task ChangePassword_DeletedAccount_Returns401AndCreatesNothing()
    {
        using var app = CreateApp();
        var token = await Register(app, Email);
        await using (var db = postgres.CreateContext())
        {
            await db.Users.ExecuteDeleteAsync();
        }

        var response = await ChangePassword(app, token, Email, Password);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, await CountUsers());
    }

    // The account to change comes from the token, never from the body.
    [Fact]
    public async Task ChangePassword_AnotherAccountEmailInBody_Returns401AndKeepsThatPassword()
    {
        const string victim = "victim@devmail.test";
        const string victimPassword = "victim-password";
        using var app = CreateApp();
        await SignUp(app, victim, victimPassword);
        var token = await Register(app, Email);

        var response = await ChangePassword(app, token, victim, victimPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignIn(app, victim, victimPassword)).StatusCode);
    }

    [Fact]
    public async Task ChangePassword_SixthAttempt_Returns429OnlyForThatUser()
    {
        const string other = "other@devmail.test";
        using var app = CreateApp();
        var token = await Register(app, Email);
        var otherToken = await Register(app, other);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var allowed = await ChangePassword(app, token, Email, "wrong-password");
            Assert.Equal(HttpStatusCode.Unauthorized, allowed.StatusCode);
        }

        var blocked = await ChangePassword(app, token, Email, Password);
        var unaffected = await ChangePassword(app, otherToken, other, Password);

        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unaffected.StatusCode);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"email":"user@devmail.test","password":"correct-password","newPassword":"short"}""")]
    [InlineData("""{"email":"user@devmail.test","password":"short","newPassword":"brand-new-password"}""")]
    public async Task ChangePassword_InvalidBody_Returns400(string body)
    {
        using var app = CreateApp();
        var token = await Register(app, Email);

        var response = await Client(app, token).PostAsync(
            ChangePasswordRoute, new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Delete_WithToken_Returns200AndDeletesOnlyThatAccount()
    {
        const string other = "other@devmail.test";
        using var app = CreateApp();
        await SignUp(app, other);
        var token = await Register(app, Email);

        var response = await Delete(app, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, await CountUsers());
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn(app, Email, Password)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignIn(app, other, Password)).StatusCode);
    }

    [Fact]
    public async Task Delete_WithoutToken_Returns401AndKeepsAccount()
    {
        using var app = CreateApp();
        await Register(app, Email);

        var response = await Delete(app, token: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(1, await CountUsers());
    }

    // Same answer as changePassword for a token whose account is gone.
    [Fact]
    public async Task Delete_AlreadyDeletedAccount_Returns401()
    {
        using var app = CreateApp();
        var token = await Register(app, Email);
        await Delete(app, token);

        var response = await Delete(app, token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Delete_WrongPassword_Returns401AndKeepsAccount() // DA4
    {
        using var app = CreateApp();
        var token = await Register(app, Email);

        var response = await Delete(app, token, "wrong-password");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(1, await CountUsers());
    }

    [Fact]
    public async Task SignIn_EleventhAttempt_Returns429() // SI7
    {
        using var app = CreateApp();
        await SignUp(app, Email);

        for (var attempt = 0; attempt < 10; attempt++)
        {
            var allowed = await SignIn(app, Email, "wrong-password");
            Assert.Equal(HttpStatusCode.Unauthorized, allowed.StatusCode);
        }

        var blocked = await SignIn(app, Email, Password);

        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
    }

    [Fact]
    public async Task SignUp_SixthAttempt_Returns429AndStoresNothing() // SU7
    {
        using var app = CreateApp();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var allowed = await SignUp(app, $"user{attempt}{Domain}");
            Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        }

        var blocked = await SignUp(app, Email);

        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal(5, await CountUsers());
    }

    [Fact]
    public async Task Delete_SixthAttempt_Returns429OnlyForThatUser() // DA4
    {
        const string other = "other@devmail.test";
        using var app = CreateApp();
        var token = await Register(app, Email);
        var otherToken = await Register(app, other);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var allowed = await Delete(app, token, "wrong-password");
            Assert.Equal(HttpStatusCode.Unauthorized, allowed.StatusCode);
        }

        var blocked = await Delete(app, token);
        var unaffected = await Delete(app, otherToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unaffected.StatusCode);
        Assert.Equal(1, await CountUsers());
    }

    // HSTS skips localhost, so these requests use a public host name. X5
    [Theory]
    [InlineData("Production", true)]
    [InlineData("Development", false)]
    public async Task Response_OverHttps_SendsHstsOnlyOutsideDevelopment(string environment, bool expected)
    {
        using var app = CreateApp().WithWebHostBuilder(builder => builder.UseEnvironment(environment));
        var client = app.CreateClient(
            new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://api.devmail.test") });

        var response = await client.PostAsJsonAsync(SignInRoute, new { });

        Assert.Equal(expected, response.Headers.Contains("Strict-Transport-Security"));
    }

    [Fact]
    public async Task Preflight_AllowedOrigin_AllowsTheRequest()
    {
        using var app = CreateApp();

        var response = await Preflight(app, AllowedOrigin);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(AllowedOrigin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
    }

    [Fact]
    public async Task Preflight_UnknownOrigin_IsNotAllowed()
    {
        using var app = CreateApp();

        var response = await Preflight(app, "https://evil.test");

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    private static Task<HttpResponseMessage> Delete(
        WebApplicationFactory<Program> app, string? token, string password = Password) =>
        Client(app, token).SendAsync(new HttpRequestMessage(HttpMethod.Delete, DeleteRoute)
        {
            Content = JsonContent.Create(new { password }),
        });

    private static Task<HttpResponseMessage> Preflight(WebApplicationFactory<Program> app, string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, DeleteRoute);
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "DELETE");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");
        return Client(app).SendAsync(request);
    }

    private WebApplicationFactory<Program> CreateApp(params IInterceptor[] interceptors) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Jwt:Key", new string('k', 32));
            // Only has to be present: the database is replaced below, and Production has no default.
            builder.UseSetting("ConnectionStrings:Mongo", "mongodb://localhost/devmail");
            builder.UseSetting("Cors:AllowedOrigins:0", AllowedOrigin);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<AppDbContext>();
                services.AddScoped(_ => postgres.CreateContext(interceptors));
                services.RemoveAll<IMongoDatabase>();
                var database = mongo.NewDatabase();
                services.AddSingleton(_ => database);
            });
        });

    private static HttpClient Client(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static Task<HttpResponseMessage> SignUp(
        WebApplicationFactory<Program> app, string email, string password = Password, string name = "Ann") =>
        Client(app).PostAsJsonAsync(SignUpRoute, new { email, password, name });

    private static Task<HttpResponseMessage> SignIn(WebApplicationFactory<Program> app, string email, string password) =>
        Client(app).PostAsJsonAsync(SignInRoute, new { email, password });

    private static HttpClient Client(WebApplicationFactory<Program> app, string? token)
    {
        var client = Client(app);
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    // Signs up and signs in, returning the access token.
    private static async Task<string> Register(WebApplicationFactory<Program> app, string email)
    {
        await SignUp(app, email);
        var response = await SignIn(app, email, Password);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("accessToken").GetString()!;
    }

    private static Task<HttpResponseMessage> ChangePassword(
        WebApplicationFactory<Program> app, string? token, string email, string password) =>
        Client(app, token).PostAsJsonAsync(ChangePasswordRoute, new { email, password, newPassword = NewPassword });

    private static Task<HttpResponseMessage> PostRaw(WebApplicationFactory<Program> app, string route, string body) =>
        Client(app).PostAsync(route, new StringContent(body, Encoding.UTF8, "application/json"));

    private static string EmailOfLength(int length) => new string('a', length - Domain.Length) + Domain;

    private async Task<int> CountUsers()
    {
        await using var db = postgres.CreateContext();
        return await db.Users.CountAsync();
    }

    private sealed class FailingDatabase : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(InternalDetail);
    }
}
