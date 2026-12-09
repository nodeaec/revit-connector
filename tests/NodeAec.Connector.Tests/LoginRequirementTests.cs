using System;
using System.IO;
using NodeAec.Connector.Auth;
using NodeAec.Connector.Storage;
using Xunit;

namespace NodeAec.Connector.Tests;

public class LoginRequirementTests : IDisposable
{
    private readonly string _tempDir;

    public LoginRequirementTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NodeAecTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        LeaseStorage.SetCustomBasePath(_tempDir);
    }

    public void Dispose()
    {
        LeaseStorage.SetCustomBasePath(null);
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }
    }

    [Fact]
    public void IsLoggedIn_WithoutSession_ReturnsFalse()
    {
        Assert.False(LoginRequirement.IsLoggedIn());
    }

    [Fact]
    public void IsLoggedIn_AfterLogout_ReturnsFalse()
    {
        LeaseStorage.SaveSession("arquiteta@escritorio.com.br", "user-token");
        LeaseStorage.ClearSession();

        Assert.False(LoginRequirement.IsLoggedIn());
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("   ", false)]
    [InlineData("arquiteta@escritorio.com.br", true)]
    public void HasLoginEmail_DiscriminatesByPresenceOfEmail(string? email, bool expected)
    {
        // P14: a sessão salva sem e-mail não pode contar como login — ramo que o
        // caminho completo (SaveSession + IsLoggedIn) não alcança em sessão não interativa.
        var session = ("Nome", email, "token");

        Assert.Equal(expected, LoginRequirement.HasLoginEmail(session));
    }

    [Fact]
    public void HasLoginEmail_MissingSession_ReturnsFalse()
    {
        Assert.False(LoginRequirement.HasLoginEmail(null));
    }

    [Fact]
    public void Evaluate_ExpiredJwt_ReturnsExpiredAndNotLoggedIn()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        string expiredJwt = TestHelpers.CreateUserSessionJwt("u1", "arquiteta@escritorio.com.br", "Maria", now.AddSeconds(-1));
        var session = ("Maria", "arquiteta@escritorio.com.br", expiredJwt);

        Assert.Equal(SessionState.Expired, LoginRequirement.Evaluate(session, now));
        Assert.False(LoginRequirement.HasLoginEmail(session));
    }

    [Fact]
    public void Evaluate_ExactExpirationBoundary_TreatsAtOrPastExpAsExpired()
    {
        var exp = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        string jwt = TestHelpers.CreateUserSessionJwt("u1", "arquiteta@escritorio.com.br", "Maria", exp);
        var session = ("Maria", "arquiteta@escritorio.com.br", jwt);

        Assert.Equal(SessionState.Active, LoginRequirement.Evaluate(session, exp.AddSeconds(-1)));
        Assert.Equal(SessionState.Expired, LoginRequirement.Evaluate(session, exp));
        Assert.Equal(SessionState.Expired, LoginRequirement.Evaluate(session, exp.AddSeconds(1)));
    }

    [Fact]
    public void Evaluate_BlankToken_ReturnsLoggedOut()
    {
        var session = ("Maria", "arquiteta@escritorio.com.br", "   ");

        Assert.Equal(SessionState.LoggedOut, LoginRequirement.Evaluate(session));
        Assert.False(LoginRequirement.HasLoginEmail(session));
    }

    [Fact]
    public void GetSessionState_SavedExpiredSession_ReturnsExpiredAndIsLoggedInIsFalse()
    {
        string expiredJwt = TestHelpers.CreateUserSessionJwt(
            "u1",
            "arquiteta@escritorio.com.br",
            "Maria",
            DateTimeOffset.UtcNow.AddDays(-7));
        Assert.True(LeaseStorage.SaveSession("arquiteta@escritorio.com.br", expiredJwt, "Maria"));

        Assert.Equal(SessionState.Expired, LoginRequirement.GetSessionState());
        Assert.False(LoginRequirement.IsLoggedIn());
    }

    [Fact]
    public void GetSessionState_NeverLoggedIn_ReturnsLoggedOutNotExpired()
    {
        Assert.Equal(SessionState.LoggedOut, LoginRequirement.GetSessionState());
        Assert.False(LoginRequirement.IsLoggedIn());
    }

    [Fact]
    public void GetSessionState_AfterMarkSessionExpired_SurvivesMissingSessionFile()
    {
        string validJwt = TestHelpers.CreateUserSessionJwt(
            "u1",
            "arquiteta@escritorio.com.br",
            "Maria",
            DateTimeOffset.UtcNow.AddDays(5));
        Assert.True(LeaseStorage.SaveSession("arquiteta@escritorio.com.br", validJwt, "Maria"));

        LeaseStorage.MarkSessionExpired();

        Assert.Null(LeaseStorage.LoadSession());
        Assert.Equal(SessionState.Expired, LoginRequirement.GetSessionState());
        Assert.False(LoginRequirement.IsLoggedIn());
    }

    [Fact]
    public void GetSessionState_AfterReLoginOrExplicitLogout_LeavesExpiredState()
    {
        LeaseStorage.MarkSessionExpired();
        Assert.Equal(SessionState.Expired, LoginRequirement.GetSessionState());

        string freshJwt = TestHelpers.CreateUserSessionJwt(
            "u1",
            "arquiteta@escritorio.com.br",
            "Maria",
            DateTimeOffset.UtcNow.AddDays(5));
        Assert.True(LeaseStorage.SaveSession("arquiteta@escritorio.com.br", freshJwt, "Maria"));
        Assert.Equal(SessionState.Active, LoginRequirement.GetSessionState());

        LeaseStorage.MarkSessionExpired();
        Assert.Equal(SessionState.Expired, LoginRequirement.GetSessionState());

        LeaseStorage.ClearAll();
        Assert.Equal(SessionState.LoggedOut, LoginRequirement.GetSessionState());
    }
}
