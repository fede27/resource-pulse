using TimeSloth.Common.Auth;

namespace TimeSloth.Ops;

/// <summary>
/// The author of what Ops writes: a machine, named as one.
/// </summary>
/// <remarks>
/// Same reasoning as the signal worker's <c>SystemUserAccessor</c>: leaving
/// <c>CreatedBy</c> blank, or borrowing the subject of the person running the
/// script, would make the audit trail lie about who wrote the demo dataset. It
/// reports <c>IsAuthenticated = false</c> because nothing here authenticated.
/// </remarks>
public sealed class OpsUserAccessor : ICurrentUserAccessor
{
    public const string SystemSub = "system:ops";

    public CurrentUser User { get; } = new(SystemSub, string.Empty, "TimeSloth Ops", new Dictionary<string, string>());

    public bool IsAuthenticated => false;

    public string? AuthenticationScheme => null;
}
