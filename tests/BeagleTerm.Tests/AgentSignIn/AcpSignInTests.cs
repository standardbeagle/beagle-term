using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.AgentSignIn;

/// <summary>
/// D9 (P0): the daemon recognises a signed-out ACP agent and names what to run. Pure logic, so it is in a
/// gated namespace — never <c>.Acp.</c>, which the fast gate excludes.
/// </summary>
public class AcpSignInTests
{
    private static readonly AcpAuthMethod[] Methods =
    [
        new() { Id = "oauth", Name = "Sign in", Description = "Run `opencode auth login` in the terminal" },
        new() { Id = "key", Name = "API key" },
    ];

    // ---- recognition --------------------------------------------------------------------------

    [Fact]
    public void TheAcpAuthRequiredCode_IsRecognised_WhateverTheMessage()
    {
        Assert.True(AcpSignIn.IsAuthRequired(new AcpRpcErrorException(-32000, "whatever the agent says")));
        Assert.Equal(-32000, AcpSignIn.AuthRequiredCode);
    }

    [Theory]
    [InlineData("Authentication required")]
    [InlineData("auth_required")]
    [InlineData("You are not logged in")]
    [InlineData("Not signed in. Please sign in.")]
    [InlineData("401 Unauthorized")]
    [InlineData("Please log in to continue")]
    [InlineData("login required")]
    [InlineData("not authenticated")]
    [InlineData("UNAUTHENTICATED")]
    [InlineData("Request had invalid authentication credentials. Expected OAuth 2 access token.")]
    public void AnAgentThatSaysSoUnderAnotherCode_IsRecognised(string message)
        => Assert.True(AcpSignIn.IsAuthRequired(new AcpRpcErrorException(-32603, message)));

    [Theory]
    [InlineData("Internal error")]
    [InlineData("rate limited")]
    [InlineData("the author is required")]
    [InlineData(null)]
    public void OtherAgentErrors_AreNot(string? message)
        => Assert.False(AcpSignIn.IsAuthRequired(new AcpRpcErrorException(-32603, message)));

    [Fact]
    public void NonAgentFailures_AreNever_EvenWhenTheyMentionAuth()
    {
        // Only the agent's own JSON-RPC error is read: a pipe failure is not a sign-in problem.
        Assert.False(AcpSignIn.IsAuthRequired(new IOException("authentication required")));
        Assert.False(AcpSignIn.IsAuthRequired(new InvalidOperationException("ACP error: authentication required")));
        Assert.False(AcpSignIn.IsAuthRequired(null));
    }

    [Fact]
    public void AWrappedAuthError_IsRecognised()
        => Assert.True(AcpSignIn.IsAuthRequired(
            new InvalidOperationException("outer", new AcpRpcErrorException(-32000, "x"))));

    [Fact]
    public void SessionNew_AuthError_IsAuthRequired_WithOrWithoutMethods()
    {
        var ex = new AcpRpcErrorException(-32000, "Authentication required");
        Assert.Equal(AcpSignInReasons.AuthRequired, AcpSignIn.ClassifySessionNewFailure(ex, Methods));
        Assert.Equal(AcpSignInReasons.AuthRequired, AcpSignIn.ClassifySessionNewFailure(ex, []));
    }

    [Fact]
    public void SessionNew_RefusedAfterAuthMethods_IsSessionRefused()
        => Assert.Equal(AcpSignInReasons.SessionRefused,
            AcpSignIn.ClassifySessionNewFailure(new AcpRpcErrorException(-32603, "Internal error"), Methods));

    /// <summary>Agents list their methods to signed-in users too: with a reason of their own, that is what is wrong.</summary>
    [Theory]
    [InlineData(-32600, "Workspace Trust Required. Run `agent` in this folder first.")]
    [InlineData(-32603, "Your team has switched to another plan")]
    [InlineData(-32603, "Incorrect API key provided")]
    public void SessionNew_RefusedWithAReason_IsReportedAsThatReason(int code, string said)
        => Assert.Null(AcpSignIn.ClassifySessionNewFailure(new AcpRpcErrorException(code, said), Methods));

    [Fact]
    public void SessionNew_OtherFailures_AreNotSignIn()
    {
        // No methods listed: an ordinary refusal is reported as it was.
        Assert.Null(AcpSignIn.ClassifySessionNewFailure(new AcpRpcErrorException(-32603, "Internal error"), []));
        // The agent died or the handshake was cancelled: not an answer, so not a sign-in verdict.
        Assert.Null(AcpSignIn.ClassifySessionNewFailure(new IOException("ACP agent exited with code 1"), Methods));
        Assert.Null(AcpSignIn.ClassifySessionNewFailure(new OperationCanceledException(), Methods));
    }

    [Fact]
    public void AnAgentKnownToAlwaysHaveModels_WithoutOne_HasLostItsSignIn()
    {
        AcpConfigOption Setting(string id, params string[] values)
            => new() { Id = id, Category = id, Options = [.. values.Select(v => new AcpConfigOptionChoice { Value = v })] };
        var agy = AcpAgentRegistry.Find("agy");

        Assert.Equal("no-models", AcpSignIn.ClassifySession(agy, [Setting("mode", "default", "plan")]));
        Assert.Equal("no-models", AcpSignIn.ClassifySession(agy, [Setting("model")]));
        Assert.Null(AcpSignIn.ClassifySession(agy, [Setting("model", "gemini"), Setting("mode", "plan")]));
        // Another agent may have none to choose from and work well.
        Assert.Null(AcpSignIn.ClassifySession(AcpAgentRegistry.Find("codex"), []));
        Assert.Null(AcpSignIn.ClassifySession(null, []));
        Assert.Contains("Its sign-in has probably expired. Run `agy` in a terminal", AcpSignIn.For(AcpSignInReasons.NoModels, "agy", []).Message);
    }

    // ---- the registry's login commands --------------------------------------------------------

    [Theory]
    [InlineData("copilot", "copilot login")]
    [InlineData("agy", "agy")]
    [InlineData("opencode", "opencode auth login")]
    [InlineData("cursor", "agent login")]
    public void VerifiedAgents_NameTheirLoginCommand(string id, string login)
        => Assert.Equal(login, AcpAgentRegistry.Find(id)!.LoginCommand);

    [Fact]
    public void Codex_HasNoLoginCommand_UntilOneIsVerified()
        => Assert.Null(AcpAgentRegistry.Find("codex")!.LoginCommand);

    [Fact]
    public void TheLoginCommand_IsFoundByExecutableToo()
    {
        var signIn = AcpSignIn.For(AcpSignInReasons.AuthRequired, "/usr/local/bin/agent", []);
        Assert.Equal("cursor", signIn.AgentId);
        Assert.Equal("Cursor", signIn.AgentName);
        Assert.Equal("agent login", signIn.LoginCommand);
    }

    // ---- what the user is told ----------------------------------------------------------------

    [Fact]
    public void Message_NamesTheAgentAndTheCommand()
    {
        var signIn = AcpSignIn.For(AcpSignInReasons.AuthRequired, "copilot", Methods);
        Assert.Equal("GitHub Copilot CLI is signed out. Run `copilot login` in a terminal, then Retry.", signIn.Message);
    }

    [Fact]
    public void Message_WithoutAVerifiedCommand_FallsBackToTheAgentsMethods()
    {
        var signIn = AcpSignIn.For(AcpSignInReasons.AuthRequired, "codex", Methods);
        Assert.Null(signIn.LoginCommand);
        Assert.Equal("Codex is signed out. Run `opencode auth login` in the terminal; API key. Then Retry.", signIn.Message);
    }

    [Fact]
    public void Message_ForAnUnknownAgent_NamesItsProgram()
    {
        var signIn = AcpSignIn.For(AcpSignInReasons.AuthRequired, @"C:\tools\my-agent.cmd", []);
        Assert.Null(signIn.AgentId);
        Assert.Equal("my-agent", signIn.AgentName);
        Assert.Equal("my-agent is signed out. Sign it in from a terminal, then Retry.", signIn.Message);
    }

    [Fact]
    public void Message_ForSessionRefused_DoesNotClaimMoreThanTheAgentSaid()
        => Assert.StartsWith("opencode could not start a session and did not say why. It may need you to sign in.",
            AcpSignIn.For(AcpSignInReasons.SessionRefused, "opencode", Methods).Message);

    [Fact]
    public void TheMessage_CrossesBothScrubbers_Verbatim()
    {
        var signIn = AcpSignIn.For(AcpSignInReasons.AuthRequired, "opencode", Methods);
        var ex = new AcpSignedOutException(signIn, new AcpRpcErrorException(-32000, "__SECRET_INNER__"));
        Assert.IsAssignableFrom<AcpUserFacingException>(ex);
        Assert.Equal(signIn.Message, AcpService.PublicFailureText(ex));
        Assert.Equal(signIn.Message, ErrorSanitizer.ForClient(ex));
        Assert.DoesNotContain("__SECRET_INNER__", ErrorSanitizer.ForClient(ex));
    }

    [Fact]
    public void AgentErrors_KeepTheirPrefix_ForEveryExistingReader()
    {
        var ex = new AcpRpcErrorException(-32603, "rate limited");
        Assert.Equal("ACP error: rate limited", ex.Message);
        Assert.Equal("ACP error: rate limited", AcpService.PublicFailureText(ex));
    }

    // ---- the wire ------------------------------------------------------------------------------

    [Fact]
    public void TheWireShape_IsWhatTheChatReads()
    {
        var signIn = AcpSignIn.For(AcpSignInReasons.AuthRequired, "opencode", Methods);
        var json = JsonSerializer.SerializeToElement(signIn.ToWire("acp-1"));

        Assert.Equal("acp-1", json.GetProperty("sessionId").GetString());
        Assert.Equal("auth-required", json.GetProperty("reason").GetString());
        Assert.Equal("opencode", json.GetProperty("agentId").GetString());
        Assert.Equal("opencode", json.GetProperty("agentName").GetString());
        Assert.Equal("opencode auth login", json.GetProperty("loginCommand").GetString());
        Assert.Equal(signIn.Message, json.GetProperty("message").GetString());
        var methods = json.GetProperty("methods");
        Assert.Equal(2, methods.GetArrayLength());
        Assert.Equal("oauth", methods[0].GetProperty("id").GetString());
        Assert.Equal("Sign in", methods[0].GetProperty("name").GetString());
        Assert.Equal("Run `opencode auth login` in the terminal", methods[0].GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Null, methods[1].GetProperty("description").ValueKind);
    }

    [Fact]
    public void AnUnknownAgent_SendsNullIdAndCommand()
    {
        var json = JsonSerializer.SerializeToElement(
            AcpSignIn.For(AcpSignInReasons.AuthenticateFailed, "node", []).ToWire("s"));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("agentId").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("loginCommand").ValueKind);
        Assert.Equal("authenticate-failed", json.GetProperty("reason").GetString());
    }
}
