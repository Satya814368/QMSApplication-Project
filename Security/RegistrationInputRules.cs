using System.Text.RegularExpressions;

namespace QMSApplication.Security;

public static class RegistrationInputRules
{
    public const string MobilePattern = @"[0-9]{10}";
    public const string MobileError = "Enter a valid phone number";
    public const int PasswordMinLength = 10;
    public const int PasswordMaxLength = 128;
    public const string PasswordPattern = @"(?=.*[A-Z])(?=.*[a-z])(?=.*[0-9])(?=.*[^A-Za-z0-9])[!-~]{10,128}";
    public const string PasswordError = "Create a strong password including an uppercase letter, a lowercase letter, a digit, and a special character. Do not use spaces.";

    public static string? Validate(string? mobile, string? password)
    {
        if (!Regex.IsMatch(mobile ?? "", @"\A" + MobilePattern + @"\z")) return MobileError;
        if (!Regex.IsMatch(password ?? "", @"\A" + PasswordPattern + @"\z")) return PasswordError;
        return null;
    }
}
