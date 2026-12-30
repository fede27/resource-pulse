namespace TimeSloth.Common.Results;

/// <summary>
/// The refusals a client can tell apart (ADR-0037): a stable name for WHICH rule
/// said no, so the client can branch on it and say it in the user's language.
/// </summary>
/// <remarks>
/// <para>
/// A code travels as the ProblemDetails <c>type</c>,
/// <c>urn:timesloth:problem:{slug}</c>, next to an <c>args</c> extension that
/// carries the PIECES of the refusal (a level, a count, a date) in their wire
/// format — never a sentence. The English <c>detail</c> stays, for logs and as
/// the fallback of a client that does not know the code yet.
/// </para>
/// <para>
/// The enum is the catalogue: the OpenAPI document exports it as a string enum of
/// slugs, the SPA's generated client turns it into a type, and the locales are
/// keyed by it — so a code added here without a translation does not compile on
/// the client. Rename a member and its slug changes with it: that is a breaking
/// change of the contract, not a refactoring.
/// </para>
/// <para>
/// A code is optional. An error without one is rendered as before, and is
/// converted when a client needs to tell it apart — not in bulk.
/// </para>
/// </remarks>
public enum ProblemCode
{
    /// <summary>I6: Hard on a root whose commitment level the policy does not count as hard.
    /// Args: <c>level</c> (CommitmentLevel or null), <c>required</c> (CommitmentLevel[]).</summary>
    HardRequiresCommitment,

    /// <summary>A commitment downgrade across the I6 threshold would demote Hard coverage
    /// and was not confirmed. Args: <c>from</c>, <c>to</c> (CommitmentLevel), <c>count</c>.</summary>
    CommitmentDowngradeDemotesHard,

    // ── The plan (envelope) ─────────────────────────────────────────────────

    /// <summary>I4: the root project is closed or cancelled and its plan no longer changes.
    /// Args: <c>project</c> (name), <c>status</c> (ProjectStatus).</summary>
    ProjectRootClosed,

    /// <summary>I3: the person is inactive and cannot be given coverage. Args: <c>resource</c> (name).</summary>
    ResourceInactive,

    /// <summary>An edge would follow its node, and the node has no planned date on that side
    /// (ADR-0035 §2). Args: <c>node</c> (name), <c>edge</c> (BoundaryEdge).</summary>
    NodeHasNoPlannedDate,

    /// <summary>A node move would clear a planned date that boundaries follow (ADR-0035 §5).
    /// Args: <c>node</c> (name), <c>edge</c> (BoundaryEdge), <c>count</c> (boundaries).</summary>
    PlannedDateFollowed,

    /// <summary>Following its node's dates would invert a block — the node shrank past the
    /// block's pinned edge (ADR-0035 §5; also after a retarget). Nothing is auto-shortened.
    /// Args: <c>node</c> (name), <c>resource</c> (name), <c>from</c>, <c>to</c> (the block's dates).</summary>
    FollowWouldInvertCoverage,

    /// <summary>The person has no capacity in the window, so hours cannot become a percent.
    /// Args: <c>resource</c> (name), <c>from</c>, <c>to</c>.</summary>
    ZeroCapacityInWindow,

    /// <summary>The hours asked resolve above the percent ceiling in that window.
    /// Args: <c>percent</c> (resolved), <c>cap</c>.</summary>
    HoursAbovePercentCap,

    /// <summary>A demand that still has coverage cannot be deleted. Args: <c>count</c> (coverages).</summary>
    DemandHasCoverage,

    // ── The anagrafica ──────────────────────────────────────────────────────

    /// <summary>Boundaries follow this node's planned dates, so moving them is a plan mutation
    /// (replanNode / moveSubtree), not an anagrafica edit. Args: <c>count</c> (boundaries),
    /// <c>operation</c> ("replan" | "rollUp").</summary>
    NodeHasFollowers,

    /// <summary>A node still carries structure or plan and cannot be deleted. Checked in order —
    /// children first, then the plan, then imposed dates — and the args carry only the counts of the
    /// check that refused: <c>node</c> (name) plus <c>children</c>; or <c>demands</c> and
    /// <c>coverages</c>; or <c>constraints</c>.</summary>
    NodeInUse,

    /// <summary>A role still named by people or demands cannot be deleted.
    /// Args: <c>role</c> (name), <c>resources</c>, <c>demands</c> (counts).</summary>
    RoleInUse,

    /// <summary>A team that still has members cannot be deleted. Args: <c>team</c> (name), <c>resources</c> (count).</summary>
    TeamInUse,

    // ── Sign-in (ADR-0031) ──────────────────────────────────────────────────

    /// <summary>The identity provider refused a new password. Args: <c>reason</c>
    /// ("tooShort" | "tooLong" | "uppercase" | "lowercase" | "number" | "symbol" | "other").</summary>
    PasswordRejected,

    /// <summary>The reset link cannot be used: expired, already spent, replaced by a newer one,
    /// or never valid. One code for all of them — which one it was would tell a stranger
    /// whether the account exists. No args.</summary>
    PasswordResetLinkInvalid,

    /// <summary>The credentials were refused. One code whether the user is unknown or the password
    /// wrong: telling them apart is an enumeration oracle. No args.</summary>
    InvalidCredentials,

    /// <summary>Too many failed attempts locked the account — the one deliberate exception to the
    /// single sentence above. No args.</summary>
    AccountLocked,

    /// <summary>The authorization request, or the step in between, is no longer usable: the sign-in
    /// starts again from the application. No args.</summary>
    SignInExpired,

    /// <summary>Google sign-in is not configured, or the login policy forbids external providers. No args.</summary>
    GoogleSignInUnavailable,

    /// <summary>Google did not vouch for the address, so it can neither match nor create an account. No args.</summary>
    GoogleEmailNotVerified,

    /// <summary>No account matches this Google identity and the provider's options do not let one be
    /// created. No args.</summary>
    GoogleAccountUnknown,

    /// <summary>The address already belongs to an account that cannot be linked from here: linking is
    /// off, the account has no password to prove, or more than one matches. Args: <c>email</c>.</summary>
    GoogleAccountNotLinkable,

    // ── Who is in the tenant (ADR-0042) ─────────────────────────────────────

    /// <summary>No free seat: members and pending invites fill the tenant's limit.
    /// Args: <c>used</c>, <c>max</c>.</summary>
    SeatLimitReached,

    /// <summary>The address already has a membership in this tenant. Args: <c>membershipId</c>,
    /// <c>pending</c> (true for an invite nobody has accepted yet), <c>name</c>.</summary>
    MembershipExists,

    /// <summary>The address cannot be invited. It does not say why: the reason would be another
    /// tenant's business. Args: <c>email</c>.</summary>
    InviteAddressRefused,

    /// <summary>The person is already linked to another member. Args: <c>person</c> (name).</summary>
    PersonAlreadyLinked,

    /// <summary>The change would leave the tenant without an Owner. No args.</summary>
    LastOwnerRequired,

    /// <summary>The invite was accepted in the meantime: it is a member now, and can no longer be
    /// mailed again or corrected. Args: <c>email</c>.</summary>
    InviteAlreadyAccepted,

    /// <summary>Too many invitation mails asked for in a day. Args: <c>max</c>.</summary>
    InvitationMailLimitReached,

    // ── The invitation link (ADR-0042) ──────────────────────────────────────

    /// <summary>The link was withdrawn, replaced by a newer one, or never valid. No args.</summary>
    InvitationLinkInvalid,

    /// <summary>The link is too old; the invite behind it still stands.
    /// Args: <c>organization</c>, <c>email</c>.</summary>
    InvitationLinkExpired,

    /// <summary>Somebody already signed in with this invite. Args: <c>organization</c>, <c>email</c>.</summary>
    InvitationLinkUsed,

    /// <summary>The invited address already has an account, so none can be created: sign in with it.
    /// Args: <c>email</c>.</summary>
    InvitationAccountExists,

    /// <summary>Google answered for an address other than the invited one.
    /// Args: <c>invited</c>, <c>used</c>.</summary>
    InvitationAddressMismatch,
}

public static class ProblemCodes
{
    public const string TypePrefix = "urn:timesloth:problem:";

    /// <summary>The wire name of a code: its member name in kebab case.</summary>
    public static string Slug(ProblemCode code)
    {
        var name = code.ToString();
        var slug = new System.Text.StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0) slug.Append('-');
                slug.Append(char.ToLowerInvariant(c));
            }
            else slug.Append(c);
        }
        return slug.ToString();
    }

    /// <summary>The ProblemDetails <c>type</c> a code travels as.</summary>
    public static string TypeOf(ProblemCode code) => TypePrefix + Slug(code);
}
