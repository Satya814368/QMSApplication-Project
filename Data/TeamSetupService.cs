namespace QMSApplication.Data;

public static class TeamSetupService
{
    public static string Role(string? role) => role?.Trim().ToLowerInvariant() switch
    {
        "admin" => "Admin", "manager" => "Manager",
        "tl" or "teamlead" or "team lead" or "team lead (tl)" => "Team Lead",
        "member" or "user" => "User", _ => "Guest"
    };
}
