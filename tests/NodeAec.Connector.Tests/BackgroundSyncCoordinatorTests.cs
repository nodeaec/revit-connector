using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NodeAec.Connector.Auth;
using NodeAec.Connector.Client;
using NodeAec.Connector.Models;
using NodeAec.Connector.Storage;
using NodeAec.Connector.UI;
using Org.BouncyCastle.Crypto.Parameters;
using Xunit;

namespace NodeAec.Connector.Tests;

/// <summary>
/// Headless tests for <see cref="BackgroundSyncCoordinator"/>: once-per-session automatic
/// master sync on valid sessions, fallback to heartbeat on subsequent ticks or expired
/// sessions, silent offline failure, and preservation of the previous lease on rejection.
/// </summary>
public class BackgroundSyncCoordinatorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly IDisposable _testPin;
    private readonly IDisposable _machineGuid;
    private readonly string _machineId;

    public BackgroundSyncCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NodeAecBgSyncTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        LeaseStorage.SetCustomBasePath(_tempDir);
        _testPin = TestHelpers.WithTestLicensePin();
        _machineGuid = TestHelpers.WithMachineGuid("bg-sync-test-machine-guid");
        _machineId = TestHelpers.CurrentMachineId();
        SessionSyncState.Reset();
    }

    public void Dispose()
    {
        SessionSyncState.Reset();
        _machineGuid.Dispose();
        _testPin.Dispose();
        LeaseStorage.SetCustomBasePath(null);
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task RunOnceAsync_WithValidSession_RunsMasterSyncOnceAndDiscoversNewProduct()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        string oldLease = TestHelpers.CreateMasterLeaseJwt(
            "usr_23",
            _machineId,
            now.AddDays(20),
            new List<EntitlementItem> { new() { Slug = "plugin-antigo", Name = "Antigo", Status = "active" } });
        string updatedLease = TestHelpers.CreateMasterLeaseJwt(
            "usr_23",
            _machineId,
            now.AddDays(30),
            new List<EntitlementItem>
            {
                new() { Slug = "plugin-antigo", Name = "Antigo", Status = "active" },
                new() { Slug = "plugin-novo", Name = "Novo", Status = "active" },
            });

        Assert.True(LeaseStorage.SaveMasterLease(oldLease));
        string validSessionJwt = TestHelpers.CreateUserSessionJwt("usr_23", "maria@escritorio.com.br", "Maria", now.AddDays(5));
        Assert.True(LeaseStorage.SaveSession("maria@escritorio.com.br", validSessionJwt, "Maria"));

        int masterSyncCalls = 0;
        int heartbeatCalls = 0;
        var handler = new MockHttpMessageHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/license/jwks")
            {
                return JwksResponse();
            }

            if (path == "/account/entitlements/lease")
            {
                masterSyncCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        success = true,
                        leaseToken = updatedLease,
                        grantedCount = 2,
                        totalCount = 2,
                    }))
                };
            }

            if (path == "/license/validate")
            {
                heartbeatCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        success = true,
                        valid = true,
                        leaseToken = updatedLease,
                    }))
                };
            }

            throw new InvalidOperationException($"Unexpected endpoint: {path}");
        });

        using var httpClient = new HttpClient(handler);
        var coordinator = new BackgroundSyncCoordinator(() => new ConnectorApiClient("https://api.test", httpClient), () => now);

        // First tick (startup): performs master sync and discovers the new product.
        Assert.False(SessionSyncState.HasSyncedInSession);
        BackgroundSyncAction first = await coordinator.RunOnceAsync();
        Assert.Equal(BackgroundSyncAction.MasterSync, first);
        Assert.True(SessionSyncState.HasSyncedInSession);
        Assert.Equal(1, masterSyncCalls);
        Assert.Equal(0, heartbeatCalls);

        string? persisted = LeaseStorage.LoadMasterLease();
        var payload = LeaseStorage.ParseJwtPayload(persisted!);
        Assert.NotNull(payload);
        Assert.Contains(payload!.Entitlements, e => e.Slug == "plugin-novo");

        // Second tick (6h later): does NOT call master sync again; runs heartbeat instead.
        BackgroundSyncAction second = await coordinator.RunOnceAsync();
        Assert.Equal(BackgroundSyncAction.Heartbeat, second);
        Assert.Equal(1, masterSyncCalls);
        Assert.Equal(1, heartbeatCalls);
    }

    [Fact]
    public async Task RunOnceAsync_WithExpiredSession_SkipsMasterSyncAndRunsHeartbeat()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        string existingLease = TestHelpers.CreateMasterLeaseJwt(
            "usr_23",
            _machineId,
            now.AddDays(20),
            new List<EntitlementItem> { new() { Slug = "plugin-antigo", Status = "active" } });

        Assert.True(LeaseStorage.SaveMasterLease(existingLease));
        string expiredSessionJwt = TestHelpers.CreateUserSessionJwt("usr_23", "maria@escritorio.com.br", "Maria", now.AddHours(-1));
        Assert.True(LeaseStorage.SaveSession("maria@escritorio.com.br", expiredSessionJwt, "Maria"));

        int masterSyncCalls = 0;
        int heartbeatCalls = 0;
        var handler = new MockHttpMessageHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/account/entitlements/lease")
            {
                masterSyncCalls++;
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (path == "/license/validate")
            {
                heartbeatCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { success = true, valid = true }))
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var httpClient = new HttpClient(handler);
        var coordinator = new BackgroundSyncCoordinator(() => new ConnectorApiClient("https://api.test", httpClient), () => now);

        BackgroundSyncAction action = await coordinator.RunOnceAsync();

        Assert.Equal(BackgroundSyncAction.Heartbeat, action);
        Assert.Equal(0, masterSyncCalls);
        Assert.Equal(1, heartbeatCalls);
        Assert.Equal(existingLease, LeaseStorage.LoadMasterLease());
    }

    [Fact]
    public async Task RunOnceAsync_WhenOffline_FailsSilentlyAndPreservesOldLease()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        string oldLease = TestHelpers.CreateMasterLeaseJwt(
            "usr_23",
            _machineId,
            now.AddDays(20),
            new List<EntitlementItem> { new() { Slug = "plugin-antigo", Status = "active" } });
        Assert.True(LeaseStorage.SaveMasterLease(oldLease));
        string validSessionJwt = TestHelpers.CreateUserSessionJwt("usr_23", "maria@escritorio.com.br", "Maria", now.AddDays(5));
        Assert.True(LeaseStorage.SaveSession("maria@escritorio.com.br", validSessionJwt, "Maria"));

        var handler = new MockHttpMessageHandler(_ => throw new HttpRequestException("offline"));
        using var httpClient = new HttpClient(handler);
        var coordinator = new BackgroundSyncCoordinator(() => new ConnectorApiClient("https://api.test", httpClient), () => now);

        BackgroundSyncAction action = await coordinator.RunOnceAsync();

        Assert.Equal(BackgroundSyncAction.MasterSync, action);
        Assert.False(SessionSyncState.HasSyncedInSession);
        Assert.Equal(oldLease, LeaseStorage.LoadMasterLease());
    }

    [Fact]
    public async Task RunOnceAsync_WhenServerReturnsTamperedLease_RejectsAndPreservesOldLease()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        string oldLease = TestHelpers.CreateMasterLeaseJwt(
            "usr_23",
            _machineId,
            now.AddDays(20),
            new List<EntitlementItem> { new() { Slug = "plugin-antigo", Status = "active" } });
        Assert.True(LeaseStorage.SaveMasterLease(oldLease));
        string validSessionJwt = TestHelpers.CreateUserSessionJwt("usr_23", "maria@escritorio.com.br", "Maria", now.AddDays(5));
        Assert.True(LeaseStorage.SaveSession("maria@escritorio.com.br", validSessionJwt, "Maria"));

        byte[] attackerSeed = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("forged-seed"));
        string forgedLease = TestHelpers.CreateSignedJwt(
            new
            {
                iss = "node-aec",
                scope = "master-lease",
                mid = _machineId,
                iat = now.ToUnixTimeSeconds(),
                exp = now.AddDays(30).ToUnixTimeSeconds(),
            },
            new Ed25519PrivateKeyParameters(attackerSeed, 0));

        var handler = new MockHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/license/jwks") return JwksResponse();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { success = true, leaseToken = forgedLease }))
            };
        });

        using var httpClient = new HttpClient(handler);
        var coordinator = new BackgroundSyncCoordinator(() => new ConnectorApiClient("https://api.test", httpClient), () => now);

        await coordinator.RunOnceAsync();

        Assert.False(SessionSyncState.HasSyncedInSession);
        Assert.Equal(oldLease, LeaseStorage.LoadMasterLease());
    }

    [Fact]
    public async Task RunOnceAsync_WhenMasterSyncReturns401_ClearsSessionAndPreservesOldLease()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        string oldLease = TestHelpers.CreateMasterLeaseJwt(
            "usr_23",
            _machineId,
            now.AddDays(20),
            new List<EntitlementItem> { new() { Slug = "plugin-antigo", Status = "active" } });
        Assert.True(LeaseStorage.SaveMasterLease(oldLease));
        string validSessionJwt = TestHelpers.CreateUserSessionJwt("usr_23", "maria@escritorio.com.br", "Maria", now.AddDays(5));
        Assert.True(LeaseStorage.SaveSession("maria@escritorio.com.br", validSessionJwt, "Maria"));

        var handler = new MockHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                error = true,
                status = 401,
                code = "INVALID_TOKEN",
                message = "Invalid token."
            }))
        });

        using var httpClient = new HttpClient(handler);
        var coordinator = new BackgroundSyncCoordinator(() => new ConnectorApiClient("https://api.test", httpClient), () => now);

        await coordinator.RunOnceAsync();

        Assert.False(SessionSyncState.HasSyncedInSession);
        Assert.Null(LeaseStorage.LoadSession());
        Assert.Equal(oldLease, LeaseStorage.LoadMasterLease());
        Assert.True(LeaseStorage.HasExpiredSessionMarker());
        Assert.Equal(SessionState.Expired, LoginRequirement.GetSessionState());

        // Simulates opening a brand-new ConnectorWindow after the background 401:
        // must show expired state with login CTA, never "Tudo certo".
        var payload = LeaseStorage.ParseJwtPayload(oldLease);
        bool isSessionExpired = LoginRequirement.GetSessionState() == SessionState.Expired;
        var (statusText, tone) = UiState.LicenseStatus(oldLease, payload, isSessionExpired);
        Assert.Equal(UiState.SessionExpiredStatusText, statusText);
        Assert.Equal(LicenseStatusTone.Warning, tone);
        Assert.DoesNotContain("Tudo certo", statusText);
        var account = UiState.Account(null, null, isSessionExpired);
        Assert.Equal("Sua sessão expirou", account.Title);
        Assert.True(account.ShowLogin);
        Assert.Equal(PluginsView.SessionExpired, UiState.PluginsBranch(LoginRequirement.GetSessionState(), payload!.Entitlements.Count));
    }

    [Fact]
    public async Task RunOnceAsync_ConcurrentCalls_InvokesMasterSyncAtMostOnce()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        string existingLease = TestHelpers.CreateMasterLeaseJwt(
            "usr_23",
            _machineId,
            now.AddDays(20),
            new List<EntitlementItem> { new() { Slug = "plugin-antigo", Status = "active" } });
        Assert.True(LeaseStorage.SaveMasterLease(existingLease));
        string validSessionJwt = TestHelpers.CreateUserSessionJwt("usr_23", "maria@escritorio.com.br", "Maria", now.AddDays(5));
        Assert.True(LeaseStorage.SaveSession("maria@escritorio.com.br", validSessionJwt, "Maria"));

        int masterSyncCalls = 0;
        var masterSyncEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMasterSync = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new AsyncMockHttpMessageHandler(async req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/license/jwks")
            {
                return JwksResponse();
            }

            if (path == "/account/entitlements/lease")
            {
                Interlocked.Increment(ref masterSyncCalls);
                masterSyncEntered.TrySetResult(true);
                await releaseMasterSync.Task.ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        success = true,
                        leaseToken = existingLease,
                        grantedCount = 1,
                        totalCount = 1,
                    }))
                };
            }

            if (path == "/license/validate")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { success = true, valid = true }))
                };
            }

            throw new InvalidOperationException($"Unexpected endpoint: {path}");
        });

        using var httpClient = new HttpClient(handler);
        var coordinator = new BackgroundSyncCoordinator(() => new ConnectorApiClient("https://api.test", httpClient), () => now);

        Task<BackgroundSyncAction> first = Task.Run(() => coordinator.RunOnceAsync());
        await masterSyncEntered.Task;
        Task<BackgroundSyncAction> second = Task.Run(() => coordinator.RunOnceAsync());
        releaseMasterSync.TrySetResult(true);

        BackgroundSyncAction[] actions = await Task.WhenAll(first, second);

        Assert.Equal(1, masterSyncCalls);
        Assert.Equal(1, actions.Count(a => a == BackgroundSyncAction.MasterSync));
    }

    [Fact]
    public async Task SessionSyncState_BecomesAuthoritativeOnMasterSyncAndResetsOnLogoutOrExpiry()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        string updatedLease = TestHelpers.CreateMasterLeaseJwt(
            "usr_23",
            _machineId,
            now.AddDays(30),
            new List<EntitlementItem> { new() { Slug = "plugin-a", Name = "Plugin A", Status = "active" } });
        string validSessionJwt = TestHelpers.CreateUserSessionJwt("usr_23", "maria@escritorio.com.br", "Maria", now.AddDays(5));
        Assert.True(LeaseStorage.SaveSession("maria@escritorio.com.br", validSessionJwt, "Maria"));

        int notifications = 0;
        Action onCompleted = () => Interlocked.Increment(ref notifications);
        SessionSyncState.MasterSyncCompleted += onCompleted;
        try
        {
            Assert.False(SessionSyncState.HasSyncedInSession);

            var handler = new MockHttpMessageHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath == "/license/jwks") return JwksResponse();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        success = true,
                        leaseToken = updatedLease,
                        grantedCount = 1,
                        totalCount = 1,
                    }))
                };
            });

            using var httpClient = new HttpClient(handler);
            var client = new ConnectorApiClient("https://api.test", httpClient);

            SyncResult sync = await client.SyncMasterEntitlementsAsync(validSessionJwt);
            Assert.True(sync.Success);
            Assert.True(SessionSyncState.HasSyncedInSession);
            Assert.Equal(1, notifications);

            // Explicit sign-out resets the session sync state.
            LeaseStorage.ClearAll();
            Assert.False(SessionSyncState.HasSyncedInSession);

            // Re-sync marks authoritative again, then 401/expiry resets it.
            SyncResult resync = await client.SyncMasterEntitlementsAsync(validSessionJwt);
            Assert.True(resync.Success);
            Assert.True(SessionSyncState.HasSyncedInSession);

            LeaseStorage.MarkSessionExpired();
            Assert.False(SessionSyncState.HasSyncedInSession);
        }
        finally
        {
            SessionSyncState.MasterSyncCompleted -= onCompleted;
        }
    }

    private sealed class AsyncMockHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _responder;

        public AsyncMockHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _responder(request);
        }
    }

    private static HttpResponseMessage JwksResponse()
    {
        string x = TestHelpers.EncodeBase64Url(TestHelpers.Rfc8032TestPublicKey);
        string jwks = JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new { kty = "OKP", crv = "Ed25519", x, kid = TestHelpers.TestKeyId, use = "sig", alg = "EdDSA" }
            }
        });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(jwks) };
    }
}
