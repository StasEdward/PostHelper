using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

/// <summary>
/// Single-user password protection: one password from configuration (Auth:Password),
/// a login page, a long-lived cookie, and a rate limit on login attempts.
/// Every page, static file and API call requires the cookie, except the login page itself.
/// </summary>
public static class Auth
{
    private const string LoginRateLimit = "login";
    private const string StampClaim = "pwd_stamp";
    private const int MinPasswordLength = 12;

    public static void AddPasswordAuth(this WebApplicationBuilder builder)
    {
        var password = builder.Configuration["Auth:Password"];
        if (string.IsNullOrWhiteSpace(password) || password.Length < MinPasswordLength)
            throw new InvalidOperationException(
                $"Auth:Password is not set or shorter than {MinPasswordLength} characters. " +
                "Set the Auth__Password environment variable or add it to appsettings.Local.json.");

        // Changing the password changes the stamp, which signs out every existing session.
        var stamp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("posthelper-session:" + password)));

        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "posthelper_auth";
                o.Cookie.HttpOnly = true;
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.ExpireTimeSpan = TimeSpan.FromDays(30);
                o.SlidingExpiration = true;

                o.Events.OnRedirectToLogin = ctx =>
                {
                    // API calls get a plain 401; pages are sent to the login form (relative URL, proxy-safe).
                    if (ctx.Request.Path.StartsWithSegments("/api"))
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    else
                        ctx.Response.Redirect("/login");
                    return Task.CompletedTask;
                };
                o.Events.OnValidatePrincipal = async ctx =>
                {
                    if (ctx.Principal?.FindFirst(StampClaim)?.Value != stamp)
                    {
                        ctx.RejectPrincipal();
                        await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    }
                };
            });

        // Everything requires a signed-in user unless an endpoint opts out with AllowAnonymous.
        builder.Services.AddAuthorization(o =>
            o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        // 5 login attempts per 5 minutes per client IP. Behind a reverse proxy all clients share
        // the proxy's IP, so this becomes a global limit, which is still fine for a single user.
        builder.Services.AddRateLimiter(o =>
        {
            o.AddPolicy(LoginRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 5,
                    Window = TimeSpan.FromMinutes(5),
                    QueueLimit = 0
                }));
            o.OnRejected = (ctx, _) =>
            {
                ctx.HttpContext.Response.StatusCode = StatusCodes.Status303SeeOther;
                ctx.HttpContext.Response.Headers.Location = "/login?e=limit";
                return ValueTask.CompletedTask;
            };
        });

        builder.Services.AddSingleton(new PasswordChecker(password, stamp));
    }

    public static void UsePasswordAuth(this WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["X-Frame-Options"] = "DENY";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            // Never serve protected pages from the browser cache (e.g. after signing out).
            ctx.Response.Headers.CacheControl = "no-store";
            await next();
        });

        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();

        app.MapGet("/login", (HttpContext ctx, string? e) =>
        {
            if (ctx.User.Identity?.IsAuthenticated == true)
                return Results.Redirect("/");

            var message = e switch
            {
                "bad" => "Wrong password.",
                "limit" => "Too many attempts. Wait 5 minutes and try again.",
                _ => ""
            };
            return Results.Content(LoginPage.Replace("{{error}}", message), "text/html; charset=utf-8");
        }).AllowAnonymous();

        app.MapPost("/login", async (HttpContext ctx, PasswordChecker checker) =>
        {
            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            if (!checker.Matches(form["password"].ToString()))
                return Results.Redirect("/login?e=bad");

            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "owner"), new Claim(StampClaim, checker.Stamp)],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });
            return Results.Redirect("/");
        }).AllowAnonymous().RequireRateLimiting(LoginRateLimit);

        app.MapPost("/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/login");
        });
    }

    private const string LoginPage = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex, nofollow">
        <title>Post Helper - sign in</title>
        <style>
          :root { --bg:#f6f7f9; --card:#fff; --text:#1d2129; --muted:#65676b; --accent:#1877f2; --border:#d8dce2; }
          @media (prefers-color-scheme: dark) {
            :root { --bg:#18191a; --card:#242526; --text:#e4e6eb; --muted:#9a9da3; --accent:#4599ff; --border:#3a3b3c; }
          }
          * { box-sizing: border-box; }
          body { margin:0; background:var(--bg); color:var(--text); font:15px/1.5 system-ui, sans-serif; }
          main { max-width:360px; margin:12vh auto 0; padding:0 16px; }
          h1 { font-size:22px; margin:0 0 16px; }
          .card { background:var(--card); border:1px solid var(--border); border-radius:10px; padding:16px; }
          label { display:block; font-weight:600; margin:0 0 6px; }
          input { width:100%; padding:10px; border:1px solid var(--border); border-radius:8px;
            background:var(--bg); color:var(--text); font:inherit; }
          button { margin-top:12px; width:100%; padding:9px 16px; border:0; border-radius:8px; background:var(--accent);
            color:#fff; font:inherit; font-weight:600; cursor:pointer; }
          .error { color:#d93025; margin-top:10px; min-height:1.5em; }
        </style>
        </head>
        <body>
        <main>
          <h1>Post Helper</h1>
          <form class="card" method="post" action="/login">
            <label for="password">Password</label>
            <input id="password" name="password" type="password" autocomplete="current-password" required autofocus>
            <button type="submit">Sign in</button>
            <div class="error">{{error}}</div>
          </form>
        </main>
        </body>
        </html>
        """;
}

public sealed class PasswordChecker(string password, string stamp)
{
    private readonly byte[] _hash = SHA256.HashData(Encoding.UTF8.GetBytes(password));

    public string Stamp { get; } = stamp;

    /// <summary>Constant-time comparison of the submitted password with the configured one.</summary>
    public bool Matches(string candidate) =>
        CryptographicOperations.FixedTimeEquals(_hash, SHA256.HashData(Encoding.UTF8.GetBytes(candidate)));
}
