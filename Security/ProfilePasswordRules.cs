using System.Text;

namespace QMSApplication.Security;

public static class ProfilePasswordRules
{
    public const int MinLength = 11;
    public const int MaxLength = 128;
    public const string CompositionPattern = @"(?=[\s\S]*\p{Lu})(?=[\s\S]*\p{Ll})(?=[\s\S]*[\p{P}\p{S}])[\s\S]*";
    public const string Error = "Use 11 to 128 characters, including an uppercase letter, a lowercase letter, and a special character (such as !, @, or #).";

    public static bool IsValid(string? password)
    {
        if (password is null || password.Length is < MinLength or > MaxLength ||
            password.Contains('\r') || password.Contains('\n'))
            return false;

        var upper = false;
        var lower = false;
        var special = false;
        foreach (var character in password.EnumerateRunes())
        {
            upper |= Rune.IsUpper(character);
            lower |= Rune.IsLower(character);
            special |= Rune.IsPunctuation(character) || Rune.IsSymbol(character);
        }

        return upper && lower && special;
    }
}
