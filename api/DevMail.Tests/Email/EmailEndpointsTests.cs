using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DevMail.Data;
using DevMail.Email;
using DevMail.EmailJob;
using DevMail.Tests.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using StackExchange.Redis;

namespace DevMail.Tests.Email;

// Expectations come from api/.plans/email.md.
public sealed class EmailEndpointsTests(PostgresFixture postgres, MongoFixture mongo, RedisFixture redis)
    : IClassFixture<PostgresFixture>, IClassFixture<MongoFixture>, IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string Route = "/api/emails";
    private const string Me = "me@devmail.test";
    private const string Ana = "ana@devmail.test";
    private const string Password = "correct-password";

    private readonly IMongoDatabase _database = mongo.NewDatabase();

    public async Task InitializeAsync()
    {
        await using var db = postgres.CreateContext();
        await db.Emails.ExecuteDeleteAsync();
        await db.Users.ExecuteDeleteAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("POST", "")]
    [InlineData("GET", "?box=inbox")]
    [InlineData("GET", "/00000000-0000-0000-0000-000000000001")]
    [InlineData("PUT", "/00000000-0000-0000-0000-000000000001")]
    [InlineData("POST", "/00000000-0000-0000-0000-000000000001/send")]
    [InlineData("DELETE", "/00000000-0000-0000-0000-000000000001?box=inbox")]
    [InlineData("GET", "/stream")]
    public async Task AnyRoute_WithoutToken_Returns401(string method, string path)
    {
        using var app = CreateApp();

        var response = await Client(app).SendAsync(new HttpRequestMessage(new HttpMethod(method), Route + path)
        {
            Content = JsonContent.Create(Message()),
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("?box=inbox")]
    [InlineData("/00000000-0000-0000-0000-000000000001")]
    [InlineData("/stream")]
    public async Task AnyRoute_DeletedAccount_Returns401(string path)
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        await using (var db = postgres.CreateContext())
        {
            await db.Users.ExecuteDeleteAsync();
        }

        var response = await client.GetAsync(Route + path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Send_ValidEmail_Returns202AndQueuesTheJob()
    {
        using var app = CreateApp();
        var client = await SignedIn(app);

        var response = await Send(client, "key");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var job = Assert.Single(await Jobs());
        Assert.Equal(job.EmailId, await Id(response));
    }

    [Theory] // EM8
    [InlineData(null)]
    [InlineData(101)]
    public async Task Send_MissingOrLongKey_Returns400(int? length)
    {
        using var app = CreateApp();
        var client = await SignedIn(app);

        var response = await Send(client, length is null ? null : new string('k', length.Value));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await Jobs());
    }

    [Theory] // EM2
    [InlineData(0, 7, 4)]
    [InlineData(51, 7, 4)]
    [InlineData(1, 0, 4)]
    [InlineData(1, 201, 4)]
    [InlineData(1, 7, 0)]
    [InlineData(1, 7, 10001)]
    public async Task Send_OutOfLimits_Returns400(int recipients, int subjectLength, int bodyLength)
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        var to = Enumerable.Range(0, recipients).Select(i => $"user{i}@devmail.test").ToArray();

        var response = await Send(client, "key",
            new { to, subject = new string('s', subjectLength), body = new string('b', bodyLength) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await Jobs());
    }

    [Fact]
    public async Task Send_SenderInBody_IsIgnored() // EM1
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        var forged = Guid.NewGuid();

        var response = await Send(client, "key",
            new { to = new[] { Ana }, subject = "Subject", body = "Body", senderId = forged });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(await UserId(Me), Assert.Single(await Jobs()).SenderId);
    }

    [Fact]
    public async Task Send_SameKey_ReturnsTheSameIdOrRefusesAnotherBody() // EM6, EM7
    {
        using var app = CreateApp();
        var client = await SignedIn(app);

        var first = await Send(client, "key");
        var repeated = await Send(client, "key");
        var other = await Send(client, "key", Message(subject: "Other"));

        Assert.Equal(await Id(first), await Id(repeated));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, other.StatusCode);
        Assert.Single(await Jobs());
    }

    [Theory] // EM11
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_MongoUnavailable_Returns500WithoutDetails(bool draft)
    {
        // Nothing listens on port 1. Only the queue of the requests uses it: startup still needs MongoDB.
        var settings = MongoClientSettings.FromConnectionString("mongodb://127.0.0.1:1");
        settings.ServerSelectionTimeout = TimeSpan.FromSeconds(1);
        using var unreachable = new MongoClient(settings);
        using var app = CreateApp(new EmailQueue(unreachable.GetDatabase("devmail")));
        var client = await SignedIn(app);
        var id = await Save(EmailStatusEnum.Draft, sender: Me, recipient: Ana);

        var response = draft ? await SendDraft(client, id, "key") : await Send(client, "key");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Mongo", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("127.0.0.1", body);
        Assert.DoesNotContain(" at ", body);
    }

    [Fact]
    public async Task Send_SameKeyInParallel_QueuesOneJob() // EM6
    {
        using var app = CreateApp();
        var client = await SignedIn(app);

        var responses = await Task.WhenAll(Enumerable.Range(0, 15).Select(_ => Send(client, "key")));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        var job = Assert.Single(await Jobs());
        foreach (var response in responses)
        {
            Assert.Equal(job.EmailId, await Id(response));
        }
    }

    [Fact]
    public async Task Send_TwentyFirstInAMinute_Returns429OnBothSendRoutes() // EM9, DS3
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(HttpStatusCode.Accepted, (await Send(client, $"key{i}")).StatusCode);
        }

        var blocked = await Send(client, "key20");
        var blockedDraft = await SendDraft(client, Guid.NewGuid(), "key21");

        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, blockedDraft.StatusCode);
        Assert.Equal(20, (await Jobs()).Count);
    }

    [Fact]
    public async Task List_PagesWithTheReturnedCursor()
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        var older = await Save(EmailStatusEnum.Sent, sender: Ana, recipient: Me, minute: 1);
        var newer = await Save(EmailStatusEnum.Sent, sender: Ana, recipient: Me, minute: 2);

        var first = await Json(await client.GetAsync($"{Route}?box=inbox&limit=1"));
        var cursor = first.GetProperty("nextCursor").GetString();
        var second = await Json(await client.GetAsync($"{Route}?box=inbox&limit=1&cursor={cursor}"));

        Assert.Equal([newer], Ids(first));
        Assert.Equal([older], Ids(second));
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);
    }

    [Theory]
    [InlineData("inbox")]
    [InlineData("sent")]
    [InlineData("drafts")]
    public async Task List_EveryBox_Returns200(string box)
    {
        using var app = CreateApp();
        var client = await SignedIn(app);

        var response = await client.GetAsync($"{Route}?box={box}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory] // EL3
    [InlineData("")]
    [InlineData("?box=trash")]
    [InlineData("?box=1")]
    [InlineData("?box=inbox&limit=0")]
    [InlineData("?box=inbox&limit=51")]
    [InlineData("?box=inbox&limit=abc")]
    [InlineData("?box=inbox&cursor=not%20base64")]
    [InlineData("?box=inbox&cursor=Zm9yZ2Vk")]
    public async Task List_InvalidQuery_Returns400(string query)
    {
        using var app = CreateApp();
        var client = await SignedIn(app);

        var response = await client.GetAsync(Route + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Read_ReceivedEmail_Returns200WithStatusAsText()
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        var id = await Save(EmailStatusEnum.Sent, sender: Ana, recipient: Me);

        var response = await client.GetAsync($"{Route}/{id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("sent", body.GetProperty("status").GetString());
        Assert.Equal("Body", body.GetProperty("body").GetString());
    }

    [Fact]
    public async Task Read_AnotherUsersDraft_Returns404() // ER1
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        var id = await Save(EmailStatusEnum.Draft, sender: Ana, recipient: Me);

        var response = await client.GetAsync($"{Route}/{id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory] // ED1, ED2
    [InlineData(EmailStatusEnum.Draft, Me, HttpStatusCode.NoContent)]
    [InlineData(EmailStatusEnum.Draft, Ana, HttpStatusCode.NotFound)]
    [InlineData(EmailStatusEnum.Sent, Me, HttpStatusCode.Conflict)]
    public async Task Update_AnswersByOwnerAndStatus(EmailStatusEnum status, string sender, HttpStatusCode expected)
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        var id = await Save(status, sender, recipient: Ana);

        var response = await client.PutAsJsonAsync($"{Route}/{id}", Message(subject: "Edited"));

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Update_InvalidBody_Returns400() // ED3
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        var id = await Save(EmailStatusEnum.Draft, sender: Me, recipient: Ana);

        var response = await client.PutAsJsonAsync($"{Route}/{id}", Message(subject: ""));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SendDraft_OwnDraft_Returns202AndQueuesIt()
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        var id = await Save(EmailStatusEnum.Draft, sender: Me, recipient: Ana);

        var response = await SendDraft(client, id, "key");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(id, await Id(response));
        Assert.True(Assert.Single(await Jobs()).IsDraft);
    }

    [Theory]
    [InlineData(Ana, "key", HttpStatusCode.NotFound)] // DS1
    [InlineData(Me, null, HttpStatusCode.BadRequest)]
    public async Task SendDraft_Refused_QueuesNothing(string sender, string? key, HttpStatusCode expected)
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        var id = await Save(EmailStatusEnum.Draft, sender, recipient: Ana);

        var response = await SendDraft(client, id, key);

        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(await Jobs());
    }

    [Fact]
    public async Task Delete_FromTheRightBox_Returns204ThenNotFound() // EX1, EX2
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        var id = await Save(EmailStatusEnum.Sent, sender: Ana, recipient: Me);

        var wrongBox = await client.DeleteAsync($"{Route}/{id}?box=sent");
        var deleted = await client.DeleteAsync($"{Route}/{id}?box=inbox");
        var again = await client.DeleteAsync($"{Route}/{id}?box=inbox");

        Assert.Equal(HttpStatusCode.NotFound, wrongBox.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?box=trash")]
    public async Task Delete_WithoutValidBox_Returns400AndKeepsTheEmail(string query)
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        var id = await Save(EmailStatusEnum.Draft, sender: Me, recipient: Ana);

        var response = await client.DeleteAsync($"{Route}/{id}{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var db = postgres.CreateContext();
        Assert.True(await db.Emails.AnyAsync(e => e.Id == id));
    }

    [Fact]
    public async Task Stream_OpensAsEventStreamWithAFirstPing()
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        using var response = await OpenStream(client, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("event: ping", await reader.ReadLineAsync(timeout.Token));
    }

    [Fact]
    public async Task Stream_FourthOpenConnection_Returns429() // ST4
    {
        using var app = CreateApp();
        var client = await SignedIn(app);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var open = new List<HttpResponseMessage>();

        for (var i = 0; i < 3; i++)
        {
            open.Add(await OpenStream(client, timeout.Token));
        }

        using var blocked = await OpenStream(client, timeout.Token);

        Assert.All(open, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        open.ForEach(response => response.Dispose());
    }

    [Fact]
    public async Task Stream_TokenInQueryString_Returns401() // ST2
    {
        using var app = CreateApp();
        var token = (await SignedIn(app)).DefaultRequestHeaders.Authorization!.Parameter;

        var response = await Client(app).GetAsync($"{Route}/stream?access_token={token}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // The worker is removed so the queued jobs stay as the request left them.
    private WebApplicationFactory<Program> CreateApp(IEmailQueue? queue = null) =>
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
                services.Remove(services.Single(s => s.ImplementationType == typeof(EmailWorker)));
                if (queue is not null)
                {
                    services.AddSingleton(queue);
                }
            });
        });

    private static HttpClient Client(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    // Signs up both users and returns a client authenticated as Me.
    private static async Task<HttpClient> SignedIn(WebApplicationFactory<Program> app)
    {
        var client = Client(app);
        foreach (var email in new[] { Ana, Me })
        {
            await client.PostAsJsonAsync("/api/auth/signUp", new { email, password = Password, name = "Name" });
        }

        var response = await client.PostAsJsonAsync("/api/auth/signIn", new { email = Me, password = Password });
        var token = (await Json(response)).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static object Message(string subject = "Subject") => new { to = new[] { Ana }, subject, body = "Body" };

    private static Task<HttpResponseMessage> Send(HttpClient client, string? key, object? body = null) =>
        Post(client, Route, key, JsonContent.Create(body ?? Message()));

    private static Task<HttpResponseMessage> SendDraft(HttpClient client, Guid id, string? key) =>
        Post(client, $"{Route}/{id}/send", key, content: null);

    private static Task<HttpResponseMessage> Post(HttpClient client, string route, string? key, HttpContent? content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = content };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> OpenStream(HttpClient client, CancellationToken ct) =>
        client.GetAsync($"{Route}/stream", HttpCompletionOption.ResponseHeadersRead, ct);

    private static Task<JsonElement> Json(HttpResponseMessage response) =>
        response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<Guid> Id(HttpResponseMessage response) =>
        (await Json(response)).GetProperty("id").GetGuid();

    private static Guid[] Ids(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();

    private async Task<Guid> UserId(string email)
    {
        await using var db = postgres.CreateContext();
        return (await db.Users.SingleAsync(u => u.Email == email)).Id;
    }

    private async Task<Guid> Save(EmailStatusEnum status, string sender, string recipient, int minute = 1)
    {
        var date = new DateTime(2026, 1, 1, 12, minute, 0, DateTimeKind.Utc);
        var email = new EmailEntity
        {
            Id = Guid.NewGuid(),
            SenderId = await UserId(sender),
            SenderEmail = sender,
            SenderName = "Name",
            Subject = "Subject",
            Body = "Body",
            StatusEnum = status,
            LastJobId = Guid.NewGuid(),
            CreatedAt = date,
            SentAt = status == EmailStatusEnum.Sent ? date : null,
            Recipients = [new EmailRecipientEntity { Address = recipient, UserId = await UserId(recipient) }],
        };

        await using var db = postgres.CreateContext();
        db.Add(email);
        await db.SaveChangesAsync();
        return email.Id;
    }

    private Task<List<EmailJobModel>> Jobs() =>
        _database.GetCollection<EmailJobModel>("emailJobs").Find(_ => true).ToListAsync();
}
