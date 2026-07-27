using System.Collections.Concurrent;
using BeagleTerm.App.Handlers;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Bridges SSH credential requests (passwords, key passphrases) to the frontend
/// via the message transport. When the SSH layer needs a credential, this service
/// sends an "auth:required" message to the frontend and blocks until "auth:response"
/// arrives (or timeout/cancel).
///
/// Thread-safe: multiple concurrent credential requests are supported via unique request IDs.
/// </summary>
internal sealed class CredentialPromptService
{
    private readonly MessageSender _sender;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pending = new();

    public CredentialPromptService(MessageSender sender)
    {
        _sender = sender;
    }

    /// <summary>
    /// Prompts the user for a credential via the frontend UI.
    /// Blocks until the user responds, cancels, or the timeout expires.
    /// </summary>
    /// <param name="prompt">Display text (e.g., "Password for user@host:", "Passphrase for ~/.ssh/id_rsa:")</param>
    /// <returns>The credential string entered by the user.</returns>
    /// <exception cref="OperationCanceledException">User cancelled or 60s timeout expired.</exception>
    public async Task<string> PromptAsync(string prompt, CancellationToken ct = default)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = tcs;

        try
        {
            _sender.Send("auth:required", new { requestId, prompt });

            // 60s timeout matches AuthDialog.svelte auto-cancel
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
            using var registration = timeoutCts.Token.Register(() =>
                tcs.TrySetCanceled(timeoutCts.Token));

            return await tcs.Task;
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    /// <summary>
    /// Called when the frontend sends "auth:response" with the user's credential.
    /// </summary>
    public void HandleResponse(string requestId, string? credential)
    {
        if (_pending.TryRemove(requestId, out var tcs))
        {
            if (credential is null)
                tcs.TrySetCanceled();
            else
                tcs.TrySetResult(credential);
        }
    }

    /// <summary>
    /// Called when the frontend sends "auth:cancel" (user dismissed the dialog).
    /// </summary>
    public void HandleCancel(string requestId)
    {
        if (_pending.TryRemove(requestId, out var tcs))
        {
            tcs.TrySetCanceled();
        }
    }

    /// <summary>
    /// Creates a <c>Func&lt;string, Task&lt;string&gt;&gt;</c> suitable for use as
    /// <see cref="WorkspaceConnection.PasswordProvider"/> or
    /// <see cref="SshPtyTransport.PasswordProvider"/>.
    /// </summary>
    public Func<string, Task<string>> CreatePasswordProvider()
    {
        return prompt => PromptAsync(prompt);
    }
}
