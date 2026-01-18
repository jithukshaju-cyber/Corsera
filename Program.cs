
using System.Collections.Concurrent;
using System.Net.Mime;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

// ------------------------------------------------------
// Services
// ------------------------------------------------------
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "TechHive User Management API",
        Version = "v1"
    });

    // Bearer “Authorize” button (for custom token middleware)
    var securityScheme = new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Description = "Enter **Bearer {token}** (include the word 'Bearer' and a space)",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer",
        BearerFormat = "Opaque"
    };
    c.AddSecurityDefinition("Bearer", securityScheme);

    var securityRequirement = new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            },
            Array.Empty<string>()
        }
    };
    c.AddSecurityRequirement(securityRequirement);
});

// Seed a demo token for quick testing.
// (You can move this to appsettings.json: "Auth": { "ValidTokens": [ "dev-token-123" ] })
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Auth:ValidTokens:0"] = "dev-token-123"
});

var app = builder.Build();

// ------------------------------------------------------
// Middleware pipeline (order matters):
// 1) Error-handling -> 2) Authentication -> 3) Logging -> 4) Endpoints
// ------------------------------------------------------
app.UseMiddleware<ErrorHandlingMiddleware>();
app.UseMiddleware<TokenAuthenticationMiddleware>();
app.UseMiddleware<RequestResponseLoggingMiddleware>();

// Swagger (Development)
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(o =>
    {
        o.SwaggerEndpoint("/swagger/v1/swagger.json", "TechHive API v1");
        o.DisplayRequestDuration();
    });
}

// ------------------------------------------------------
// Anonymous endpoints (bypass auth in middleware)
// ------------------------------------------------------
app.MapGet("/", () => "This is root");
app.MapGet("/health", () => Results.Ok(new { status = "Healthy", ts = DateTimeOffset.UtcNow }));

// TEST endpoint to raise an unhandled exception (remove after testing)
app.MapGet("/boom", () => { throw new Exception("Boom!"); });

// ------------------------------------------------------
// In-memory thread-safe store
// ------------------------------------------------------
var users = new ConcurrentDictionary<int, User>();
var nextId = 0; // use Interlocked.Increment

// Basic email regex for demo purposes
bool IsValidEmail(string email)
{
    if (string.IsNullOrWhiteSpace(email)) return false;
    var pattern = @"^[^@\s]+@[^@\s]+\.[^@\s]+$";
    return Regex.IsMatch(email, pattern, RegexOptions.IgnoreCase);
}

// Return null if valid, or an IResult (400 ValidationProblem) if invalid
IResult? ValidateUser(UserWriteDto dto)
{
    var problems = new Dictionary<string, string[]>();

    if (string.IsNullOrWhiteSpace(dto.Name))
        problems["name"] = new[] { "Name is required." };
    else if (dto.Name.Trim().Length < 2 || dto.Name.Trim().Length > 100)
        problems["name"] = new[] { "Name must be between 2 and 100 characters." };

    if (string.IsNullOrWhiteSpace(dto.Email))
        problems["email"] = new[] { "Email is required." };
    else if (!IsValidEmail(dto.Email.Trim()))
        problems["email"] = new[] { "Email is not valid." };

    return problems.Count == 0 ? null : Results.ValidationProblem(problems);
}

bool EmailExists(string email, int? excludeId = null)
{
    var normalized = email.Trim().ToLowerInvariant();
    return users.Values.Any(u =>
        u.Email.Trim().ToLowerInvariant() == normalized &&
        (!excludeId.HasValue || u.Id != excludeId.Value));
}

// ------------------------------------------------------
// Endpoints (secured by token middleware unless excluded)
// ------------------------------------------------------

// GET /users (paged)
app.MapGet("/users", (
    [FromQuery] int pageNumber = 1,
    [FromQuery] int pageSize = 20) =>
{
    if (pageNumber < 1) pageNumber = 1;
    if (pageSize < 1) pageSize = 20;
    const int MaxPageSize = 100;
    if (pageSize > MaxPageSize) pageSize = MaxPageSize;

    var ordered = users.Values
        .OrderBy(u => u.CreatedAt)
        .ThenBy(u => u.Id);

    var totalCount = ordered.Count();
    var page = ordered
        .Skip((pageNumber - 1) * pageSize)
        .Take(pageSize)
        .Select(u => new UserReadDto(u.Id, u.Name, u.Email, u.CreatedAt, u.UpdatedAt))
        .ToList();

    var result = new
    {
        pageNumber,
        pageSize,
        totalCount,
        totalPages = (int)Math.Ceiling(totalCount / (double)pageSize),
        data = page
    };

    return Results.Ok(result);
});

// GET /users/{id}
app.MapGet("/users/{id:int}", (int id) =>
{
    if (!users.TryGetValue(id, out var user))
        return Results.NotFound(new { error = $"User {id} not found." });

    return Results.Ok(new UserReadDto(user.Id, user.Name, user.Email, user.CreatedAt, user.UpdatedAt));
});

// POST /users
app.MapPost("/users", ([FromBody] UserWriteDto dto) =>
{
    var validation = ValidateUser(dto);
    if (validation is not null) return validation;

    if (EmailExists(dto.Email))
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            ["email"] = new[] { "Email already in use." }
        });

    var now = DateTimeOffset.UtcNow;
    var id = Interlocked.Increment(ref nextId);
    var user = new User
    {
        Id = id,
        Name = dto.Name.Trim(),
        Email = dto.Email.Trim(),
        CreatedAt = now,
        UpdatedAt = now
    };

    users[id] = user;

    var read = new UserReadDto(user.Id, user.Name, user.Email, user.CreatedAt, user.UpdatedAt);
    return Results.Created($"/users/{id}", read);
});

// PUT /users/{id}
app.MapPut("/users/{id:int}", (int id, [FromBody] UserWriteDto dto) =>
{
    var validation = ValidateUser(dto);
    if (validation is not null) return validation;

    if (!users.TryGetValue(id, out var existing))
        return Results.NotFound(new { error = $"User {id} not found." });

    if (EmailExists(dto.Email, excludeId: id))
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            ["email"] = new[] { "Email already in use by another user." }
        });

    existing.Name = dto.Name.Trim();
    existing.Email = dto.Email.Trim();
    existing.UpdatedAt = DateTimeOffset.UtcNow;

    var read = new UserReadDto(existing.Id, existing.Name, existing.Email, existing.CreatedAt, existing.UpdatedAt);
    return Results.Ok(read);
});

// DELETE /users/{id}
app.MapDelete("/users/{id:int}", (int id) =>
{
    if (!users.TryRemove(id, out _))
        return Results.NotFound(new { error = $"User {id} not found." });

    return Results.NoContent();
});

app.Run();

// ------------------------------------------------------
// Models / DTOs
// ------------------------------------------------------
record User
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

record UserWriteDto(string Name, string Email);
record UserReadDto(int Id, string Name, string Email, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

// ------------------------------------------------------
// Middlewares
// ------------------------------------------------------
public sealed class ErrorHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ErrorHandlingMiddleware> _logger;

    public ErrorHandlingMiddleware(RequestDelegate next, ILogger<ErrorHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception processing {Method} {Path}", context.Request.Method, context.Request.Path);

            context.Response.ContentType = MediaTypeNames.Application.Json;
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new { error = "Internal server error." });
        }
    }
}

public sealed class TokenAuthenticationMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<TokenAuthenticationMiddleware> _logger;
    private readonly HashSet<string> _validTokens;

    // Paths allowed without a token
    private static readonly PathString[] _anonymousPaths = new[]
    {
        new PathString("/"),
        new PathString("/health"),
        new PathString("/swagger"),
        new PathString("/swagger/index.html"),
        new PathString("/swagger/v1/swagger.json")
    };

    public TokenAuthenticationMiddleware(RequestDelegate next, ILogger<TokenAuthenticationMiddleware> logger, IConfiguration config)
    {
        _next = next;
        _logger = logger;
        _validTokens = config.GetSection("Auth:ValidTokens").Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>();
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Allow anonymous for health, root, swagger
        if (_anonymousPaths.Any(p => context.Request.Path.StartsWithSegments(p)))
        {
            await _next(context);
            return;
        }

        if (!context.Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Unauthorized: missing token." });
            return;
        }

        var value = authHeader.ToString();
        if (!value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Unauthorized: invalid scheme." });
            return;
        }

        var token = value["Bearer ".Length..].Trim();
        if (!_validTokens.Contains(token))
        {
            _logger.LogWarning("Invalid token used from {RemoteIp}", context.Connection.RemoteIpAddress?.ToString());
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Unauthorized: invalid token." });
            return;
        }

        await _next(context);
    }
}

public sealed class RequestResponseLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<RequestResponseLoggingMiddleware> _logger;

    public RequestResponseLoggingMiddleware(RequestDelegate next, ILogger<RequestResponseLoggingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var method = context.Request.Method;
        var path = context.Request.Path;
        var started = DateTimeOffset.UtcNow;

        await _next(context);

        var status = context.Response.StatusCode;
        var elapsedMs = (DateTimeOffset.UtcNow - started).TotalMilliseconds;
        _logger.LogInformation("{Method} {Path} -> {StatusCode} ({Elapsed:0.0} ms)", method, path, status, elapsedMs);
    }
}
