using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NodeAec.Connector.Config;
using NodeAec.Connector.Cryptography;
using NodeAec.Connector.Models;
using NodeAec.Connector.Storage;
using NodeAec.Connector.Updates;
using NodeAec.Licensing.Cryptography;

namespace NodeAec.Connector.Client;

/// <summary>
/// HTTP client for the official Node.aec API.
/// Syncs the Master Entitlements Lease, activates one-off keys,
/// performs periodic renewal (heartbeat), and deactivates seats.
/// </summary>
public class ConnectorApiClient
{
    /// <summary>
    /// Explicit per-call timeout (M6). The <see cref="HttpClient"/> default is 100 s —
    /// an "Atualizar" click could hang the UI for minutes on a bad network.
    /// </summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Friendly message shown whenever the user session token is expired or rejected by the API.
    /// Never exposes raw server text such as "Invalid token.".
    /// </summary>
    internal const string SessionExpiredMessage =
        "Sua sessão expirou. Entre com sua conta novamente.";

    /// <summary>
    /// Fixed message for when the Machine ID cannot be derived: without it no licensing
    /// call can address this machine (fail-closed).
    /// </summary>
    private const string MachineIdUnavailableMessage =
        "Não foi possível identificar esta máquina (MachineGuid do Windows indisponível). Contate o suporte Node.aec.";

    /// <summary>
    /// Single per-process HTTP client (M6): TCP+TLS handshake and DNS resolution once per
    /// Revit session instead of once per user action — socket churn is
    /// particularly expensive on net48/Revit 2023-2024 (HTTP.sys + DNS caching). Safe to
    /// share across concurrent calls as long as headers (Authorization,
    /// etc.) stay on each request's <see cref="HttpRequestMessage"/>, as already done.
    /// Never disposed by consumers.
    /// </summary>
    private static readonly HttpClient SharedHttpClient = CreateSharedHttpClient();

    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;

    /// <summary>
    /// Creates the API client. Without <paramref name="httpClient"/>, uses the per-process
    /// <see cref="SharedHttpClient"/> (shared and never disposed by
    /// this instance); an injected client remains the caller's responsibility.
    /// </summary>
    /// <param name="baseUrl">API base; when null uses <c>ConnectorConfig.ApiBaseUrl</c>.</param>
    /// <param name="httpClient">Alternate HTTP client (tests/mocks); not owned nor disposed here.</param>
    public ConnectorApiClient(string? baseUrl = null, HttpClient? httpClient = null)
    {
        _baseUrl = (baseUrl ?? ConnectorConfig.ApiBaseUrl).TrimEnd('/');
        _httpClient = httpClient ?? SharedHttpClient;
    }

    /// <summary>
    /// Resolves this machine's Machine ID or returns the ready-made licensing failure.
    /// </summary>
    /// <param name="machineId">Canonical identifier when the return is <c>true</c>.</param>
    /// <param name="failure">Ready-made failure to return when the return is <c>false</c>.</param>
    /// <returns><c>true</c> when the Machine ID was resolved.</returns>
    private static bool TryResolveMachineId(out string machineId, out SyncResult? failure)
    {
        if (LeaseTrust.TryGetMachineId(out machineId, out string? reason))
        {
            failure = null;
            return true;
        }

        Diagnostics.ConnectorLog.Write("WARN", $"Machine ID indisponível: {reason}.");
        failure = SyncResult.Failed(MachineIdUnavailableMessage);
        return false;
    }

    /// <summary>
    /// Builds the per-process <see cref="HttpClient"/> with an explicit timeout and a
    /// <c>User-Agent</c> identifying the add-in version (eases server-side diagnostics).
    /// </summary>
    private static HttpClient CreateSharedHttpClient()
    {
        var client = new HttpClient(new HttpClientHandler())
        {
            Timeout = RequestTimeout,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"NodeAec.Connector/{ConnectorConfig.Version}");
        return client;
    }

    /// <summary>
    /// Syncs all active licenses of the authenticated user to the current machine,
    /// fetching the signed Master Entitlements Lease and persisting it via DPAPI.
    /// </summary>
    public async Task<SyncResult> SyncMasterEntitlementsAsync(string userToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userToken))
        {
            return SyncResult.Failed("Token de autenticação do usuário ausente.");
        }

        if (!TryResolveMachineId(out string machineId, out SyncResult? machineIdFailure))
        {
            return machineIdFailure!;
        }

        string deviceName = Environment.MachineName;

        var requestPayload = new
        {
            machineId,
            deviceName,
            platform = ConnectorConfig.PlatformDescription,
            connectorVersion = ConnectorConfig.Version,
        };

        var requestJson = JsonSerializer.Serialize(requestPayload);
        using var content = new StringContent(requestJson, Encoding.UTF8, "application/json");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/account/entitlements/lease")
        {
            Content = content
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userToken.Trim());

        try
        {
            var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                int statusCode = (int)response.StatusCode;
                var err = ExtractApiError(responseBody, statusCode);
                if (IsSessionAuthError(statusCode, err.Code))
                {
                    // Clear the expired session and persist a non-secret expired marker;
                    // the local master lease stays intact for offline seats.
                    LeaseStorage.MarkSessionExpired();
                    return SyncResult.Failed(SessionExpiredMessage, err.Code, isSessionExpired: true);
                }

                return SyncResult.Failed(err.Message, err.Code);
            }

            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;

            string? leaseToken = root.TryGetProperty("leaseToken", out var lt) ? lt.GetString() : null;
            if (string.IsNullOrWhiteSpace(leaseToken))
            {
                return SyncResult.Failed("Resposta da API não continha o token de concessão (leaseToken).");
            }

            int granted = root.TryGetProperty("grantedCount", out var gc) ? gc.GetInt32() : 0;
            int total = root.TryGetProperty("totalCount", out var tc) ? tc.GetInt32() : 0;

            DateTimeOffset? expiresAt = null;
            if (root.TryGetProperty("expiresAt", out var expElem) && expElem.GetString() is string expStr)
            {
                if (DateTimeOffset.TryParse(expStr, out var parsedExp)) expiresAt = parsedExp;
            }

            var entitlements = ParseEntitlements(root) ?? new List<EntitlementItem>();

            // Refreshes the public-key cache (JWKS) for offline lease verification.
            // The return is NOT discarded: it is propagated to the caller in `JwksRefreshed`.
            bool jwksRefreshed = await SigningKeyStore.RefreshAsync(_baseUrl, _httpClient, cancellationToken).ConfigureAwait(false);

            // M1: signature + scope + mid verified BEFORE persisting. A lease that fails
            // verification never touches disk (the previous lease stays intact);
            // with no key available, it is saved with an "unverified" warning to the UI, instead
            // of reporting a success the gate would later opaquely reject.
            LeaseVerdict verdict = VerifyLeaseBeforeSave(leaseToken, out string? verdictReason);
            if (verdict == LeaseVerdict.Rejected)
            {
                Diagnostics.ConnectorLog.Write("WARN", $"Lease recebido recusado antes de salvar: {verdictReason}.");
                return SyncResult.Failed("A licença recebida não passou na verificação de segurança e não foi salva. Atualize novamente; se o problema persistir, contate o suporte Node.aec.");
            }

            // Saves the master token to DPAPI-protected disk (failure = fail-closed, no plaintext)
            if (!LeaseStorage.SaveMasterLease(leaseToken))
            {
                return SyncResult.Failed("Suas licenças foram recebidas, mas não puderam ser salvas neste computador. Verifique as permissões do usuário e tente novamente.");
            }

            SessionSyncState.MarkMasterSyncSucceeded();

            SyncResult synced = SyncResult.Succeeded(leaseToken, entitlements, expiresAt, granted, total);
            synced.KeysVerified = verdict == LeaseVerdict.Verified;
            synced.JwksRefreshed = jwksRefreshed;
            return synced;
        }
        catch (Exception ex)
        {
            // L13: only the error type becomes user text — `ex.Message` may leak
            // internal details (paths, TLS, addresses).
            return SyncResult.Failed($"Erro de conexão com o servidor Node.aec ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Activates a one-off manual license key (NAEC-XXXX-...) for this machine.
    /// </summary>
    public async Task<SyncResult> ActivateKeyAsync(string licenseKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(licenseKey))
        {
            return SyncResult.Failed("Informe a chave de licença no formato NAEC-XXXX-...");
        }

        if (!TryResolveMachineId(out string machineId, out SyncResult? machineIdFailure))
        {
            return machineIdFailure!;
        }

        string deviceName = Environment.MachineName;

        var requestPayload = new
        {
            licenseKey = licenseKey.Trim().ToUpperInvariant(),
            machineId,
            deviceName,
            platform = ConnectorConfig.PlatformDescription,
            clientVersion = ConnectorConfig.Version,
        };

        var requestJson = JsonSerializer.Serialize(requestPayload);
        using var content = new StringContent(requestJson, Encoding.UTF8, "application/json");

        try
        {
            var response = await _httpClient.PostAsync($"{_baseUrl}/license/activate", content, cancellationToken).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                int statusCode = (int)response.StatusCode;
                var err = ExtractApiError(responseBody, statusCode);
                if (IsSessionAuthError(statusCode, err.Code))
                {
                    // Never mark a never-logged-in user as expired on a key-activation endpoint.
                    if (File.Exists(LeaseStorage.GetSessionFilePath()))
                    {
                        LeaseStorage.MarkSessionExpired();
                    }

                    return SyncResult.Failed(SessionExpiredMessage, err.Code, isSessionExpired: true);
                }

                return SyncResult.Failed(err.Message, err.Code);
            }

            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;

            string? leaseToken = root.TryGetProperty("leaseToken", out var lt) ? lt.GetString() : null;
            if (string.IsNullOrWhiteSpace(leaseToken))
            {
                return SyncResult.Failed("Resposta da API não continha o token de concessão.");
            }

            // NOTE: the lease issued by /license/activate is single-product (no
            // `entitlements` claim) and must NEVER replace the local Master Entitlements Lease. Writing it to
            // `entitlements.lease` would wipe the other grants and the gate would start denying
            // everything. Activation only takes effect once the account resyncs the master lease
            // (flow handled by the window after this return).
            // The activation lease is never persisted here (single product), but the JWKS
            // refresh is propagated in `JwksRefreshed`: without a cached key, the next master
            // sync would have no way to verify the signature.
            bool jwksRefreshed = await SigningKeyStore.RefreshAsync(_baseUrl, _httpClient, cancellationToken).ConfigureAwait(false);

            var payload = LeaseStorage.ParseJwtPayload(leaseToken);

            SyncResult activated = SyncResult.Succeeded(
                leaseToken,
                new List<EntitlementItem>(),
                payload?.ExpiresAt,
                0,
                0,
                "Chave ativada com sucesso!");
            activated.JwksRefreshed = jwksRefreshed;
            return activated;
        }
        catch (Exception ex)
        {
            return SyncResult.Failed($"Falha ao ativar chave ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Validates the current lease token against the API and issues a renewed lease (heartbeat).
    /// </summary>
    public async Task<SyncResult> ValidateHeartbeatAsync(string? leaseToken = null, CancellationToken cancellationToken = default)
    {
        string? token = leaseToken ?? LeaseStorage.LoadMasterLease();
        if (string.IsNullOrWhiteSpace(token))
        {
            return SyncResult.Failed("Nenhum lease token encontrado para validar.");
        }

        if (!TryResolveMachineId(out string machineId, out SyncResult? machineIdFailure))
        {
            return machineIdFailure!;
        }

        var requestPayload = new { machineId };
        var requestJson = JsonSerializer.Serialize(requestPayload);
        using var content = new StringContent(requestJson, Encoding.UTF8, "application/json");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/license/validate")
        {
            Content = content
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());

        // Verification-key state to propagate in the result. With no renewed lease,
        // nothing is persisted or updated, so both stay in the healthy state.
        bool keysVerified = true;
        bool jwksRefreshed = true;

        try
        {
            var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                int statusCode = (int)response.StatusCode;
                var err = ExtractApiError(responseBody, statusCode);
                if (IsSessionAuthError(statusCode, err.Code))
                {
                    // Only mark session expired if a saved user session existed; never confuse a
                    // never-logged-in user with an expired session.
                    if (File.Exists(LeaseStorage.GetSessionFilePath()))
                    {
                        LeaseStorage.MarkSessionExpired();
                    }

                    return SyncResult.Failed(SessionExpiredMessage, err.Code, isSessionExpired: true);
                }

                return SyncResult.Failed(err.Message, err.Code);
            }

            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;

            // The API answers `valid: false` when the grant is no longer valid on this machine.
            if (root.TryGetProperty("valid", out var validElem) &&
                validElem.ValueKind == JsonValueKind.False)
            {
                return SyncResult.Failed("A plataforma informou que esta concessão não está mais válida neste computador. Entre com sua conta para renovar.");
            }

            string? renewedToken = root.TryGetProperty("leaseToken", out var lt) ? lt.GetString() : null;
            if (!string.IsNullOrWhiteSpace(renewedToken))
            {
                jwksRefreshed = await SigningKeyStore.RefreshAsync(_baseUrl, _httpClient, cancellationToken).ConfigureAwait(false);

                // M1 (same sync policy): signature + scope + mid verified BEFORE
                // overwriting the local lease; rejection preserves the previous lease intact.
                LeaseVerdict verdict = VerifyLeaseBeforeSave(renewedToken, out string? verdictReason);
                if (verdict == LeaseVerdict.Rejected)
                {
                    Diagnostics.ConnectorLog.Write("WARN", $"Lease renovado recusado antes de salvar: {verdictReason}.");
                    return SyncResult.Failed("A licença renovada não passou na verificação de segurança e não foi salva. Atualize novamente; se o problema persistir, contate o suporte Node.aec.");
                }

                if (!LeaseStorage.SaveMasterLease(renewedToken))
                {
                    return SyncResult.Failed("A licença foi renovada, mas não puderam ser salvas neste computador. Verifique as permissões do usuário.");
                }

                token = renewedToken;
                keysVerified = verdict == LeaseVerdict.Verified;
            }

            // The response may carry fresher granular statuses than the local token
            // (e.g. `seat_released`); when present, it takes priority over the payload.
            var entitlements = ParseEntitlements(root) ?? LeaseStorage.ParseJwtPayload(token)?.Entitlements
                ?? new List<EntitlementItem>();
            int activeCount = entitlements.FindAll(e => e.IsActive()).Count;
            var expiresAt = LeaseStorage.ParseJwtPayload(token)?.ExpiresAt;

            SyncResult renewed = SyncResult.Succeeded(
                token,
                entitlements,
                expiresAt,
                activeCount,
                entitlements.Count,
                "Validação concluída com sucesso.");
            renewed.KeysVerified = keysVerified;
            renewed.JwksRefreshed = jwksRefreshed;
            return renewed;
        }
        catch (Exception ex)
        {
            return SyncResult.Failed($"Falha de rede ao validar ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Deactivates a seat bound to this machine.
    /// </summary>
    public async Task<bool> DeactivateLicenseAsync(string licenseKey, CancellationToken cancellationToken = default)
    {
        if (!TryResolveMachineId(out string machineId, out _))
        {
            return false;
        }

        var requestPayload = new { licenseKey = licenseKey.Trim(), machineId };
        var requestJson = JsonSerializer.Serialize(requestPayload);
        using var content = new StringContent(requestJson, Encoding.UTF8, "application/json");

        try
        {
            var response = await _httpClient.PostAsync($"{_baseUrl}/license/deactivate", content, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Pre-persist verdict for a lease received from the API <b>before</b> persisting it.
    /// </summary>
    private enum LeaseVerdict
    {
        /// <summary>Signature, scope, and mid check out: may be saved as verified.</summary>
        Verified,

        /// <summary>No key available to check the signature: saves only with an "unverified" warning.</summary>
        Unverifiable,

        /// <summary>Failed verification: must never touch disk (fail-closed).</summary>
        Rejected,
    }

    /// <summary>
    /// Verifies a lease received from the API BEFORE persisting it: Ed25519 signature (with the
    /// available key), <c>scope</c> <c>master-lease</c>, and hardware binding
    /// (<c>mid</c>) to this machine. No step trusts the earlier ones: any failure
    /// blocks the write and keeps the previous lease intact.
    /// </summary>
    /// <param name="leaseToken">Lease JWT returned by the API.</param>
    /// <param name="reason">Human-readable reason for logging when the outcome is <see cref="LeaseVerdict.Rejected"/> (never shown to the user).</param>
    /// <returns>
    /// <see cref="LeaseVerdict.Verified"/> (all checks out), <see cref="LeaseVerdict.Unverifiable"/>
    /// (no key available — persist only with a warning), or <see cref="LeaseVerdict.Rejected"/>.
    /// </returns>
    private static LeaseVerdict VerifyLeaseBeforeSave(string leaseToken, out string? reason)
    {
        // 1. Signature first: without it no claim deserves trust. A missing key
        //    is not rejection — it is inability to verify (the caller propagates "unverified").
        LeaseSignatureVerifier.VerificationOutcome outcome = LeaseTrust.Evaluate(leaseToken, out reason);
        if (outcome == LeaseSignatureVerifier.VerificationOutcome.Rejected)
        {
            return LeaseVerdict.Rejected;
        }

        // 2. Structural claims: verifiable even without a key (no crypto involved).
        //    Fixed reasons for the log — never echo claims of unknown origin.
        var payload = LeaseStorage.ParseJwtPayload(leaseToken);
        if (payload == null)
        {
            reason = "payload do lease ilegível";
            return LeaseVerdict.Rejected;
        }

        if (!string.Equals(payload.Scope, "master-lease", StringComparison.OrdinalIgnoreCase))
        {
            reason = "scope do lease não é master-lease";
            return LeaseVerdict.Rejected;
        }

        if (!LeaseTrust.TryGetMachineId(out string currentMachineId, out string? machineIdReason))
        {
            reason = $"Machine ID indisponível: {machineIdReason}";
            return LeaseVerdict.Rejected;
        }

        if (!string.Equals(payload.Mid, currentMachineId, StringComparison.OrdinalIgnoreCase))
        {
            reason = "mid do lease divergente desta máquina";
            return LeaseVerdict.Rejected;
        }

        return outcome == LeaseSignatureVerifier.VerificationOutcome.Verified
            ? LeaseVerdict.Verified
            : LeaseVerdict.Unverifiable;
    }

    /// <summary>
    /// Converts the response <c>entitlements</c> array when present, or returns
    /// <c>null</c> so the caller falls back to the local lease payload.
    /// </summary>
    private static List<EntitlementItem>? ParseEntitlements(JsonElement root)
    {
        if (!root.TryGetProperty("entitlements", out var entArray) ||
            entArray.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var entitlements = new List<EntitlementItem>();
        foreach (var item in entArray.EnumerateArray())
        {
            var ent = JsonSerializer.Deserialize<EntitlementItem>(item.GetRawText());
            if (ent != null) entitlements.Add(ent);
        }

        return entitlements;
    }

    /// <summary>
    /// Checks for the latest release of a product (default "nodeaec-connector").
    /// Public endpoint, no authorization header required.
    /// Returns <c>null</c> if 404, unreachable, or if release metadata is invalid.
    /// Never throws.
    /// </summary>
    internal async Task<LatestReleaseInfo?> GetLatestReleaseAsync(string slug = ConnectorConfig.ProductSlug, CancellationToken cancellationToken = default)
    {
        try
        {
            string url = $"{_baseUrl}/products/{Uri.EscapeDataString(slug)}/latest";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return LatestReleaseInfo.TryParse(json, out var info) ? info : null;
        }
        catch (Exception ex)
        {
            Diagnostics.ConnectorLog.Write("WARN", $"Falha ao consultar versão mais recente: {ex.GetType().Name}.");
            return null;
        }
    }

    /// <summary>
    /// Requests a temporary signed download URL for a specific product file version.
    /// Requires a valid user session token (Bearer).
    /// Validates that the returned URL uses HTTPS.
    /// Never throws.
    /// </summary>
    public async Task<string?> GetDownloadUrlAsync(
        string slug,
        string versionPublicId,
        string filePublicId,
        string userToken,
        CancellationToken cancellationToken = default)
    {
        DownloadUrlResult result = await RequestDownloadUrlAsync(
            slug,
            versionPublicId,
            filePublicId,
            userToken,
            cancellationToken).ConfigureAwait(false);
        return result.Url;
    }

    /// <summary>
    /// Requests a temporary signed download URL, distinguishing an expired/rejected user
    /// session (HTTP 401 or auth error code — clears local session) from other failures.
    /// Validates that the returned URL uses HTTPS. Never throws.
    /// </summary>
    /// <param name="slug">Product slug.</param>
    /// <param name="versionPublicId">Public version id.</param>
    /// <param name="filePublicId">Public file id.</param>
    /// <param name="userToken">User session Bearer token.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>Structured download URL result.</returns>
    internal async Task<DownloadUrlResult> RequestDownloadUrlAsync(
        string slug,
        string versionPublicId,
        string filePublicId,
        string userToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userToken) ||
            string.IsNullOrWhiteSpace(slug) ||
            string.IsNullOrWhiteSpace(versionPublicId) ||
            string.IsNullOrWhiteSpace(filePublicId))
        {
            return DownloadUrlResult.Failed();
        }

        try
        {
            string url = $"{_baseUrl}/products/{Uri.EscapeDataString(slug)}/versions/{Uri.EscapeDataString(versionPublicId)}/files/{Uri.EscapeDataString(filePublicId)}/download";
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userToken.Trim());

            var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                int statusCode = (int)response.StatusCode;
                string responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var err = ExtractApiError(responseBody, statusCode);
                if (IsSessionAuthError(statusCode, err.Code))
                {
                    LeaseStorage.MarkSessionExpired();
                    return DownloadUrlResult.SessionExpired(SessionExpiredMessage, err.Code);
                }

                return DownloadUrlResult.Failed(err.Code);
            }

            string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("downloadUrl", out var dlElem) && dlElem.ValueKind == JsonValueKind.String)
            {
                string? downloadUrl = dlElem.GetString();
                if (!string.IsNullOrWhiteSpace(downloadUrl) &&
                    downloadUrl!.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) &&
                    uri.Scheme == Uri.UriSchemeHttps)
                {
                    return DownloadUrlResult.Succeeded(downloadUrl);
                }
            }

            return DownloadUrlResult.Failed();
        }
        catch (Exception ex)
        {
            Diagnostics.ConnectorLog.Write("WARN", $"Falha ao obter URL de download: {ex.GetType().Name}.");
            return DownloadUrlResult.Failed();
        }
    }

    /// <summary>
    /// Downloads an installer file from an HTTPS URL to a local destination file, streaming and reporting progress.
    /// Validates HTTPS before sending.
    /// Uses a temporary file during download, promoting to destination upon completion.
    /// Aborts immediately if the received bytes exceed <paramref name="expectedSizeBytes"/>.
    /// Times out after 10 minutes.
    /// Never throws.
    /// </summary>
    /// <param name="downloadUrl">HTTPS download URL.</param>
    /// <param name="destinationPath">Target path on disk.</param>
    /// <param name="expectedSizeBytes">Expected file size in bytes (> 0).</param>
    /// <param name="progress">Optional progress reporter.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns><c>true</c> if successfully downloaded; otherwise <c>false</c>.</returns>
    public async Task<bool> DownloadFileAsync(
        string downloadUrl,
        string destinationPath,
        long expectedSizeBytes,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (expectedSizeBytes <= 0 ||
            string.IsNullOrWhiteSpace(downloadUrl) ||
            !downloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(TimeSpan.FromMinutes(10));
        var token = linkedCts.Token;

        string tempFile = $"{destinationPath}.{Guid.NewGuid():N}.download.tmp";

        try
        {
            var dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var response = await _httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            if (response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value > expectedSizeBytes)
            {
                return false;
            }

            using (var contentStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long totalRead = 0;
                int read;

                while ((read = await contentStream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
                {
                    totalRead += read;
                    if (totalRead > expectedSizeBytes)
                    {
                        return false;
                    }

                    await fileStream.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);

                    progress?.Report((double)totalRead / expectedSizeBytes);
                }
            }

            if (File.Exists(destinationPath))
            {
                File.Delete(destinationPath);
            }

            File.Move(tempFile, destinationPath);
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.ConnectorLog.Write("WARN", $"Falha no download da atualização: {ex.GetType().Name}.");
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
            catch { }
        }
    }

    /// <summary>
    /// Parses structured error responses: status, code and message.
    /// </summary>
    internal static ApiErrorInfo ExtractApiError(string responseBody, int statusCode)
    {
        string? code = null;
        string? serverMessage = null;

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("code", out var codeElem) &&
                    codeElem.ValueKind == JsonValueKind.String)
                {
                    code = codeElem.GetString();
                }

                // error is a boolean in the contract; only message carries readable text.
                if (doc.RootElement.TryGetProperty("message", out var msgElem) &&
                    msgElem.ValueKind == JsonValueKind.String)
                {
                    serverMessage = msgElem.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON body (proxy/gateway): fall through to the HTTP status.
        }

        string? mapped = code switch
        {
            "BAD_REQUEST" => "Os dados enviados foram recusados. Revise e tente novamente.",
            "UNAUTHORIZED" or "INVALID_TOKEN" or "TOKEN_EXPIRED" or "SESSION_EXPIRED" => SessionExpiredMessage,
            "FORBIDDEN" => "Você não tem permissão para esta ação.",
            "NOT_FOUND" => "Serviço não encontrado. Verifique a conexão com a plataforma Node.aec.",
            "RATE_LIMITED" or "LICENSE_RATE_LIMITED" =>
                "Muitas tentativas em pouco tempo. Aguarde alguns minutos e tente novamente.",
            "ACCOUNT_INACTIVE" => "Sua conta não está ativa. Fale com o suporte do Node.aec.",
            "LICENSE_KEY_REQUIRED" => "Informe a chave de licença (formato NAEC-XXXX-XXXX-XXXX-XXXX).",
            "MACHINE_ID_REQUIRED" => "A identificação da máquina não foi enviada. Reinicie o Connector e tente novamente.",
            "INVALID_LICENSE_KEY_FORMAT" => "Formato de chave inválido. A chave deve seguir o formato NAEC-XXXX-XXXX-XXXX-XXXX.",
            "LICENSE_NOT_FOUND" => "Chave de licença não encontrada. Verifique a digitação.",
            "LICENSE_EXPIRED" => "Esta licença ou período de avaliação expirou.",
            "LICENSE_SUSPENDED" => "Esta licença foi suspensa administrativamente. Fale com o suporte do Node.aec.",
            "LICENSE_REVOKED" => "Esta licença foi cancelada ou reembolsada. Libere outra chave.",
            "LICENSE_INACTIVE" => "Esta licença não está ativa. Fale com o suporte do Node.aec.",
            "TRIAL_ALREADY_USED" => "O período de avaliação já foi usado neste computador. Contrate uma assinatura comercial.",
            "ACTIVATION_LIMIT_REACHED" => "Limite de assentos simultâneos atingido para esta licença. Desative o assento em outro computador ou pelo portal web.",
            "ACTIVATION_NOT_FOUND" => "Este computador ainda não está registrado nesta licença. Ative a chave primeiro.",
            "LEASE_TOKEN_REQUIRED" => "Nenhuma licença local encontrada. Clique em Atualizar licenças para baixar suas licenças.",
            "INVALID_LEASE_TOKEN" => "A licença local é inválida ou foi adulterada. Atualize suas licenças na internet.",
            "LEASE_TOKEN_EXPIRED" => "O prazo de tolerância offline expirou. Conecte-se à internet para sincronizar.",
            "MACHINE_MISMATCH" => "A licença local pertence a outro computador. Entre com sua conta para ativar este equipamento.",
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(mapped) && statusCode == 401)
        {
            mapped = SessionExpiredMessage;
        }

        string message = !string.IsNullOrWhiteSpace(mapped)
            ? mapped!
            : !string.IsNullOrWhiteSpace(serverMessage)
                ? serverMessage!
                : !string.IsNullOrWhiteSpace(code)
                    ? $"O servidor recusou a solicitação ({code})."
                    : $"Servidor retornou código {statusCode}.";

        return new ApiErrorInfo(code, message);
    }

    /// <summary>
    /// Identifies an authentication rejection on a user-session-authenticated endpoint
    /// (HTTP 401 or a known auth error code such as <c>INVALID_TOKEN</c>).
    /// </summary>
    /// <param name="statusCode">HTTP status code returned by the API.</param>
    /// <param name="code">Optional machine-readable error code from the JSON body.</param>
    /// <returns><c>true</c> when the user session token was rejected.</returns>
    internal static bool IsSessionAuthError(int statusCode, string? code)
    {
        if (statusCode == 401) return true;
        if (string.IsNullOrWhiteSpace(code)) return false;

        return string.Equals(code, "UNAUTHORIZED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "INVALID_TOKEN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "TOKEN_EXPIRED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "SESSION_EXPIRED", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Structured result of requesting a signed download URL from the platform API.
    /// </summary>
    internal sealed class DownloadUrlResult
    {
        /// <summary>Signed HTTPS download URL when the request succeeded; otherwise <c>null</c>.</summary>
        public string? Url { get; }

        /// <summary><c>true</c> when the API rejected the user session token (401 / auth code).</summary>
        public bool IsSessionExpired { get; }

        /// <summary>Optional machine-readable API error code.</summary>
        public string? ErrorCode { get; }

        /// <summary>Localized user-facing error message when the session expired.</summary>
        public string? ErrorMessage { get; }

        private DownloadUrlResult(string? url, bool isSessionExpired, string? errorCode, string? errorMessage)
        {
            Url = url;
            IsSessionExpired = isSessionExpired;
            ErrorCode = errorCode;
            ErrorMessage = errorMessage;
        }

        /// <summary>Creates a successful result with the validated HTTPS URL.</summary>
        public static DownloadUrlResult Succeeded(string url) => new(url, false, null, null);

        /// <summary>Creates a session-expired failure result.</summary>
        public static DownloadUrlResult SessionExpired(string message, string? errorCode = null) => new(null, true, errorCode, message);

        /// <summary>Creates a generic non-auth failure result.</summary>
        public static DownloadUrlResult Failed(string? errorCode = null) => new(null, false, errorCode, null);
    }

    /// <summary>
    /// Maps the API error response to user text. Priority: mapped code -> server message -> raw code -> HTTP status.
    /// </summary>
    /// <param name="responseBody">Raw error body.</param>
    /// <param name="statusCode">HTTP response code.</param>
    /// <returns>Localized user error message.</returns>
    internal static string ParseApiErrorMessage(string responseBody, int statusCode)
    {
        return ExtractApiError(responseBody, statusCode).Message;
    }

    /// <summary>
    /// Structured representation of an API error response.
    /// </summary>
    internal sealed class ApiErrorInfo
    {
        /// <summary>Gets the machine-readable error code if returned by the server.</summary>
        public string? Code { get; }

        /// <summary>Gets the user-facing localized error message.</summary>
        public string Message { get; }

        /// <summary>
        /// Initializes a new instance of the <see cref="ApiErrorInfo"/> class.
        /// </summary>
        /// <param name="code">Server error code.</param>
        /// <param name="message">User-facing error message.</param>
        public ApiErrorInfo(string? code, string message)
        {
            Code = code;
            Message = message;
        }
    }
}
