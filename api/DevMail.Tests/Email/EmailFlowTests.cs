using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DevMail.Data;
using DevMail.Tests.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using StackExchange.Redis;

namespace DevMail.Tests.Email;

// End to end: HTTP -> MongoDB queue -> worker -> PostgreSQL -> Redis -> SSE.
// Nothing is seeded in the database; every state is produced through the API.
public sealed partial class EmailFlowTests(PostgresFixture postgres, MongoFixture mongo, RedisFixture redis)
    : IClassFixture<PostgresFixture>, IClassFixture<MongoFixture>, IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string Route = "/api/emails";
    private const string Me = "me@devmail.test";
    private const string Ana = "ana@devmail.test";
    private const string Password = "correct-password";
    private const string NewPassword = "brand-new-password";

    private readonly IMongoDatabase _database = mongo.NewDatabase();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));

    public async Task InitializeAsync()
    {
        await using var db = postgres.CreateContext();
        await db.Emails.ExecuteDeleteAsync();
        await db.Users.ExecuteDeleteAsync();
    }

    public Task DisposeAsync()
    {
        _timeout.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task SendReadAndDelete_EachUserOwnsTheirView()
    {
        using var app = CreateApp();
        var me = await Register(app, Me);
        var ana = await Register(app, Ana);
        using var anaStream = await EventStream.Open(ana, _timeout.Token);

        var id = await Send(me, "key", [Ana]);
        var notice = await anaStream.Next(_timeout.Token);

        Assert.Equal(("newEmail", id), notice);
        var received = Assert.Single(await Box(ana, "inbox"));
        Assert.Equal(id, received.GetProperty("id").GetGuid());
        Assert.Equal(Me, received.GetProperty("senderEmail").GetString());
        Assert.False(received.GetProperty("isRead").GetBoolean());
        Assert.Empty(await Box(me, "inbox"));

        var detail = await ana.GetFromJsonAsync<JsonElement>($"{Route}/{id}", _timeout.Token);

        Assert.Equal("Body", detail.GetProperty("body").GetString());
        Assert.True(Assert.Single(await Box(ana, "inbox")).GetProperty("isRead").GetBoolean());

        var deleted = await ana.DeleteAsync($"{Route}/{id}?box=inbox", _timeout.Token);

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty(await Box(ana, "inbox"));
        Assert.Equal(HttpStatusCode.NotFound, (await ana.GetAsync($"{Route}/{id}", _timeout.Token)).StatusCode);
        Assert.Equal(id, Assert.Single(await Box(me, "sent")).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task UnknownRecipient_ReturnsADraftThatCanBeFixedAndSent()
    {
        using var app = CreateApp();
        var me = await Register(app, Me);
        var ana = await Register(app, Ana);
        using var meStream = await EventStream.Open(me, _timeout.Token);
        using var anaStream = await EventStream.Open(ana, _timeout.Token);

        var id = await Send(me, "key", [Ana, "nobody@devmail.test"]);

        Assert.Equal(("draftReturned", id), await meStream.Next(_timeout.Token));
        Assert.Equal(id, Assert.Single(await Box(me, "drafts")).GetProperty("id").GetGuid());
        Assert.Empty(await Box(me, "sent"));
        Assert.Empty(await Box(ana, "inbox"));

        var edited = await me.PutAsJsonAsync($"{Route}/{id}",
            new { to = new[] { Ana }, subject = "Fixed", body = "Body" }, _timeout.Token);
        var queued = await Post(me, $"{Route}/{id}/send", "send-draft", content: null);

        Assert.Equal(HttpStatusCode.NoContent, edited.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        Assert.Equal(("newEmail", id), await anaStream.Next(_timeout.Token));
        Assert.Equal("Fixed", Assert.Single(await Box(ana, "inbox")).GetProperty("subject").GetString());
        Assert.Equal(id, Assert.Single(await Box(me, "sent")).GetProperty("id").GetGuid());
        Assert.Empty(await Box(me, "drafts"));
    }

    [Fact]
    public async Task RetriedSend_IsDeliveredOnce() // EM6
    {
        using var app = CreateApp();
        var me = await Register(app, Me);
        var ana = await Register(app, Ana);
        using var anaStream = await EventStream.Open(ana, _timeout.Token);

        var first = await Send(me, "key", [Ana]);
        var repeated = await Send(me, "key", [Ana]);
        // A later email proves the queue moved past the retried one.
        var marker = await Send(me, "marker", [Ana]);

        Assert.Equal(first, repeated);
        Assert.Equal(("newEmail", first), await anaStream.Next(_timeout.Token));
        Assert.Equal(("newEmail", marker), await anaStream.Next(_timeout.Token));
        Assert.Equal(2, (await Box(ana, "inbox")).Length);
    }

    [Fact]
    public async Task SenderDeletesTheAccount_RecipientKeepsTheEmail() // CC5
    {
        using var app = CreateApp();
        var me = await Register(app, Me);
        var ana = await Register(app, Ana);
        using var anaStream = await EventStream.Open(ana, _timeout.Token);
        var id = await Send(me, "key", [Ana]);
        await anaStream.Next(_timeout.Token);

        var deleted = await DeleteAccount(me, Password);

        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await me.GetAsync($"{Route}?box=sent", _timeout.Token)).StatusCode);
        var detail = await ana.GetFromJsonAsync<JsonElement>($"{Route}/{id}", _timeout.Token);
        Assert.Equal(Me, detail.GetProperty("senderEmail").GetString());
    }

    [Fact]
    public async Task Account_SignUpChangePasswordAndDelete()
    {
        using var app = CreateApp();
        var me = await Register(app, Me);

        var changed = await me.PostAsJsonAsync("/api/auth/changePassword",
            new { password = Password, newPassword = NewPassword }, _timeout.Token);
        var withOld = await SignIn(Client(app), Me, Password);
        var withNew = await SignIn(Client(app), Me, NewPassword);
        var deleted = await DeleteAccount(me, NewPassword);
        var afterDelete = await SignIn(Client(app), Me, NewPassword);

        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, withOld.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withNew.StatusCode);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, afterDelete.StatusCode);
    }

    private WebApplicationFactory<Program> CreateApp(Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Jwt:Key", new string('k', 32));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<AppDbContext>();
                services.AddScoped(_ => postgres.CreateContext());
                services.RemoveAll<IMongoDatabase>();
                services.AddSingleton(_ => _database);
                services.RemoveAll<IConnectionMultiplexer>();
                // Registered as an instance so disposing one app does not close the fixture connection.
                services.AddSingleton(redis.Redis);
            });
            // Runs last, so a test can override any of the services above.
            configure?.Invoke(builder);
        });

    private static HttpClient Client(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private Task<HttpResponseMessage> SignIn(HttpClient client, string email, string password) =>
        client.PostAsJsonAsync("/api/auth/signIn", new { email, password }, _timeout.Token);

    private Task<HttpClient> Register(WebApplicationFactory<Program> app, string email) =>
        Register(Client(app), email);

    // Signs the user up and in, and returns the client authenticated as that user.
    private async Task<HttpClient> Register(HttpClient client, string email)
    {
        var signUp = await client.PostAsJsonAsync("/api/auth/signUp",
            new { email, password = Password, name = "Name" }, _timeout.Token);
        Assert.Equal(HttpStatusCode.Created, signUp.StatusCode);

        var signIn = await SignIn(client, email, Password);
        var token = (await signIn.Content.ReadFromJsonAsync<JsonElement>(_timeout.Token))
            .GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private Task<HttpResponseMessage> DeleteAccount(HttpClient client, string password) =>
        client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/auth/delete")
        {
            Content = JsonContent.Create(new { password }),
        }, _timeout.Token);

    private async Task<Guid> Send(HttpClient client, string key, string[] to)
    {
        var response = await Post(client, Route, key,
            JsonContent.Create(new { to, subject = "Subject", body = "Body" }));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(_timeout.Token)).GetProperty("id").GetGuid();
    }

    private Task<HttpResponseMessage> Post(HttpClient client, string route, string key, HttpContent? content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = content };
        request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request, _timeout.Token);
    }

    private async Task<JsonElement[]> Box(HttpClient client, string box)
    {
        var page = await client.GetFromJsonAsync<JsonElement>($"{Route}?box={box}", _timeout.Token);
        return page.GetProperty("items").EnumerateArray().ToArray();
    }

    private sealed class EventStream(HttpResponseMessage response, StreamReader reader) : IDisposable
    {
        // Returns after the first ping, which the server sends once it is subscribed.
        public static async Task<EventStream> Open(HttpClient client, CancellationToken ct)
        {
            var response = await client.GetAsync($"{Route}/stream", HttpCompletionOption.ResponseHeadersRead, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
            Assert.Equal("event: ping", await reader.ReadLineAsync(ct));
            return new EventStream(response, reader);
        }

        // Next notice, skipping keep-alive pings.
        public async Task<(string Type, Guid EmailId)> Next(CancellationToken ct)
        {
            var type = string.Empty;
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("event: "))
                {
                    type = line["event: ".Length..];
                }
                else if (line.StartsWith("data: ") && type is not ("" or "ping"))
                {
                    var data = JsonSerializer.Deserialize<JsonElement>(line["data: ".Length..]);
                    return (type, data.GetProperty("emailId").GetGuid());
                }
            }

            throw new InvalidOperationException("The event stream closed.");
        }

        public void Dispose()
        {
            reader.Dispose();
            response.Dispose();
        }
    }
}
