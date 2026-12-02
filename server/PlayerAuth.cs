using System.Security.Claims;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Locus.Server;

internal static class PlayerAuth
{
    internal const string Policy = "active-player";
    internal const string Scope = "locus.player";

    internal static bool ValidIssuer(string? issuer) =>
        !string.IsNullOrWhiteSpace(issuer) && Encoding.UTF8.GetByteCount(issuer) <= 512 &&
        Uri.TryCreate(issuer, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0;

    internal static bool ValidSubject(string? subject) =>
        !string.IsNullOrEmpty(subject) && subject.Length <= 255 &&
        subject.All(c => c >= 0x21 && c <= 0x7e);

    internal static void Configure(WebApplicationBuilder builder)
    {
        var issuer = builder.Configuration["Auth:Issuer"];
        var audience = builder.Configuration["Auth:Audience"];
        var enabled = issuer is not null || audience is not null;
        var maximumLifetime=builder.Configuration.GetValue<int?>("Auth:MaxAccessTokenSeconds");
        var requireEmail=builder.Configuration.GetValue<bool>("Auth:RequireVerifiedEmail");
        if(maximumLifetime is <30 or >600||(!enabled&&(maximumLifetime.HasValue||requireEmail)))
            throw new InvalidOperationException("Invalid production access-token policy.");
        if (enabled && (!ValidIssuer(issuer) ||
            string.IsNullOrWhiteSpace(audience) || audience.Length > 256 ||
            audience.Any(char.IsWhiteSpace)))
            throw new InvalidOperationException("Auth requires an HTTPS issuer and an explicit API audience.");

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.IncludeErrorDetails = false;
                options.SaveToken = false;
                options.RequireHttpsMetadata = true;
                if (!enabled)
                {
                    // Read-only private development without an issuer. Never
                    // accept a token or contact metadata in this mode.
                    options.Events.OnMessageReceived = context =>
                    {
                        context.NoResult();
                        return Task.CompletedTask;
                    };
                    return;
                }
                options.Authority = issuer;
                options.Audience = audience;
                options.BackchannelTimeout = TimeSpan.FromSeconds(10);
                if(maximumLifetime is int seconds)
                    options.Events.OnTokenValidated=context=>
                    {
                        if(context.Principal is not ClaimsPrincipal principal||!BoundedLifetime(principal,seconds))
                            context.Fail("Unexpected access-token lifetime.");
                        return Task.CompletedTask;
                    };
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = issuer,
                    // Do not implicitly trust a different issuer advertised by discovery.
                    IssuerValidator = (value, _, _) => string.Equals(value, issuer, StringComparison.Ordinal)
                        ? value : throw new SecurityTokenInvalidIssuerException("Unexpected issuer."),
                    ValidateAudience = true,
                    ValidAudience = audience,
                    IgnoreTrailingSlashWhenValidatingAudience = false,
                    RequireSignedTokens = true,
                    ValidateIssuerSigningKey = true,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    ValidTypes = ["at+jwt", "application/at+jwt"],
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    ClockSkew = TimeSpan.FromSeconds(30)
                };
            });

        var policy = new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .AddRequirements(new ActivePlayerRequirement())
            .Build();
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("signed-account",p=>p.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme).RequireAuthenticatedUser())
            .AddPolicy(Policy, policy)
            .SetDefaultPolicy(policy)
            .SetFallbackPolicy(policy);
        builder.Services.AddScoped<CurrentPlayer>();
        builder.Services.AddScoped<IAuthorizationHandler, ActivePlayerHandler>();
    }

    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/me", (CurrentPlayer player,ServiceMode mode) =>
            Results.Ok((player.Value ?? throw new InvalidOperationException("Missing authorized player."))
                with { ServiceMode=mode.Name }))
            .RequireAuthorization(Policy);
    }

    private static string? Single(ClaimsPrincipal p,string name)
    {
        using var claims=p.FindAll(name).GetEnumerator();
        if(!claims.MoveNext())return null;
        var value=claims.Current.Value;return claims.MoveNext()?null:value;
    }

    private static bool BoundedLifetime(ClaimsPrincipal principal,int maximum)
    {
        // A provider configuration regression must not silently extend the
        // access-token revocation window. No external introspection per call.
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return long.TryParse(Single(principal,"iat"),NumberStyles.None,CultureInfo.InvariantCulture,out var issued)
            && long.TryParse(Single(principal,"exp"),NumberStyles.None,CultureInfo.InvariantCulture,out var expires)
            && issued>0&&issued<=now+30&&expires>issued&&expires-issued<=maximum;
    }

    internal static bool VerifiedEmail(ClaimsPrincipal principal)
    {
        var claims=principal.FindAll("email_verified").ToArray();
        return claims.Length==1&&claims[0].ValueType==ClaimValueTypes.Boolean&&
            bool.TryParse(claims[0].Value,out var verified)&&verified;
    }

    // Inactive accounts may read their own status using the same signed
    // identity/scope checks, without gaining the active-player policy.
    internal static (string Issuer,string Subject)? Identity(ClaimsPrincipal user)
    {
        if(user.Identity?.IsAuthenticated!=true||user.HasClaim(c=>c.Type=="act"))return null;
        var issuer=Single(user,"iss");var subject=Single(user,"sub");var scope=Single(user,"scope");
        if(issuer is null||Encoding.UTF8.GetByteCount(issuer)>512||!ValidSubject(subject)||
            scope is null||!scope.Split(' ',StringSplitOptions.RemoveEmptyEntries).Contains(Scope,StringComparer.Ordinal))return null;
        return (issuer,subject!);
    }

    private sealed class ActivePlayerRequirement : IAuthorizationRequirement { }

    private sealed class ActivePlayerHandler(NpgsqlDataSource db, CurrentPlayer current,
        IHttpContextAccessor http,IConfiguration config) : AuthorizationHandler<ActivePlayerRequirement>
    {
        protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context,
            ActivePlayerRequirement requirement)
        {
            var identity=Identity(context.User);
            if(identity is null||
                (config.GetValue<bool>("Auth:RequireVerifiedEmail")&&!VerifiedEmail(context.User)))return;
            var (issuer,subject)=identity.Value;

            var request = http.HttpContext;
            if (request is null) return;
            // No positive cache: account disable/unlink is effective on the
            // next authorization decision even for an unexpired access token.
            await using var command = db.CreateCommand("""
                SELECT p.id, p.display_name, p.created_at
                FROM player_identities i JOIN players p ON p.id = i.player_id
                WHERE i.issuer = @issuer AND i.subject = @subject AND p.active
                """);
            command.Parameters.AddWithValue("issuer", issuer);
            command.Parameters.AddWithValue("subject", subject!);
            await using var row = await command.ExecuteReaderAsync(request.RequestAborted);
            if (!await row.ReadAsync(request.RequestAborted)) return;
            current.Value = new(row.GetGuid(0), row.GetString(1), row.GetDateTime(2));
            current.Issuer=issuer;current.Subject=subject;
            context.Succeed(requirement);
        }


    }
}

internal sealed record PlayerIdentity(Guid Id, string DisplayName, DateTime CreatedAt,string ServiceMode="online");
internal sealed class CurrentPlayer
{
    internal PlayerIdentity? Value { get; set; }
    internal string? Issuer { get; set; }
    internal string? Subject { get; set; }
}
