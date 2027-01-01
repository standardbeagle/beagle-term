using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Two-way grids: a selection of result rows becomes <c>$sel</c>, and a cell edit becomes the exact <c>Set-*</c>
/// command that makes it (<see cref="BeagleTerm.PowerShell.ObjectEditMap"/>). Rows are named by their row id
/// (<c>ObjectData.Id</c>); the live objects behind them are the session's own (<c>ResultObjectIndex</c>), so a
/// caller can only ever select or describe what that session produced.
///
/// <list type="bullet">
/// <item><c>sm.grid.select { sessionManagerId, rowIds[] }</c> → <c>{ count, missing[] }</c>. Sets <c>$sel</c> now
/// if the runspace is free, else at the start of the next command's turn — it never waits on a running command.
/// An empty list clears it.</item>
/// <item><c>sm.grid.editable { sessionManagerId, rowIds[] }</c> → <c>{ cells: { rowId: [{ property, kind, values? }] } }</c>.</item>
/// <item><c>sm.grid.editPlan { sessionManagerId, rowId, property, value }</c> → <c>{ editable, command?, reason? }</c>.
/// Runs nothing: the client shows the command in a confirm card and runs it with <c>sm.exec</c>, so it is recorded
/// like anything typed.</item>
/// <item><c>sm.grid.details { sessionManagerId, rowId, path? }</c> → <c>{ properties }</c>: every member of the row's
/// object, for the info panel of a row that left some out (<c>ObjectData.Partial</c>). <c>path</c> names the file again
/// when the row is no longer retained.</item>
/// </list>
/// </summary>
internal sealed partial class SmRuntimeRpcHandler
{
    /// <summary>The most row ids one grid request may name.</summary>
    internal const int MaxGridRows = 10_000;

    private void RegisterGrid()
    {
        Register("sm.grid.select", RpcWork.Plumbing, HandleGridSelect);
        Register("sm.grid.editable", RpcWork.Plumbing, HandleGridEditable);
        Register("sm.grid.editPlan", RpcWork.Plumbing, HandleGridEditPlan);
        Register("sm.grid.styled", RpcWork.Plumbing, HandleGridStyled);
        Register("sm.grid.details", RpcWork.Plumbing, HandleGridDetails);
    }

    /// <summary>The most columns a styled render may name.</summary>
    internal const int MaxStyledColumns = 64;

    /// <summary>
    /// <c>sm.grid.styled { sessionManagerId, rowIds[], columns[], stylesheet }</c> → <c>{ html, rows, truncated,
    /// missing[], diagnostics[] }</c>: the rows through the user's Strata stylesheet, as HTML the projection built
    /// (never stylesheet text). The stylesheet travels with each request — the GUI's settings are its one home, so a
    /// hot reload is the next render — and its diagnostics come back with the render.
    /// </summary>
    private Task HandleGridStyled(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            if (ReadRowIds(request) is not { } rowIds || ReadColumns(request) is not { } columns)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"'rowIds' (at most {MaxGridRows}) and 'columns' (at most {MaxStyledColumns}) must be arrays of names", ct);
                return;
            }
            var css = request.GetStringParam("stylesheet");
            var sheet = BeagleTerm.PowerShell.Styling.ObjectStylesheet.Parse(css);
            var (render, missing) = sm.RenderStyled(rowIds, columns, css, sheet, Secrets.SecretText.RedactHtml, Secrets.SecretText.Redact);
            await client.WriteResponseAsync(request.Id, new
            {
                html = render.Html,
                rows = render.Rows,
                truncated = render.Truncated,
                missing,
                diagnostics = sheet.Diagnostics,
            }, ct);
        });

    /// <summary>The request's <c>columns</c>: absent is none (the first row's properties), else short names only.</summary>
    internal static List<string>? ReadColumns(JsonRpcRequest request)
    {
        var el = request.GetParam("columns");
        if (el is null || el.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return [];
        if (el.Value.ValueKind != JsonValueKind.Array || el.Value.GetArrayLength() > MaxStyledColumns) return null;
        var names = new List<string>();
        foreach (var c in el.Value.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.String || c.GetString() is not { Length: > 0 and <= 256 } name) return null;
            names.Add(name);
        }
        return names;
    }

    private Task HandleGridSelect(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            if (ReadRowIds(request) is not { } rowIds)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"'rowIds' must be an array of at most {MaxGridRows} row ids", ct);
                return;
            }
            var (count, missing) = sm.SetSelection(rowIds);
            await client.WriteResponseAsync(request.Id, new { count, missing, variable = SessionManagerInstance.SelectionVariable }, ct);
        });

    private Task HandleGridEditable(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            if (ReadRowIds(request) is not { } rowIds)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"'rowIds' must be an array of at most {MaxGridRows} row ids", ct);
                return;
            }
            await client.WriteResponseAsync(request.Id, new { cells = sm.GetEditableCells(rowIds) }, ct);
        });

    /// <summary>The longest path a details request may name (Windows' own limit).</summary>
    internal const int MaxDetailsPath = 32_767;

    private Task HandleGridDetails(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            var path = request.GetStringParam("path");
            if (request.GetStringParam("rowId") is not { Length: > 0 and <= 128 } rowId || path?.Length > MaxDetailsPath)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "'rowId' must be a row id, and 'path' a path", ct);
                return;
            }
            if (sm.GetRowDetails(rowId, path) is not { } row)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "That item is no longer there", ct);
                return;
            }
            await client.WriteResponseAsync(request.Id, new { properties = Secrets.SecretText.Redact(row).Properties }, ct);
        });

    private Task HandleGridEditPlan(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            var rowId = request.GetStringParam("rowId");
            var property = request.GetStringParam("property");
            if (string.IsNullOrEmpty(rowId) || string.IsNullOrEmpty(property))
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "'rowId' and 'property' are required", ct);
                return;
            }
            var value = request.GetParam("value") switch
            {
                { ValueKind: JsonValueKind.String } s => s.GetString(),
                { ValueKind: JsonValueKind.True } => "true",
                { ValueKind: JsonValueKind.False } => "false",
                { ValueKind: JsonValueKind.Number } n => n.GetRawText(),
                _ => "",
            };
            var plan = sm.PlanCellEdit(rowId, property, value);
            await client.WriteResponseAsync(request.Id, new
            {
                editable = plan.Editable,
                command = plan.Command,
                reason = plan.Reason,
            }, ct);
        });

    /// <summary>The request's <c>rowIds</c>, or null when absent, not an array of strings, or too many.</summary>
    internal static List<string>? ReadRowIds(JsonRpcRequest request)
    {
        if (request.GetParam("rowIds") is not { ValueKind: JsonValueKind.Array } array) return null;
        if (array.GetArrayLength() > MaxGridRows) return null;
        var ids = new List<string>(array.GetArrayLength());
        foreach (var el in array.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String || el.GetString() is not { Length: > 0 and <= 128 } id) return null;
            ids.Add(id);
        }
        return ids;
    }
}
