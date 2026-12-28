using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>signin:status</c> and <c>signin:set {on}</c>: whether Windows starts the app when the user signs in
/// (<see cref="SignInStart"/>). The desktop window's only: a paired device does not decide what this computer starts.
/// </summary>
internal sealed class SignInStartHandler(MessageSender sender, Func<bool> offered, SignInStart entry, string program) : IMessageHandler
{
    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("signin:status", p => Answer("signin:status", p, () => entry.Read(program)));
        register("signin:set", p =>
        {
            if (p.TryGetProperty("on", out var on) && on.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return Answer("signin:set", p, () => entry.Set(program, on.GetBoolean()));
            sender.ReplyError("signin:set", RequestIds.From(p), "Say whether to start at sign-in.");
            return Task.CompletedTask;
        });
    }

    private Task Answer(string type, JsonElement payload, Func<SignInStart.Status> act)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var status = offered() ? act() : new SignInStart.Status(false, false, null);
            sender.Reply(type, ids, new Dictionary<string, object?>
            {
                ["offered"] = status.Offered,
                ["on"] = status.On,
                ["heldBack"] = status.HeldBack,
            });
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            DiagnosticLog.Log($"[SignInStart] {type} failed: {ex.GetType().Name}");
            sender.ReplyError(type, ids, "Windows did not let BeagleTerm change what starts at sign-in. On a computer your "
                + "organization manages, this can be its rule. Nothing was changed.");
        }
        return Task.CompletedTask;
    }
}
