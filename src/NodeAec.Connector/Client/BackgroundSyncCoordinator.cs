using System;
using System.Threading;
using System.Threading.Tasks;
using NodeAec.Connector.Auth;
using NodeAec.Connector.Diagnostics;
using NodeAec.Connector.Models;
using NodeAec.Connector.Storage;

namespace NodeAec.Connector.Client;

/// <summary>
/// Which background operation was executed during a single coordinator tick.
/// </summary>
internal enum BackgroundSyncAction
{
    /// <summary>Neither active session nor local lease was available — nothing sent.</summary>
    None,

    /// <summary>Ran the once-per-session master entitlements sync (valid session).</summary>
    MasterSync,

    /// <summary>Ran the periodic lease heartbeat renewal.</summary>
    Heartbeat,
}

/// <summary>
/// Orchestrates the automatic background sync cycle for one Revit session:
/// <list type="bullet">
/// <item>When a valid (non-expired) user session exists, runs <c>SyncMasterEntitlementsAsync</c>
/// at most once per Revit session so newly granted licenses arrive automatically without
/// hammering the account lease endpoint.</item>
/// <item>On subsequent ticks (or when no valid session exists), falls back to the periodic
/// <c>ValidateHeartbeatAsync</c> renewal of the existing local lease.</item>
/// </list>
/// All failures (offline, server error, rejected lease) are silent and preserve the existing
/// local lease intact; only sanitized fixed messages reach <see cref="ConnectorLog"/>.
/// </summary>
internal sealed class BackgroundSyncCoordinator
{
    private readonly Func<ConnectorApiClient> _clientFactory;
    private readonly Func<DateTimeOffset> _clock;
    private int _masterSyncAttempted;

    /// <summary>
    /// Creates a coordinator using default production dependencies.
    /// </summary>
    public BackgroundSyncCoordinator()
        : this(() => new ConnectorApiClient(), () => DateTimeOffset.UtcNow)
    {
    }

    /// <summary>
    /// Creates a coordinator with injectable API client factory and clock for headless tests.
    /// </summary>
    /// <param name="clientFactory">Factory producing a <see cref="ConnectorApiClient"/>.</param>
    /// <param name="clock">UTC clock used to evaluate session expiration.</param>
    internal BackgroundSyncCoordinator(Func<ConnectorApiClient> clientFactory, Func<DateTimeOffset>? clock = null)
    {
        _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Executes one background cycle (never throws). Safe to invoke from a thread-pool timer.
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>The action performed during this tick.</returns>
    public async Task<BackgroundSyncAction> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var session = LeaseStorage.LoadSession();
            SessionState sessionState = LoginRequirement.Evaluate(session, _clock(), LeaseStorage.HasExpiredSessionMarker());

            // At most once per Revit session, when the local user session is still valid,
            // run a full master sync so licenses granted after the previous lease arrive automatically.
            if (sessionState == SessionState.Active &&
                Interlocked.CompareExchange(ref _masterSyncAttempted, 1, 0) == 0)
            {
                var client = _clientFactory();
                SyncResult sync = await client.SyncMasterEntitlementsAsync(session!.Value.Token!, cancellationToken)
                    .ConfigureAwait(false);
                LogMasterSyncOutcome(sync);
                return BackgroundSyncAction.MasterSync;
            }

            string? leaseToken = LeaseStorage.LoadMasterLease();
            if (string.IsNullOrWhiteSpace(leaseToken))
            {
                return BackgroundSyncAction.None;
            }

            var heartbeatClient = _clientFactory();
            SyncResult heartbeat = await heartbeatClient.ValidateHeartbeatAsync(leaseToken, cancellationToken)
                .ConfigureAwait(false);
            string? warning = HeartbeatLog.WarningMessage(heartbeat);
            if (warning != null)
            {
                ConnectorLog.Write("WARN", warning);
            }

            return BackgroundSyncAction.Heartbeat;
        }
        catch (Exception ex)
        {
            // Silent when offline — only the exception type reaches the local log.
            ConnectorLog.Write("WARN", $"Sincronização automática interrompida: {ex.GetType().Name}.");
            return BackgroundSyncAction.None;
        }
    }

    /// <summary>
    /// Logs a fixed, sanitized warning when automatic master sync fails or degrades.
    /// Never writes <see cref="SyncResult.Message"/> (may contain unmapped server text).
    /// </summary>
    private static void LogMasterSyncOutcome(SyncResult result)
    {
        if (!result.Success)
        {
            string reason = result.IsSessionExpired
                ? "Sincronização automática interrompida: sessão expirada."
                : "Sincronização automática de licenças falhou.";
            ConnectorLog.Write("WARN", reason);
            return;
        }

        if (!result.KeysVerified)
        {
            ConnectorLog.Write("WARN", "Sincronização automática salvou o lease sem verificar a assinatura (JWKS indisponível).");
        }
        else if (!result.JwksRefreshed)
        {
            ConnectorLog.Write("WARN", "Sincronização automática atualizou o lease, mas o cache JWKS não pôde ser renovado.");
        }
    }
}
