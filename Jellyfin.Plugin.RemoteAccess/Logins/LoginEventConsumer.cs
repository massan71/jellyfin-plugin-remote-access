using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Events.Authentication;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Logins;

/// <summary>Receives Jellyfin's "login succeeded" event and passes it to <see cref="LoginGuard"/>.</summary>
public class LoginEventConsumer : IEventConsumer<AuthenticationResultEventArgs>
{
    private readonly LoginGuard _guard;
    private readonly ILogger<LoginEventConsumer> _logger;

    public LoginEventConsumer(LoginGuard guard, ILogger<LoginEventConsumer> logger)
    {
        _guard = guard;
        _logger = logger;
    }

    public async Task OnEvent(AuthenticationResultEventArgs eventArgs)
    {
        try
        {
            await _guard.OnLoginAsync(eventArgs).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Login check failed");
        }
    }
}
