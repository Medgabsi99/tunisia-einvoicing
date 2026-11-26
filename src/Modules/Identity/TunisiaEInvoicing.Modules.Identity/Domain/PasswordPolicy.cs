namespace TunisiaEInvoicing.Modules.Identity.Domain;

using System;

internal static class PasswordPolicy
{
    public const int MinLength = 8;
    public const int MaxLength = 128;

    public static bool IsValid(string? password, out string? errorMessage)
    {
        if (string.IsNullOrEmpty(password))
        {
            errorMessage = "Password cannot be empty.";
            return false;
        }

        if (password.Length < MinLength)
        {
            errorMessage = $"Password must be at least {MinLength} characters long.";
            return false;
        }

        if (password.Length > MaxLength)
        {
            errorMessage = $"Password cannot exceed {MaxLength} characters.";
            return false;
        }

        var hasUpper = false;
        var hasLower = false;
        var hasDigit = false;
        var hasSpecial = false;

        foreach (var ch in password)
        {
            if (char.IsUpper(ch)) hasUpper = true;
            else if (char.IsLower(ch)) hasLower = true;
            else if (char.IsDigit(ch)) hasDigit = true;
            else if (!char.IsLetterOrDigit(ch)) hasSpecial = true;
        }

        if (!hasUpper || !hasLower || !hasDigit || !hasSpecial)
        {
            errorMessage = "Password must contain at least one uppercase letter, one lowercase letter, one digit, and one non-alphanumeric character.";
            return false;
        }

        errorMessage = null;
        return true;
    }

    public static void Validate(string? password)
    {
        if (!IsValid(password, out var error))
        {
            throw new ArgumentException(error, nameof(password));
        }
    }
}
