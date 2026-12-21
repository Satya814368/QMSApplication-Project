using System.Text.Json;
using QMSApplication.Models;

namespace QMSApplication.Security;

public sealed record PendingProfileChange(
    Guid Id, long UserId, Guid Version, Guid Stamp, DateTimeOffset ExpiresAt, ProfileIdentityEdit Details)
{
    private const string SessionKey = "PendingProfileChange";

    public static void Store(ISession session, PortalUser user, ProfileIdentityEdit details)
    {
        var draft = new PendingProfileChange(Guid.NewGuid(), user.Id, user.Version, user.SecurityStamp,
            DateTimeOffset.UtcNow.AddMinutes(10), details);
        session.SetString(SessionKey, JsonSerializer.Serialize(draft));
    }

    public static PendingProfileChange? Get(ISession session, PortalUser user)
    {
        var json = session.GetString(SessionKey);
        if (json == null) return null;
        var draft = JsonSerializer.Deserialize<PendingProfileChange>(json);
        if (draft == null || draft.ExpiresAt <= DateTimeOffset.UtcNow || draft.UserId != user.Id ||
            draft.Version != user.Version || draft.Stamp != user.SecurityStamp)
        {
            Clear(session);
            return null;
        }
        return draft;
    }

    public static void Clear(ISession session) => session.Remove(SessionKey);
}
