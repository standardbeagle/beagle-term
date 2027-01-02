using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Conversations;

/// <summary>
/// <c>conversations.list</c>: the wire of <see cref="ConversationList"/> (<c>bctl conversations</c>, the <c>conversation_list</c> MCP
/// tool). Only reads, so any authenticated client may ask.
/// </summary>
internal sealed class ConversationRpcHandler : RpcHandlerBase
{
    internal const string ListMethod = "conversations.list";
    private readonly ConversationList _list;

    public ConversationRpcHandler(ConversationList list)
    {
        _list = list;
        // A literal name, beside the const: bctl's capability test reads the daemon's source for it.
        Register("conversations.list", RpcWork.Plumbing, HandleListAsync);
    }

    private async Task HandleListAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var look = await Task.Run(_list.Look, ct).ConfigureAwait(false);
        // Made into JSON here: the wire leaves out what is null, and here null says that something is not known.
        await client.ReplyAsync(request, JsonSerializer.SerializeToElement(new
        {
            complete = look.Complete,
            problems = look.Problems,
            instance = BeagleTermPaths.InstanceName,
            conversations = look.Conversations.Select(c => new
            {
                provider = c.Agent, conversation = c.Id, earlier = c.Earlier, process = c.Process, folder = c.Folder,
                desktop = c.Desktop?.Id, detached = c.Desktop?.Detached, state = Wire(c.State), instance = c.Instance,
            }),
            unseen = look.Unseen.Select(u => new { process = u.Process, kind = u.Kind, host = u.Host, desktop = u.Desktop?.Id, detached = u.Desktop?.Detached, instance = u.Instance }),
        }), ct);
    }

    private static string Wire(ConversationState state) => JsonNamingPolicy.KebabCaseLower.ConvertName(state.ToString());
}
