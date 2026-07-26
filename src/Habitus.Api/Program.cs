using System.Text;
using FluentValidation;
using FluentValidation.AspNetCore;
using Habitus.Api.Middleware;
using Habitus.Api.Options;
using Habitus.Api.Services;
using Habitus.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using AspNetCoreRateLimit;

// Allow Npgsql to accept DateTime with Kind=Unspecified (treat as UTC).
// This avoids errors when dates come from JSON deserialization without timezone info.
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    });
builder.Services.AddFluentValidationAutoValidation();
builder.Services.AddValidatorsFromAssemblyContaining<Program>();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "Habitus API", Version = "v1" });
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter JWT token"
    });
    c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecuritySchemeReference("Bearer", document, null),
            []
        }
    });
});

var jwtSettings = builder.Configuration.GetSection("JwtSettings");
var secretKey = jwtSettings["SecretKey"]!;

builder.Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSettings["Issuer"],
            ValidAudience = jwtSettings["Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey))
        };
    });

var isDevelopment = builder.Environment.IsDevelopment();
builder.Services.AddOptions<SsoOptions>()
    .Bind(builder.Configuration.GetSection(SsoOptions.SectionName))
    .Validate(options =>
        Uri.TryCreate(options.PublicBaseUrl, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps),
        "Sso:PublicBaseUrl must be an absolute HTTP or HTTPS URL.")
    .Validate(options =>
        isDevelopment || Uri.TryCreate(options.PublicBaseUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps,
        "Sso:PublicBaseUrl must use HTTPS outside Development.")
    .Validate(options => options.StateLifetimeMinutes is >= 1 and <= 30,
        "Sso:StateLifetimeMinutes must be between 1 and 30.")
    .ValidateOnStart();

var dataProtection = builder.Services.AddDataProtection().SetApplicationName("Habitus");
var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath));
}

builder.Services.AddAuthorization();
builder.Services.AddHttpClient("SsoOAuth");
builder.Services.AddSingleton<IMicrosoftOpenIdConfigurationProvider, MicrosoftOpenIdConfigurationProvider>();
builder.Services.AddScoped<ISsoOAuthService, SsoOAuthService>();
builder.Services.AddHealthChecks();
builder.Services.AddInfrastructure(builder.Configuration, builder.Environment.IsDevelopment());

// ================== Rate Limiting ==================
// Protege contra DoS e brute-force attacks
builder.Services.AddMemoryCache();
builder.Services.Configure<IpRateLimitOptions>(
    builder.Configuration.GetSection("IpRateLimiting"));
builder.Services.Configure<ClientRateLimitOptions>(
    builder.Configuration.GetSection("ClientRateLimiting"));
builder.Services.AddInMemoryRateLimiting();
builder.Services.AddSingleton<IRateLimitConfiguration, RateLimitConfiguration>();
// ===================================================

var allowedOrigins = builder.Configuration["AllowedOrigins"]?.Split(',') ?? ["http://localhost:3000", "http://localhost:5173"];
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .WithExposedHeaders("Content-Disposition", "Content-Type");
    });
});

var app = builder.Build();
var hasWebRoot = Directory.Exists(app.Environment.WebRootPath);
var hasSpaEntryPoint = hasWebRoot && File.Exists(Path.Combine(app.Environment.WebRootPath, "index.html"));

app.UseMiddleware<ExceptionHandlingMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (hasWebRoot)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}

app.UseCors();
app.UseHttpsRedirection();
app.UseIpRateLimiting();  // ⬅️ Rate limiting middleware (antes de auth)
app.UseAuthentication();
app.UseMiddleware<CondominiumAccessGuardMiddleware>();
app.UseAuthorization();
app.MapControllers();
app.MapHealthChecks("/health");
if (hasSpaEntryPoint)
{
    app.MapFallbackToFile("{*path:nonfile}", "index.html");
}

app.Run();

public partial class Program { }
