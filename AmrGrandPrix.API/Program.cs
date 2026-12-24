using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Controllers;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Services;
using AmrGrandPrix.API.Services.Ask;
using AmrGrandPrix.API.Services.Captcha;
using AmrGrandPrix.API.Services.LlmExtraction;
using AmrGrandPrix.API.Services.LlmExtraction.Providers;
using AmrGrandPrix.API.Services.Seo;

var builder = WebApplication.CreateBuilder(args);

// Configure settings
builder.Services.Configure<JwtSettings>(builder.Configuration.GetSection("Jwt"));
builder.Services.Configure<EmailSettings>(builder.Configuration.GetSection("Email"));
builder.Services.Configure<LlmSettings>(builder.Configuration.GetSection("Llm"));
builder.Services.Configure<CaptchaSettings>(builder.Configuration.GetSection("Captcha"));
builder.Services.Configure<AskSettings>(builder.Configuration.GetSection("Ask"));
var askSettings = builder.Configuration.GetSection("Ask").Get<AskSettings>() ?? new AskSettings();

// Add DbContext with PostgreSQL (or InMemory for testing)
builder.Services.AddDbContext<ApplicationDbContext>(options =>
{
    if (builder.Environment.IsEnvironment("Testing"))
        options.UseInMemoryDatabase("TestDatabase");
    else
        options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection"));
});

// Read-only, public-fields-only views for natural-language search (see SearchDbContext)
builder.Services.AddDbContext<SearchDbContext>(options =>
{
    if (builder.Environment.IsEnvironment("Testing"))
        options.UseInMemoryDatabase("SearchTestDatabase");
    else
        options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection"));
});

// Add Identity
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
{
    options.Password.RequireDigit           = true;
    options.Password.RequireLowercase       = true;
    options.Password.RequireUppercase       = true;
    options.Password.RequireNonAlphanumeric = true;
    options.Password.RequiredLength         = 8;

    options.Lockout.DefaultLockoutTimeSpan  = TimeSpan.FromMinutes(15);
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.AllowedForNewUsers      = true;

    options.User.RequireUniqueEmail  = true;
    options.SignIn.RequireConfirmedEmail = true;
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddDefaultTokenProviders();

// Configure JWT Authentication
var jwtSettings = builder.Configuration.GetSection("Jwt").Get<JwtSettings>();
var key = Encoding.ASCII.GetBytes(jwtSettings?.Secret ?? throw new InvalidOperationException("JWT Secret not configured"));

// appsettings.json ships a placeholder secret for local dev; anyone could forge tokens with it.
if (builder.Environment.IsProduction() &&
    (jwtSettings.Secret.StartsWith("YourSuperSecretKey", StringComparison.Ordinal) || jwtSettings.Secret.Length < 32))
    throw new InvalidOperationException("Jwt:Secret must be set to a unique value of at least 32 characters in production");

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme    = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = false;
    options.SaveToken            = true;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey         = new SymmetricSecurityKey(key),
        ValidateIssuer           = true,
        ValidIssuer              = jwtSettings.Issuer,
        ValidateAudience         = true,
        ValidAudience            = jwtSettings.Audience,
        ValidateLifetime         = true,
        ClockSkew                = TimeSpan.Zero
    };
});

// Authorization policies
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("ReadOnly", policy => policy.RequireRole("ReadOnly", "Manager", "Admin"));
    options.AddPolicy("Manager",  policy => policy.RequireRole("Manager", "Admin"));
    options.AddPolicy("Admin",    policy => policy.RequireRole("Admin"));
});

// Email & Token services
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddSingleton<AccountEmailLimiter>();

// Captcha (Cloudflare Turnstile) verification for public bot-sensitive endpoints
builder.Services.AddHttpClient<TurnstileCaptchaService>();
builder.Services.AddScoped<ICaptchaService>(sp => sp.GetRequiredService<TurnstileCaptchaService>());

// Rate limiting for public, bot-sensitive endpoints (registration, result reports, login,
// account emails), partitioned by remote IP.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // The client shows an error's message to the user
    options.OnRejected = async (context, cancellationToken) =>
        await context.HttpContext.Response.WriteAsJsonAsync(
            new { message = "Too many attempts. Please wait a few minutes and try again." }, cancellationToken);

    options.AddPolicy("PublicFormSubmission", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0
            }));

    // Forgot-password sends an email to whatever address is entered - cap it so it can't be
    // used to flood someone's inbox. Its own bucket, so it doesn't eat into registration's.
    options.AddPolicy("PasswordResetRequest", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(15),
                QueueLimit = 0
            }));

    // Same reason, own bucket. AccountEmailLimiter also caps both kinds of email per inbox.
    options.AddPolicy("ResendConfirmation", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(15),
                QueueLimit = 0
            }));

    // Slows down trying leaked passwords across many accounts, which per-account lockout doesn't
    // catch. Loose, because everyone on a shared network (a race, an office) has the same IP.
    options.AddPolicy("Login", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0
            }));

    // Each question costs LLM tokens. Per user, so UseRateLimiter must run after authentication.
    options.AddPolicy(AskController.RateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = askSettings.QuestionsPerDay,
                Window = TimeSpan.FromDays(1),
                QueueLimit = 0
            }));

    // Claim suggestions load every runner, and could be used to probe the runner list
    options.AddPolicy(RunnerClaimsController.RateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0
            }));
});

// Natural-language search
builder.Services.AddSingleton(_ => new Anthropic.AnthropicClient
{
    ApiKey = askSettings.ApiKey is { Length: > 0 } askKey ? askKey : builder.Configuration["Llm:Anthropic:ApiKey"],
    Timeout = TimeSpan.FromSeconds(30),
    MaxRetries = 1
});
builder.Services.AddScoped<ResultSearchService>();
builder.Services.AddScoped<StandingsSearchService>();
builder.Services.AddScoped<AskService>();

// LLM extraction services
builder.Services.AddHttpClient<AnthropicLlmProvider>(client =>
    client.Timeout = TimeSpan.FromMinutes(10));
builder.Services.AddHttpClient<OllamaLlmProvider>(client =>
    client.Timeout = TimeSpan.FromMinutes(10));

// Resolve ILlmProvider by fetching the already-configured typed client from the
// container, rather than a second AddScoped<ILlmProvider, TImpl> registration — that
// would construct its own instance via plain constructor injection, which resolves
// HttpClient to the default unnamed client (100s timeout) instead of the one configured
// above via AddHttpClient<T>(client => client.Timeout = ...).
var llmProvider = builder.Configuration.GetValue<string>("Llm:Provider") ?? "Anthropic";
if (llmProvider.Equals("Ollama", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddScoped<ILlmProvider>(sp => sp.GetRequiredService<OllamaLlmProvider>());
else
    builder.Services.AddScoped<ILlmProvider>(sp => sp.GetRequiredService<AnthropicLlmProvider>());

builder.Services.AddScoped<ILlmExtractionService, LlmExtractionService>();
// Uploads return 202 and extraction runs here, polled via GET api/results/upload/{id}
builder.Services.AddSingleton<ExtractionJobs>();
builder.Services.AddScoped<ExtractionJobRunner>();
builder.Services.AddHostedService<ExtractionWorker>();

// Results processing services
builder.Services.AddScoped<AmrGrandPrix.API.Services.ResultsProcessing.IResultsProcessingService,
                           AmrGrandPrix.API.Services.ResultsProcessing.ResultsProcessingService>();
builder.Services.AddScoped<AmrGrandPrix.API.Services.ResultsProcessing.IRunnerMatchingService,
                           AmrGrandPrix.API.Services.ResultsProcessing.RunnerMatchingService>();

// Grand Prix calculation service
builder.Services.AddScoped<AmrGrandPrix.API.Services.GrandPrix.IGrandPrixCalculationService,
                           AmrGrandPrix.API.Services.GrandPrix.GrandPrixCalculationService>();

// Race statistics service (top times, course records)
builder.Services.AddScoped<AmrGrandPrix.API.Services.RaceStatistics.IRaceStatisticsService,
                           AmrGrandPrix.API.Services.RaceStatistics.RaceStatisticsService>();

// Runner duplicate detection and merging
builder.Services.AddScoped<AmrGrandPrix.API.Services.Runners.IRunnerMergeService,
                           AmrGrandPrix.API.Services.Runners.RunnerMergeService>();

builder.Services.AddOpenApi();

builder.Services.AddControllers()
    .AddJsonOptions(options =>
        options.JsonSerializerOptions.Converters.Add(
            new System.Text.Json.Serialization.JsonStringEnumConverter()));

// CORS. Production serves the SPA from the API (same origin), so this mainly covers the
// Vite dev/preview servers; extra origins can be added via Cors__AllowedOrigins__N env vars.
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options =>
{
    options.AddPolicy("AppPolicy", policy =>
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials());
});

// In production, Caddy terminates TLS and proxies plain HTTP to this app. Honor its
// X-Forwarded-Proto/For so Request.Scheme (used in email links) is https and the rate
// limiter sees the real client IP. Caddy runs in a sibling container with no fixed
// address, so any proxy is trusted; the app's port is never published outside the
// compose network, so only Caddy can reach it.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

// Browsers then refuse plain HTTP for this host. Only sent over HTTPS, and never for localhost.
builder.Services.AddHsts(options => options.MaxAge = TimeSpan.FromDays(180));

builder.Services.AddHealthChecks();

// Short-lived caches for hot public reads (e.g. the landing page's site totals, the sitemap)
builder.Services.AddMemoryCache();

// Search engines: real statuses and noindex for SPA routes, robots.txt, sitemap.xml
builder.Services.AddSingleton<SpaIndexHtml>();
builder.Services.AddScoped<SpaPageResolver>();
builder.Services.AddScoped<SitemapBuilder>();

var app = builder.Build();

// Seed roles on startup (skip in test environment)
if (!app.Environment.IsEnvironment("Testing"))
{
    using var scope = app.Services.CreateScope();
    try
    {
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var logger      = scope.ServiceProvider.GetRequiredService<ILogger<RoleSeedingService>>();
        await new RoleSeedingService(roleManager, logger).SeedRolesAsync();

        // Development tops up the catalog on every start. Elsewhere only an empty database is
        // seeded, so series that admins have renamed or merged aren't re-created.
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (app.Environment.IsDevelopment() || !await context.RaceSeries.AnyAsync())
        {
            var raceLogger = scope.ServiceProvider.GetRequiredService<ILogger<RaceSeedingService>>();
            await new RaceSeedingService(context, raceLogger).SeedRaceCatalogAsync();
        }
    }
    catch (Exception ex)
    {
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "An error occurred while seeding roles");
    }
}

app.UseForwardedHeaders();

if (app.Environment.IsDevelopment())
    app.MapOpenApi();

if (!app.Environment.IsDevelopment())
    app.UseHsts();

// Before UseStaticFiles, so every response gets them. There is no full Content-Security-Policy:
// Turnstile, Google Analytics, and index.html's inline theme script would each need allowing.
app.Use((context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    headers.ContentSecurityPolicy = "frame-ancestors 'none'";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    return next(context);
});

// No UseHttpsRedirection: the container only listens on HTTP, and Cloudflare/Caddy
// redirect HTTP to HTTPS before a request reaches the app.

// Serve the built React app's assets from wwwroot (Dockerfile.production copies the Vite build
// there). No UseDefaultFiles: "/" goes through the SPA fallback below like every other page.
app.UseStaticFiles();

app.UseRouting();
app.UseCors("AppPolicy");
app.UseAuthentication();
app.UseAuthorization();
// After auth: the Ask policy counts per user
app.UseRateLimiter();
app.MapHealthChecks("/health");
app.MapControllers();

// Client-side routes (e.g. /standings/2026) get index.html; unknown API routes stay 404
app.MapFallback("/api/{**path}", () => Results.NotFound());
// The default fallback pattern skips file-like paths, so a missing /assets/x.js is a bare 404.
// Unknown pages and missing IDs still get the app shell (it renders NotFound) but with a 404.
// Each page's title, description, Open Graph tags, and JSON-LD are filled in for link previews.
app.MapFallback(async (HttpContext http, SpaPageResolver resolver, SpaIndexHtml indexHtml, IConfiguration config) =>
{
    if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);

    var siteUrl = SiteMeta.SiteUrl(config, http.Request);
    var page = await resolver.ResolveAsync(http.Request.Path.Value ?? "/", siteUrl, http.RequestAborted);
    if (page.NoIndex)
        http.Response.Headers["X-Robots-Tag"] = "noindex";
    // Always revalidate, so a deploy's new asset hashes are picked up right away
    http.Response.Headers.CacheControl = "no-cache";

    return Results.Content(indexHtml.Render(page, siteUrl), "text/html; charset=utf-8", statusCode: page.StatusCode);
});

app.Run();

public partial class Program { }
