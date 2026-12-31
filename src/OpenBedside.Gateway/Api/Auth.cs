using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace OpenBedside.Gateway;

/// <summary>
/// Role-based access. Reading is open (it is a monitoring screen); every action that changes clinical or
/// interface state needs a signed-in user whose role allows it, and the user's name goes into the audit trail.
/// The demo signs in by picking a persona — swap <see cref="DemoUsers"/> for OIDC/LDAP in a real deployment;
/// the policies stay the same.
/// </summary>
public static class Auth
{
    public const string Nurse = "Nurse", Physician = "Physician", Biomed = "Biomed";

    public static class Policy
    {
        public const string Acknowledge = "acknowledge-alarms";
        public const string Chart = "validate-chart";
        public const string Limits = "change-alarm-limits";
        public const string Interfaces = "operate-interfaces";
    }

    public sealed record DemoUser(string Id, string Name, string Role, string Title);

    public static readonly DemoUser[] DemoUsers =
    [
        new("nurse", "Aylin Kaya", Nurse, "ICU nurse"),
        new("physician", "Dr. Deniz Aras", Physician, "Intensivist"),
        new("biomed", "Emre Yıldız", Biomed, "Clinical engineer"),
    ];

    /// <summary>What each role may do — shown in the UI and enforced by the policies below.</summary>
    public static readonly Dictionary<string, string[]> Permissions = new()
    {
        [Policy.Acknowledge] = [Nurse, Physician],
        [Policy.Chart] = [Nurse, Physician],
        [Policy.Limits] = [Physician],
        [Policy.Interfaces] = [Biomed],
    };

    public static void AddOpenBedsideAuth(this IServiceCollection services)
    {
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.Cookie.Name = "openbedside";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict; // no cross-site requests carry the session (CSRF)
            o.SlidingExpiration = true;
            o.ExpireTimeSpan = TimeSpan.FromHours(12); // one shift
            // an API answers 401/403, it doesn't redirect to a login page
            o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
        });
        var builder = services.AddAuthorizationBuilder();
        foreach (var (policy, roles) in Permissions) builder.AddPolicy(policy, p => p.RequireRole(roles));
    }

    public static object Me(ClaimsPrincipal u) => u.Identity?.IsAuthenticated == true
        ? new
        {
            signedIn = true,
            name = u.Identity.Name,
            role = u.FindFirstValue(ClaimTypes.Role),
            title = u.FindFirstValue("title"),
            can = Permissions.Where(p => p.Value.Any(u.IsInRole)).Select(p => p.Key),
        }
        : new { signedIn = false, name = (string?)null, role = (string?)null, title = (string?)null, can = Enumerable.Empty<string>() };

    public static void MapAuth(this IEndpointRouteBuilder api)
    {
        api.MapGet("/auth/users", () => DemoUsers.Select(u => new
        {
            u.Id, u.Name, u.Role, u.Title,
            can = Permissions.Where(p => p.Value.Contains(u.Role)).Select(p => p.Key),
        }));
        api.MapGet("/auth/me", (HttpContext http) => Me(http.User));
        api.MapPost("/auth/login/{id}", async (string id, HttpContext http, AuditLog audit) =>
        {
            if (DemoUsers.FirstOrDefault(u => u.Id == id) is not { } user) return Results.NotFound();
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, user.Name), new Claim(ClaimTypes.Role, user.Role), new Claim("title", user.Title)],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            audit.Add(user.Name, "Signed in", null, $"{user.Title} ({user.Role})");
            return Results.Ok(Me(new ClaimsPrincipal(identity)));
        });
        api.MapPost("/auth/logout", async (HttpContext http, AuditLog audit) =>
        {
            if (http.User.Identity?.Name is { } name) audit.Add(name, "Signed out", null, "");
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });
    }
}
