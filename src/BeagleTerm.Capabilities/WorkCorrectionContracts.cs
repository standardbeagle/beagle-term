using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// The user's word on whether something belongs to a piece of work. It beats every proof until the user takes it back, and
/// stays on the host it was made on, as the terminals and backlog items it speaks of do.
/// </summary>
/// <param name="Part"><c>pr:&lt;number&gt;</c>, <c>item:&lt;id&gt;</c>, <c>terminal:&lt;id&gt;</c> or <c>task:&lt;id&gt;</c>.</param>
/// <param name="Piece">The piece by its id (<see cref="WorkPiece.Id"/>); a terminal the backlog started is named by its item, here and in <paramref name="Part"/>.</param>
/// <param name="Belongs">False: it does not belong there, whatever proves it.</param>
/// <param name="At">Epoch ms. Of two that disagree the later one holds.</param>
/// <param name="Version">What <c>piece.correct</c> takes back as <c>seen</c>.</param>
public sealed record WorkCorrection(
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("part")] string Part,
    [property: JsonPropertyName("piece")] string Piece,
    [property: JsonPropertyName("belongs")] bool Belongs,
    [property: JsonPropertyName("at")] long At,
    [property: JsonPropertyName("version")] string Version)
{
    [JsonExtensionData] public UnknownFields? More { get; init; }
}

/// <summary>What <c>piece.correct</c> did.</summary>
/// <param name="Set">Null where the user's word was only taken back, or nothing had to change.</param>
/// <param name="Removed">What no longer holds because of it.</param>
public sealed record WorkCorrectionChange(
    [property: JsonPropertyName("set"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkCorrection? Set,
    [property: JsonPropertyName("removed")] IReadOnlyList<WorkCorrection> Removed);
