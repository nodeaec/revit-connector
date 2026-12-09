using System;
using NodeAec.Connector.Storage;

namespace NodeAec.Connector.Auth;

/// <summary>
/// Local account session state evaluated without network calls.
/// </summary>
public enum SessionState
{
    /// <summary>No saved session, or missing email/token.</summary>
    LoggedOut,

    /// <summary>Saved session with email and a non-expired token.</summary>
    Active,

    /// <summary>Saved session whose JWT <c>exp</c> claim has elapsed.</summary>
    Expired,
}

/// <summary>
/// Headless session check for command availability and UI state.
/// Reads only local storage, with no network calls, so it can run on the ribbon and in tests.
/// </summary>
public static class LoginRequirement
{
    /// <summary>
    /// Returns <c>true</c> only when a saved session exists with an email, a token, and
    /// a non-expired JWT <c>exp</c> claim.
    /// </summary>
    public static bool IsLoggedIn()
    {
        return GetSessionState() == SessionState.Active;
    }

    /// <summary>
    /// Returns the local <see cref="SessionState"/> (<see cref="SessionState.LoggedOut"/>,
    /// <see cref="SessionState.Active"/>, or <see cref="SessionState.Expired"/>), including
    /// persisted session-expiration markers left by background HTTP 401 rejections.
    /// </summary>
    public static SessionState GetSessionState()
    {
        return Evaluate(LeaseStorage.LoadSession(), DateTimeOffset.UtcNow, LeaseStorage.HasExpiredSessionMarker());
    }

    /// <summary>
    /// Classifies a loaded session purely from its fields, <paramref name="now"/>, and an
    /// optional persisted expired-session marker:
    /// active session with non-expired token ⇒ <see cref="SessionState.Active"/>;
    /// elapsed JWT <c>exp</c> or missing session with <paramref name="hasExpiredMarker"/> ⇒
    /// <see cref="SessionState.Expired"/>; otherwise <see cref="SessionState.LoggedOut"/>.
    /// </summary>
    /// <param name="session">Loaded session, or <c>null</c> when no session is saved.</param>
    /// <param name="now">Reference UTC instant (defaults to <see cref="DateTimeOffset.UtcNow"/>).</param>
    /// <param name="hasExpiredMarker">Whether a previous session was invalidated on disk (e.g. after a 401).</param>
    /// <returns>The classified local session state.</returns>
    internal static SessionState Evaluate(
        (string? Name, string? Email, string? Token)? session,
        DateTimeOffset? now = null,
        bool hasExpiredMarker = false)
    {
        if (!session.HasValue ||
            string.IsNullOrWhiteSpace(session.Value.Email) ||
            string.IsNullOrWhiteSpace(session.Value.Token))
        {
            return hasExpiredMarker ? SessionState.Expired : SessionState.LoggedOut;
        }

        if (LeaseStorage.IsSessionTokenExpired(session.Value.Token, now))
        {
            return SessionState.Expired;
        }

        return SessionState.Active;
    }

    /// <summary>
    /// Decides whether a loaded session counts as signed in: it must exist, carry a
    /// non-empty email and token, and not be expired. Pure, for headless testing.
    /// </summary>
    /// <param name="session">Loaded session, or null when no session is saved.</param>
    /// <returns><c>true</c> when an active session exists.</returns>
    internal static bool HasLoginEmail((string? Name, string? Email, string? Token)? session)
    {
        return Evaluate(session) == SessionState.Active;
    }
}
