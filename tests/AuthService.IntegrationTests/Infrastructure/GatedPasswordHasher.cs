using AuthService.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Identity;

namespace AuthService.IntegrationTests.Infrastructure;

/// <summary>Holds one password check once it has been made, so a test can send other requests while a sign-in or reset is in progress.</summary>
internal sealed class GatedPasswordHasher : IPasswordHasher<User>
{
    private readonly PasswordHasher<User> _inner = new();
    private readonly ManualResetEventSlim _release = new();
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _armed;

    public Task Held => _held.Task;

    public void HoldNextVerification() => Volatile.Write(ref _armed, 1);

    public void Release() => _release.Set();

    public string HashPassword(User user, string password) => _inner.HashPassword(user, password);

    public PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword)
    {
        var result = _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
        if (Interlocked.Exchange(ref _armed, 0) == 1)
        {
            _held.SetResult();
            _release.Wait(TimeSpan.FromSeconds(30));
        }

        return result;
    }
}
