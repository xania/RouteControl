namespace RouteControl.Web;

public sealed record InvitationEmail(string Recipient, Uri Link);

public interface IInvitationEmailTransport
{
    Task<Uri?> SendAsync(InvitationEmail email, CancellationToken cancellationToken);
}

// Local delivery preview. It returns the link to the sending administrator for manual testing.
internal sealed class PreviewInvitationEmailTransport : IInvitationEmailTransport
{
    public Task<Uri?> SendAsync(InvitationEmail email, CancellationToken cancellationToken) =>
        Task.FromResult<Uri?>(email.Link);
}
