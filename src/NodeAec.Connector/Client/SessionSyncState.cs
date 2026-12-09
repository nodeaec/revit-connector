using System;
using System.Threading;

namespace NodeAec.Connector.Client;

/// <summary>
/// Tracks, in memory for the current Revit process, whether a master entitlements sync
/// (<c>POST /account/entitlements/lease</c>) has completed successfully in this session.
/// <para>
/// Until a master sync succeeds in the current session, the local <c>entitlements.lease</c>
/// on disk may be from an earlier session and is therefore non-authoritative for installed
/// plugins absent from it.
/// </para>
/// </summary>
internal static class SessionSyncState
{
    private static int _syncedInSession;

    /// <summary>
    /// Raised when a master entitlements sync completes successfully in this Revit session.
    /// Subscribers (e.g. an already-open <c>ConnectorWindow</c>) must marshal UI work to
    /// their dispatcher; exceptions thrown by handlers are isolated.
    /// </summary>
    internal static event Action? MasterSyncCompleted;

    /// <summary>
    /// <c>true</c> when at least one master entitlements sync succeeded in this Revit session
    /// (and the session has not been cleared or marked expired since).
    /// </summary>
    internal static bool HasSyncedInSession => Volatile.Read(ref _syncedInSession) == 1;

    /// <summary>
    /// Marks the current Revit session as having an authoritative master lease and notifies
    /// any open UI listeners.
    /// </summary>
    internal static void MarkMasterSyncSucceeded()
    {
        Interlocked.Exchange(ref _syncedInSession, 1);
        Action? handlers = MasterSyncCompleted;
        if (handlers == null)
        {
            return;
        }

        foreach (Delegate d in handlers.GetInvocationList())
        {
            try
            {
                ((Action)d)();
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Resets the in-memory sync flag (e.g. on sign-out, session expiration, add-in reload,
    /// or between headless unit tests).
    /// </summary>
    internal static void Reset()
    {
        Interlocked.Exchange(ref _syncedInSession, 0);
    }
}
