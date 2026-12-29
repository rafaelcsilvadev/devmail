using System.Security.Claims;
using System.Threading.RateLimiting;
using DevMail.Auth;
using DevMail.Auth.JWT;
using DevMail.Data;
using DevMail.Email;
using DevMail.EmailJob;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

//Request size
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16 * 1024);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();

//Postgree
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("Default")
        ?? throw new InvalidOperationException("ConnectionStrings:Default is not configured.")));

builder.Services.AddValidatorsFromAssemblyContaining<Program>();

//Redis
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var options = ConfigurationOptions.Parse(
        builder.Configuration.GetConnectionString("Redis")
        ?? throw new InvalidOperationException("ConnectionStrings:Redis is not configured."));
    options.AbortOnConnectFail = false;
    options.ConnectTimeout = 1000;
    options.SyncTimeout = 1000;
    options.AsyncTimeout = 1000;
    return ConnectionMultiplexer.Connect(options);
});

//MongoDB
BsonSerializer.TryRegisterSerializer(new GuidSerializer(GuidRepresentation.Standard));
var mongoUrl = new MongoUrl(
    builder.Configuration.GetConnectionString("Mongo")
    ?? throw new InvalidOperationException("ConnectionStrings:Mongo is not configured."));
var mongoSettings = MongoClientSettings.FromUrl(mongoUrl);
mongoSettings.WriteConcern = WriteConcern.WMajority.With(journal: true);
mongoSettings.ServerSelectionTimeout = TimeSpan.FromSeconds(5);
builder.Services.AddSingleton<IMongoClient>(_ => new MongoClient(mongoSettings));
builder.Services.AddSingleton(services =>
    services.GetRequiredService<IMongoClient>().GetDatabase(mongoUrl.DatabaseName));

//Email
builder.Services.AddSingleton<EmailQueue>();
builder.Services.AddSingleton<IEmailQueue>(services => services.GetRequiredService<EmailQueue>());
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddSingleton<IEmailJobStore>(services => services.GetRequiredService<EmailQueue>());
builder.Services.AddSingleton<IEmailNotifier, RedisEmailNotifier>();
builder.Services.AddScoped<EmailJobProcessor>();
builder.Services.AddHostedService<EmailWorker>();

//JWT
var jwt = JwtOptions.From(builder.Configuration);
builder.Services.AddSingleton(jwt);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ITokenService, TokenService>();
builder.Services.AddScoped<IAuthServices, AuthService>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options => options.TokenValidationParameters = jwt.ValidationParameters());
builder.Services.AddAuthorization();

//CORS
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
    .WithOrigins(builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [])
    .WithMethods("GET", "POST", "PUT", "DELETE")
    .WithHeaders("Authorization", "Content-Type", "Idempotency-Key")));

//Rate limiting
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("signIn", context => PerWindow(ClientIp(context), permitLimit: 10));
    options.AddPolicy("signUp", context => PerWindow(ClientIp(context), permitLimit: 5));
    options.AddPolicy("changePassword", context => PerWindow(UserId(context), permitLimit: 5));
    options.AddPolicy("deleteUser", context => PerWindow(UserId(context), permitLimit: 5));

    options.AddPolicy("sendEmail", context => RateLimitPartition.GetFixedWindowLimiter(UserId(context),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    // Caps open connections, not requests per window.
    options.AddPolicy("emailStream", context => RateLimitPartition.GetConcurrencyLimiter(UserId(context),
        _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = 3,
            QueueLimit = 0,
        }));

    static string ClientIp(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    static string UserId(HttpContext context) =>
        context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous";

    static RateLimitPartition<string> PerWindow(string key, int permitLimit) =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = TimeSpan.FromMinutes(15),
            QueueLimit = 0,
        });
});

var app = builder.Build();

await app.Services.GetRequiredService<EmailQueue>().EnsureIndexes();

app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = exception => exception is BadHttpRequestException badRequest
        ? badRequest.StatusCode
        : StatusCodes.Status500InternalServerError,
});

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapAuthEndpoints();
app.MapEmailEndpoints();

app.Run();