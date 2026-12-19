namespace Wubble.Api.Users;

public sealed class UserAvatar
{
    public Guid UserId
    {
        get; set;
    }
    public byte[] Content { get; set; } = [];
}
