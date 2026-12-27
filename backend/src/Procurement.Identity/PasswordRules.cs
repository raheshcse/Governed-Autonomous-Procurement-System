using Microsoft.AspNetCore.Identity;

namespace Procurement.Identity;

/// <summary>What Identity's own rules (length, kinds of characters) do not cover: an upper limit, and passwords made from the account name.</summary>
public sealed class PasswordRules : IPasswordValidator<HumanUser>
{
    public const int MinLength = 12;

    /// <summary>Hashing is slow on purpose. Without a limit, a very long "password" would be a cheap way to keep the server busy.</summary>
    public const int MaxLength = 128;

    public Task<IdentityResult> ValidateAsync(UserManager<HumanUser> manager, HumanUser user, string? password)
    {
        var errors = new List<IdentityError>();
        if (password is { Length: > MaxLength })
        {
            errors.Add(new IdentityError { Code = "PasswordTooLong", Description = $"Passwords must be at most {MaxLength} characters." });
        }

        var name = (user.Email ?? string.Empty).Split('@')[0];
        if (password is not null && name.Length >= 4 && password.Contains(name, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(new IdentityError { Code = "PasswordContainsName", Description = "Passwords must not contain the account name." });
        }

        return Task.FromResult(errors.Count == 0 ? IdentityResult.Success : IdentityResult.Failed([.. errors]));
    }
}
