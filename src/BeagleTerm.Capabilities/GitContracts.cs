using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>Common base parameters for Git RPCs. The working directory is always explicit.</summary>
public record GitCwdRequest([property: JsonPropertyName("cwd")] string Cwd);
public sealed record GitPathsRequest(string Cwd, IReadOnlyList<string> Paths) : GitCwdRequest(Cwd);
public sealed record GitPatchRequest(string Cwd, string Patch) : GitCwdRequest(Cwd);
public sealed record GitCommitRequest(string Cwd, string Message, bool Amend = false) : GitCwdRequest(Cwd);
public sealed record GitDiffRequest(string Cwd, bool Staged = false, string? Path = null) : GitCwdRequest(Cwd);
public sealed record GitBlameRequest(string Cwd, string Path, int? StartLine = null, int? EndLine = null) : GitCwdRequest(Cwd);
public sealed record GitIndexRequest(string Cwd, int? Index = null) : GitCwdRequest(Cwd);
public sealed record GitStashPushRequest(string Cwd, string? Message = null, bool IncludeUntracked = false) : GitCwdRequest(Cwd);
public sealed record GitCountRequest(string Cwd, int Count = 50) : GitCwdRequest(Cwd);
public sealed record GitNameRequest(string Cwd, string Name) : GitCwdRequest(Cwd);
public sealed record GitTagCreateRequest(string Cwd, string Name, string? Message = null, string? Hash = null) : GitCwdRequest(Cwd);
public sealed record GitRefRequest(string Cwd, string Hash) : GitCwdRequest(Cwd);
public sealed record GitBisectStartRequest(string Cwd, string Bad, string Good) : GitCwdRequest(Cwd);
public sealed record GitPushRequest(string Cwd, string? Remote = null, string? Branch = null, bool SetUpstream = false) : GitCwdRequest(Cwd);
public sealed record GitPullRequest(string Cwd, string? Remote = null, string? Branch = null, bool Rebase = false) : GitCwdRequest(Cwd);
public sealed record GitFetchRequest(string Cwd, string? Remote = null, bool Prune = false) : GitCwdRequest(Cwd);
public sealed record GitBranchesRequest(string Cwd, bool All = false) : GitCwdRequest(Cwd);
public sealed record GitMergeRequest(string Cwd, string Branch, bool NoFf = false, bool Squash = false) : GitCwdRequest(Cwd);
public sealed record GitRebaseRequest(string Cwd, string Onto, bool Interactive = false) : GitCwdRequest(Cwd);
public sealed record GitConflictRequest(string Cwd, string Path, string? Side = null) : GitCwdRequest(Cwd);
public sealed record GitResolveFileRequest(string Cwd, string Path, string? Content = null) : GitCwdRequest(Cwd);
public sealed record GitRebaseTodoRequest(string Cwd, IReadOnlyList<GitRebaseTodoItem> Entries) : GitCwdRequest(Cwd);
public sealed record GitRebaseTodoItem(string Action, string Hash, string Subject);

public sealed record GitCommandResponse(bool Success, string? Output = null, string? Error = null);
public sealed record GitItemsResponse<T>(IReadOnlyList<T> Items);
public sealed record GitCommitDetailResponse(JsonElement? Commit, IReadOnlyList<JsonElement> FileStats);
