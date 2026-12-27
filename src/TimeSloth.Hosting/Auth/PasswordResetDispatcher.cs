using TimeSloth.Services.Identity.Login;

namespace TimeSloth.Hosting.Auth;

/// <summary>
/// Sends the password-reset mails the login page asked for, off the request path
/// (see <see cref="PasswordResetQueue"/> for why).
/// </summary>
public sealed class PasswordResetDispatcher(
    PasswordResetQueue queue,
    IServiceScopeFactory scopes,
    ILogger<PasswordResetDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var loginName in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                // The login service is transient over a typed HttpClient: one scope
                // per request keeps the handler rotation working.
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IZitadelLoginService>()
                    .SendPasswordResetAsync(loginName, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // One bad request must not end the loop: every later reset would be
                // accepted and silently never sent.
                logger.LogError(e, "A password-reset request could not be processed.");
            }
        }
    }
}
