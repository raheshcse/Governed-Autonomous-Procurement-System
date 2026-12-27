using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Procurement.Identity;

public static class IdentityRegistration
{
    /// <summary>Accounts, password rules and sign-in, the same for the API and the operator tool.</summary>
    public static IServiceCollection AddHumanAccounts(this IServiceCollection services, Func<IServiceProvider, string> connectionString)
    {
        services.AddDbContext<HumanIdentityDbContext>((sp, o) => o.UseSqlite(connectionString(sp)));
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpContextAccessor();
        services.AddDataProtection().SetApplicationName("Procurement.Identity");
        services.AddOptions<KeyManagementOptions>().Configure<IServiceProvider>((o, sp) => IdentityKeys.Configure(o, sp.GetService<IConfiguration>(), sp.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance));
        services.AddIdentityCore<HumanUser>(o =>
            {
                o.User.RequireUniqueEmail = true;
                o.User.AllowedUserNameCharacters = string.Empty; // the user name IS the e-mail address, which may hold other characters (o'brien@...); the address itself is still checked
                o.Password.RequiredLength = PasswordRules.MinLength;
                (o.Password.RequireDigit, o.Password.RequireLowercase, o.Password.RequireUppercase, o.Password.RequireNonAlphanumeric) = (true, true, true, true);
                o.Password.RequiredUniqueChars = 6;
                o.Lockout.MaxFailedAccessAttempts = 5;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddUserStore<HumanUserStore>()
            .AddPasswordValidator<PasswordRules>()
            .AddTokenProvider<AuthenticatorTokenProvider<HumanUser>>(TokenOptions.DefaultAuthenticatorProvider);
        services.Configure<PasswordHasherOptions>(o => o.IterationCount = 210_000); // PBKDF2 with HMAC-SHA512. Older hashes are renewed at the next sign-in
        services.AddScoped<ActingParty>();
        services.AddScoped<SecurityEventLog>();
        services.AddScoped<SignInGuard>();
        services.AddScoped<AccountService>();
        services.AddScoped<SignInService>();
        services.AddScoped<IAccessScopes, DbAccessScopes>();
        services.TryAddSingleton(new SignInOptions());
        return services;
    }
}
