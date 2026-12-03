using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace Ged.Api.Services;

public sealed class GedAuthentication
{
    private const string TenantClaim = "ged:tenant";
    private const string VersionClaim = "ged:account-version";
    private static readonly PasswordHasher<Account> Hasher = new();
    private readonly Dictionary<string, Account> accounts = new(StringComparer.OrdinalIgnoreCase);

    public GedAuthentication(IConfiguration config, bool development)
    {
        DemoEnabled = development && config.GetValue("Auth:DemoEnabled", false);
        foreach (var entry in config.GetSection("Auth:Accounts").GetChildren())
        {
            var name = entry["Username"]?.Trim();
            var hash = entry["PasswordHash"];
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || string.IsNullOrWhiteSpace(hash) ||
                !Guid.TryParse(entry["TenantId"], out var tenant) || tenant == Guid.Empty ||
                !accounts.TryAdd(name, new Account(name, tenant, hash)))
                throw new InvalidOperationException("Auth:Accounts contains an invalid or duplicate account.");
        }

        if (!DemoEnabled && accounts.Count == 0)
            throw new InvalidOperationException("Configure at least one account in Auth:Accounts.");
    }

    public bool DemoEnabled { get; }

    public static string HashPassword(string password)
    {
        if (password.Length is < 14 or > 256)
            throw new ArgumentException("Use uma senha de 14 a 256 caracteres.");
        return Hasher.HashPassword(new Account("", Guid.Empty, ""), password);
    }

    public Account? Verify(string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Length > 128 || string.IsNullOrEmpty(password) || password.Length > 256)
            return null;
        var account = accounts.GetValueOrDefault(username.Trim());
        var target = account ?? Dummy;
        try
        {
            var valid = Hasher.VerifyHashedPassword(target, target.PasswordHash, password) != PasswordVerificationResult.Failed;
            return valid ? account : null;
        }
        catch (FormatException) { return null; }
    }

    private static readonly Account Dummy = new("", Guid.Empty,
        HashPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))));

    public static ClaimsPrincipal Principal(Account account) => new(new ClaimsIdentity(
        [new(ClaimTypes.Name, account.Username), new(TenantClaim, account.TenantId.ToString()), new(VersionClaim, account.Version)],
        CookieAuthenticationDefaults.AuthenticationScheme));

    public Guid? Resolve(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is not { IsAuthenticated: true, Name: { } name } ||
            !accounts.TryGetValue(name, out var account) ||
            principal.FindFirstValue(VersionClaim) != account.Version ||
            principal.FindFirstValue(TenantClaim) != account.TenantId.ToString())
            return null;
        return account.TenantId;
    }

    public static void AddServices(WebApplicationBuilder builder, GedAuthentication auth)
    {
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
        {
            options.Cookie.Name = "Ged.Session";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
                ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = false;
            options.Events.OnValidatePrincipal = context =>
            {
                if (auth.Resolve(context.Principal) is null) context.RejectPrincipal();
                return Task.CompletedTask;
            };
        });
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("ged-login", _ => RateLimitPartition.GetTokenBucketLimiter("ged-login", _ =>
                new TokenBucketRateLimiterOptions { TokenLimit = 20, TokensPerPeriod = 10,
                    ReplenishmentPeriod = TimeSpan.FromMinutes(1), AutoReplenishment = true, QueueLimit = 0 }));
        });
    }

    public static void MapEndpoints(WebApplication app, GedAuthentication auth)
    {
        app.MapGet("/api/auth/session", (HttpContext ctx) => Results.Ok(new
        {
            demo = auth.DemoEnabled,
            username = ctx.User.Identity?.IsAuthenticated == true ? ctx.User.Identity.Name : null
        }));
        app.MapPost("/api/auth/login", async (LoginRequest request, HttpContext ctx) =>
        {
            var account = auth.Verify(request.Username, request.Password);
            if (account is null) return Results.Json(new { error = "Usuário ou senha inválidos." }, statusCode: 401);
            await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, Principal(account));
            return Results.Ok(new { demo = false, username = account.Username });
        }).RequireRateLimiting("ged-login");
        app.MapPost("/api/auth/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });
    }

    public sealed record Account(string Username, Guid TenantId, string PasswordHash)
    {
        public string Version { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PasswordHash)));
    }

    public sealed record LoginRequest(string? Username, string? Password);
}
