using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DevMail.Data;
using DevMail.Email;
using DevMail.EmailJob;
using DevMail.EmailJob.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using StackExchange.Redis;
using Testcontainers.MongoDb;

namespace DevMail.Tests.Email;

// Flows where something goes wrong on the way.
public sealed partial class EmailFlowTests
{
    private const int KestrelBodyLimit = 16 * 1024;

    [Fact]
    public async Task Logs_NeverContainMailContentOrSecrets() // CC1
    {
        const string subject = "secret-subject-7f3a";
        const string body = "secret-body-91bc";
        const string unknown = "secret-recipient@devmail.test";
        await using var db = postgres.CreateContext();
        var connectionString = db.Database.GetConnectionString()!;
        var logs = new CapturedLogs();
        var failure = new FailingDelivery(email => email.Subject == subject + "-fails");
        using var app = CreateApp(builder =>
        {
            Capture(builder, logs);
            // A context wired to the application's logger, so that EF Core logs are captured too.
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<AppDbContext>();
                services.AddScoped(provider => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                    .UseNpgsql(connectionString)
                    .UseLoggerFactory(provider.GetRequiredService<ILoggerFactory>())
                    .AddInterceptors(failure)
                    .Options));
            });
        });
        var me = await Register(app, Me);
        var ana = await Register(app, Ana);

        var delivered = await SendMail(me, "key", [Ana], subject, body);
        await SendMail(me, "key", [Ana], subject + "-other", body); // key conflict
        await SendMail(me, "returned", [unknown], subject, body);
        await SendMail(me, "invalid", [unknown], subject, new string('b', 10001));
        await SendMail(me, "failing", [Ana], subject + "-fails", body);
        await Until(async () => (await Box(me, "drafts")).Length == 1 && (await Box(ana, "inbox")).Length == 1);
        await Until(() => Task.FromResult(logs.Contains("failed on attempt")));
        Assert.Equal(HttpStatusCode.Accepted, delivered.StatusCode);

        var token = me.DefaultRequestHeaders.Authorization!.Parameter!;
        var forged = Client(app);
        forged.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token + "x");
        await forged.GetAsync($"{Route}?box=inbox", _timeout.Token);

        string[] secrets = [subject, body, unknown, Ana, Me, token, Password, connectionString];
        Assert.All(secrets, secret => Assert.False(logs.Contains(secret), $"Logged: {logs.Find(secret)}"));
    }

    [Fact]
    public async Task RedisDown_EmailIsStillDeliveredOnce()
    {
        var options = ConfigurationOptions.Parse("127.0.0.1:1,abortConnect=false,connectTimeout=500,asyncTimeout=500");
        await using var unreachable = await ConnectionMultiplexer.ConnectAsync(options);
        var logs = new CapturedLogs();
        using var app = CreateApp(builder =>
        {
            Capture(builder, logs);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IConnectionMultiplexer>();
                services.AddSingleton<IConnectionMultiplexer>(unreachable);
            });
        });
        var me = await Register(app, Me);
        var ana = await Register(app, Ana);

        await Send(me, "key", [Ana]);

        await Until(async () => (await Jobs()).All(job => job.Status == EmailJobStatus.Done));
        Assert.Single(await Box(ana, "inbox"));
        Assert.Equal(1, Assert.Single(await Jobs()).Attempts);
        Assert.True(logs.Contains("not published"));
    }

    [Fact]
    public async Task DeliveryAlwaysFailing_GivesUpAfterFiveAttempts() // CC3
    {
        var failure = new FailingDelivery(email => email.Subject == "Poison");
        using var app = CreateApp(builder => UseInterceptor(builder, failure));
        var me = await Register(app, Me);
        var ana = await Register(app, Ana);

        var first = await SendMail(me, "poison", [Ana], "Poison", "Body");
        for (var attempt = 1; attempt < 5; attempt++)
        {
            await Until(async () => await Job("poison") is { Status: EmailJobStatus.Queued, Attempts: var n }
                                    && n == attempt);
            await SkipDelays(me, $"wake{attempt}");
        }

        await Until(async () => (await Job("poison")).Status == EmailJobStatus.Failed);
        var repeated = await SendMail(me, "poison", [Ana], "Poison", "Body");

        var job = await Job("poison");
        Assert.Equal(5, job.Attempts);
        Assert.NotNull(job.CompletedAt);
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
        Assert.Equal(await Id(first), await Id(repeated));
        Assert.DoesNotContain(await Box(ana, "inbox"), e => e.GetProperty("subject").GetString() == "Poison");
    }

    [Fact]
    public async Task DraftSentEditedAndSentAgain_DeliversOnlyTheFirstVersion() // CC6
    {
        var failing = false;
        var failure = new FailingDelivery(_ =>
        {
            var fail = failing;
            failing = false;
            return fail;
        });
        using var app = CreateApp(builder => UseInterceptor(builder, failure));
        var me = await Register(app, Me);
        var ana = await Register(app, Ana);
        var id = await Send(me, "key", ["nobody@devmail.test"]);
        await Until(async () => (await Box(me, "drafts")).Length == 1);
        await Edit(me, id, "First");

        failing = true;
        await Post(me, $"{Route}/{id}/send", "first", content: null);
        await Until(async () => await Job("first") is { Status: EmailJobStatus.Queued, Attempts: 1 });
        await Edit(me, id, "Second");
        await Post(me, $"{Route}/{id}/send", "second", content: null);
        // Released: it waits for the older job of the same email.
        await Until(async () => (await Job("second")).LockedUntil is not null);
        await SkipDelays(me, "wake-first");
        await Until(async () => (await Job("first")).Status == EmailJobStatus.Done);
        await SkipDelays(me, "wake-second");
        await Until(async () => (await Job("second")).Status == EmailJobStatus.Done);

        var subjects = (await Box(ana, "inbox"))
            .Where(e => e.GetProperty("id").GetGuid() == id)
            .Select(e => e.GetProperty("subject").GetString());
        Assert.Equal(["First"], subjects);
        Assert.Equal(2, (await Job("first")).Attempts);
    }

    [Fact]
    public async Task MongoOutage_WorkerSurvivesAndDeliversAgain()
    {
        // Its own server: pausing the shared one would stall the other tests.
        await using var server = new MongoDbBuilder("mongo:8.0").WithReplicaSet().Build();
        await server.StartAsync(_timeout.Token);
        var settings = MongoClientSettings.FromConnectionString(server.GetConnectionString());
        settings.ServerSelectionTimeout = TimeSpan.FromSeconds(2);
        settings.SocketTimeout = TimeSpan.FromSeconds(2);
        using var client = new MongoClient(settings);
        var logs = new CapturedLogs();
        using var app = CreateApp(builder =>
        {
            Capture(builder, logs);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IMongoDatabase>();
                services.AddSingleton(client.GetDatabase("outage"));
            });
        });
        var me = await Register(app, Me);
        var ana = await Register(app, Ana);
        await Send(me, "before", [Ana]);
        await Until(async () => (await Box(ana, "inbox")).Length == 1);

        await server.PauseAsync(_timeout.Token);
        await Until(() => Task.FromResult(
            logs.Contains("Email change stream unavailable") && logs.Contains("Email queue unavailable")));
        await server.UnpauseAsync(_timeout.Token);
        await Send(me, "after", [Ana]);

        await Until(async () => (await Box(ana, "inbox")).Length == 2);
    }

    [Theory] // EM10, ED3
    [InlineData("POST", "")]
    [InlineData("PUT", "/00000000-0000-0000-0000-000000000001")]
    public async Task BodyAboveTheLimit_Returns413(string method, string path)
    {
        using var app = CreateApp();
        // The test server ignores request limits: this one needs a real Kestrel.
        app.UseKestrel(0);
        var me = await Register(app.CreateClient(), Me);
        var json = JsonSerializer.Serialize(new { to = new[] { Ana }, subject = "Subject", body = "Body" });
        var request = new HttpRequestMessage(new HttpMethod(method), Route + path)
        {
            // Trailing spaces keep the JSON valid, so only the size is wrong.
            Content = new StringContent(json.PadRight(KestrelBodyLimit + 1), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", "key");

        var response = await me.SendAsync(request, _timeout.Token);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(await Jobs());
    }

    private Task<HttpResponseMessage> SendMail(HttpClient client, string key, string[] to, string subject,
        string body) =>
        Post(client, Route, key, JsonContent.Create(new { to, subject, body }));

    private async Task<Guid> Id(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(_timeout.Token)).GetProperty("id").GetGuid();

    private async Task Edit(HttpClient client, Guid id, string subject)
    {
        var response = await client.PutAsJsonAsync($"{Route}/{id}",
            new { to = new[] { Ana }, subject, body = "Body" }, _timeout.Token);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private IMongoCollection<EmailJobModel> JobCollection => _database.GetCollection<EmailJobModel>("emailJobs");

    private Task<List<EmailJobModel>> Jobs() => JobCollection.Find(_ => true).ToListAsync(_timeout.Token);

    private Task<EmailJobModel> Job(string key) =>
        JobCollection.Find(job => job.IdempotencyKey == key).SingleAsync(_timeout.Token);

    // Ends the retry delays and wakes the worker with another email, instead of waiting for the sweep.
    private async Task SkipDelays(HttpClient client, string key)
    {
        await JobCollection.UpdateManyAsync(job => job.Status == EmailJobStatus.Queued,
            Builders<EmailJobModel>.Update.Set(job => job.LockedUntil, DateTime.UtcNow.AddSeconds(-1)),
            cancellationToken: _timeout.Token);
        await Send(client, key, [Me]);
    }

    private async Task Until(Func<Task<bool>> condition)
    {
        while (!await condition())
        {
            await Task.Delay(100, _timeout.Token);
        }
    }

    private void UseInterceptor(IWebHostBuilder builder, IInterceptor interceptor) =>
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AppDbContext>();
            services.AddScoped(_ => postgres.CreateContext(interceptor));
        });

    private static void Capture(IWebHostBuilder builder, CapturedLogs logs) =>
        builder.ConfigureLogging(logging => logging
            .AddProvider(logs)
            .AddFilter<CapturedLogs>(null, LogLevel.Trace));

    // Fails the write that would deliver a matching email, as a database error would.
    private sealed class FailingDelivery(Func<EmailEntity, bool> shouldFail) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            var delivering = eventData.Context!.ChangeTracker.Entries<EmailEntity>()
                .Any(e => e.Entity.StatusEnum == EmailStatusEnum.Sent && shouldFail(e.Entity));

            return delivering
                ? throw new InvalidOperationException("Delivery failed on purpose.")
                : base.SavingChangesAsync(eventData, result, ct);
        }
    }

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public bool Contains(string text) => Find(text) is not null;

        public string? Find(string text) => _lines.FirstOrDefault(line => line.Contains(text));

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }
}
