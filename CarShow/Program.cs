using CarShow.BackgroundServices;
using CarShow.Application;
using CarShow.Diagnostics;
using CarShow.ApplicationService.Contract.IService;
using CarShow.ApplicationService.Services;
using CarShow.Domain.Crawling;
using CarShow.Domain.IRepository;
using CarShow.Domain.Models;
using CarShow.Infrastracture.Configuration;
using CarShow.Infrastracture.Context;
using CarShow.Infrastracture.Crawlers;
using CarShow.Infrastracture.Repository;
using CarShow.Security.Token;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.SqlServer;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.OpenApi;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.StaticFiles;
using CarShow.Swagger;
var builder = WebApplication.CreateBuilder(args);
var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
// Temporary testing switch. Defaults to false, including published deployments.
// The bypass is honored only in Development; never enable it on a public server.
var disableApiAuthentication = builder.Environment.IsDevelopment()
    && builder.Configuration.GetValue<bool>("Testing:DisableApiAuthentication");
builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);
builder.Services.AddControllers();
builder.Services.AddHostedService<VehicleImageOptimizationWorker>();
builder.Services.AddScoped<UploadDiagnostics>();
builder.Services.AddScoped<CarModelImageRepository>();
builder.Services.AddSingleton<TelegramRawArchiveWorker>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<TelegramRawArchiveWorker>());
builder.Services.AddSingleton<TelegramScanStatus>();
builder.Services.AddScoped<TelegramScanService>();
builder.Services.AddSingleton<TelegramScanBackgroundService>();
builder.Services.AddScoped<TelegramRejectionDiagnosticsService>();
builder.Services.AddSingleton<TelegramRejectionDiagnosticsWorker>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<TelegramRejectionDiagnosticsWorker>());
// Host manual scan queue; automatic scans are opt-in via TelegramScan:EnableBackgroundScan.
builder.Services.AddHostedService(provider => provider.GetRequiredService<TelegramScanBackgroundService>());
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    }));
builder.Services.ConfigureSwaggerGen(options => options.OperationFilter<BearerOperationFilter>());
builder.Services.AddCors(options => options.AddPolicy("Frontend", policy =>
{
    var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    if (origins.Length > 0) policy.WithOrigins(origins).AllowAnyMethod().AllowAnyHeader();
}));
builder.Services.Configure<CrawlerSettings>(builder.Configuration.GetSection(CrawlerSettings.SectionName));
builder.Services.AddDbContext<CarShowContext>(options => { options.UseSqlServer(builder.Configuration.GetConnectionString("CarShow")); options.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)); });
builder.Services.AddHttpClient<ICarIrCrawlerService, CarIrCrawlerService>(client => { client.Timeout = TimeSpan.FromMinutes(2); client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 CarShowCrawler/1.0"); });
builder.Services.AddScoped<ICarDataSource>(sp => sp.GetRequiredService<ICarIrCrawlerService>());
builder.Services.AddScoped<ICarCrawlerSyncService, CarCrawlerSyncService>();
// Car.ir sync remains available explicitly through CarCrawlerController;
// no automatic crawler is started by the web host.
builder.Services.AddScoped(typeof(IBaseRepository<,>), typeof(BaseRepository<,>));
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<ITokenGenerator, TokenGenerator>();
builder.Services.AddScoped<ICarSErvicce, CarService>();
builder.Services.AddScoped<CatalogImportService>();
builder.Services.AddScoped<CarModelImageService>();
builder.Services.AddScoped<ITipService, TipService>();
builder.Services.AddScoped<ICompanyService, CompanyService>();
builder.Services.AddScoped<IModelService, ModelService>();

builder.Services.AddScoped<
    IInstallmentCalculator,
    InstallmentCalculator>();

builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();
builder.Services.AddScoped<IOrderService, OrderService>();
builder.Services.AddScoped<IOrderItemService, OrderItemService>();
var jwtSetting = builder.Configuration.GetSection("JwtSettings");
var secretKey = Encoding.UTF8.GetBytes(jwtSetting["SecretKey"] ?? throw new InvalidOperationException("Jwt SecretKey is missing!"));
if (secretKey.Length < 32) throw new InvalidOperationException("JwtSettings:SecretKey must be at least 32 UTF-8 bytes.");
builder.Services.AddAuthentication(options => { options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme; options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme; }).AddJwtBearer(options => { options.IncludeErrorDetails = false; options.TokenValidationParameters = new TokenValidationParameters { ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ValidateIssuerSigningKey = true, RequireSignedTokens = true, RequireExpirationTime = true, ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 }, ValidIssuer = jwtSetting["Issuer"], ValidAudience = jwtSetting["Audience"], IssuerSigningKey = new SymmetricSecurityKey(secretKey) }; });
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            context.HttpContext.Response.Headers["Retry-After"] =
                Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return ValueTask.CompletedTask;
    };
    options.AddFixedWindowLimiter("auth", limiter =>
    {
        limiter.PermitLimit = Math.Clamp(builder.Configuration.GetValue("RateLimiting:AuthRequestsPerMinute", 120), 1, 10000);
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
        limiter.AutoReplenishment = true;
    });
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        if (!context.Request.Path.StartsWithSegments("/api"))
            return RateLimitPartition.GetNoLimiter("non-api");
        return RateLimitPartition.GetConcurrencyLimiter("api", _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = Math.Clamp(builder.Configuration.GetValue("RateLimiting:ConcurrentApiRequests", 100), 1, 10000),
            QueueLimit = 0
        });
    });
});

// ==============================
// Health Checks
// ==============================

builder.Services
    .AddHealthChecks()
    .AddDbContextCheck<CarShowContext>("sqlserver");

// ==============================
// Build
// ==============================

var app = builder.Build();
if (disableApiAuthentication)
    app.Logger.LogWarning("SECURITY WARNING: API authentication is DISABLED for testing. All API endpoints, including admin/write operations, are publicly accessible.");
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        headers["Content-Security-Policy"] = "frame-ancestors 'none'; object-src 'none'; base-uri 'self'";
        return Task.CompletedTask;
    });
    await next();
});
app.UseMiddleware<ApiRequestLoggingMiddleware>();
app.UseMiddleware<ApiExceptionMiddleware>();
app.UseSwagger();
app.UseSwaggerUI(c => { c.SwaggerEndpoint("/swagger/v1/swagger.json", "CarShow API v1"); c.RoutePrefix = "swagger"; });
app.UseCors("Frontend");
// Vehicle uploads use unique filenames; cache successful image responses without caching other assets.
static void CacheVehicleImage(StaticFileResponseContext context)
{
    if (context.Context.Request.Path.StartsWithSegments("/images/cars")
        && context.Context.Response.StatusCode is 200 or 206 or 304)
        context.Context.Response.Headers["Cache-Control"] = "public, max-age=86400";
}
// Serve a smaller WebP derivative to capable clients without changing stored image URLs.
app.Use(async (context, next) =>
{
    var request = context.Request;
    if ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) &&
        request.Path.StartsWithSegments("/images/cars", out var remaining))
    {
        var name = remaining.Value?.TrimStart('/') ?? "";
        if (name.Length > 0 && name == Path.GetFileName(name) && VehicleImageOptimizationWorker.Supported(name))
        {
            context.Response.Headers.Append("Vary", "Accept");
            var directory = CarService.GetImageDirectory(app.Configuration);
            var original = new FileInfo(Path.Combine(directory, name));
            if (original.Exists && request.GetTypedHeaders().Accept?.Any(a =>
                a.MediaType.Value == "image/webp" && (a.Quality ?? 1) > 0) == true)
            {
                var variant = VehicleImageOptimizationWorker.VariantName(original);
                if (File.Exists(Path.Combine(directory, "optimized", variant)))
                    request.Path = "/images/cars/optimized/" + variant;
            }
        }
    }
    await next();
});
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = CacheVehicleImage });
var vehicleImageDirectory = CarService.GetImageDirectory(app.Configuration);
Directory.CreateDirectory(vehicleImageDirectory);
if (app.Environment.IsProduction()
    && vehicleImageDirectory == Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "images", "cars"))
{
    app.Logger.LogWarning("Vehicle images are using local storage at {ImageDirectory}; verify the persistent volume",
        vehicleImageDirectory);
}
else
{
    app.Logger.LogInformation("Vehicle image directory {ImageDirectory}", vehicleImageDirectory);
}
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(vehicleImageDirectory),
    RequestPath = "/images/cars",
    OnPrepareResponse = CacheVehicleImage
});

app.UseRouting();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.Use(ApiRequestLoggingMiddleware.TrackAuthorizedUploadAsync);
// Endpoint metadata is evaluated by AuthorizationMiddleware before MVC filters.
var apiEndpoints = app.MapControllers();
if (disableApiAuthentication)
    apiEndpoints.Add(endpoint => endpoint.Metadata.Add(new AllowAnonymousAttribute()));
app.MapGet("/health/live", () => Results.Ok(new { status = "live" })).AllowAnonymous();
app.MapGet("/health/ready", async (Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService health, CancellationToken cancellationToken) =>
{
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(TimeSpan.FromSeconds(5));
    try
    {
        var report = await health.CheckHealthAsync(deadline.Token);
        if (report.Status == Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy)
            return Results.Ok("Healthy");
        app.Logger.LogWarning("Readiness check returned {HealthStatus}", report.Status);
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        app.Logger.LogWarning("Readiness check exceeded its deadline");
    }
    return Results.StatusCode(503);
}).AllowAnonymous();
// Apply pending EF Core migrations before any catalog queries or hosted workers run.
// This also creates Cars.IsReferenceApproved on databases deployed before the schema change.
using (var migrationScope = app.Services.CreateScope())
{
    var db = migrationScope.ServiceProvider.GetRequiredService<CarShowContext>();
    app.Logger.LogInformation("Applying pending database migrations before startup initialization.");
    await db.Database.MigrateAsync();
    app.Logger.LogInformation("Database migrations applied successfully.");
}

// Import the versioned catalog from the published repository asset before the
// Telegram background scanner starts. ImportAsync is idempotent for existing
// company/model/trim combinations and never resets verified prices.
var catalogSeedPath = Path.Combine(app.Environment.ContentRootPath, "Data", "Seed",
    "CarShow_Final_Trimmed_Cars_Catalog_1405.html");
if (!File.Exists(catalogSeedPath))
    throw new FileNotFoundException("Required car catalog seed is missing.", catalogSeedPath);
await using (var strategyScope = app.Services.CreateAsyncScope())
{
    var db = strategyScope.ServiceProvider.GetRequiredService<CarShowContext>();
    var strategy = new SqlServerRetryingExecutionStrategy(db, maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(5),
        errorNumbersToAdd: null);
    var catalogResult = await strategy.ExecuteAsync(async cancellationToken =>
    {
        // Read the catalog and database again after an uncertain commit result.
        await using var catalogScope = app.Services.CreateAsyncScope();
        var catalogImporter = catalogScope.ServiceProvider.GetRequiredService<CatalogImportService>();
        await using var catalogStream = File.OpenRead(catalogSeedPath);
        return await catalogImporter.ImportAsync(catalogStream, cancellationToken);
    }, app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation("Catalog seed imported from {Path}: {Result}", catalogSeedPath, catalogResult);
}
app.Run();
