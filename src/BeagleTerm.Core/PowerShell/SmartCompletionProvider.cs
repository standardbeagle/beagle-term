using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Provides type-specific smart completions for pipeline contexts.
/// Generates contextual filter, property, and sort suggestions based on upstream output types.
/// </summary>
public sealed class SmartCompletionProvider
{
    private const int MaxSmartCompletions = 15;
    private const int MaxPipelineCommandCompletions = 30;

    /// <summary>
    /// Type-specific completion templates for Where-Object filters.
    /// Key: short type name (e.g., "FileInfo"), Value: list of (completionText, toolTip) tuples.
    /// </summary>
    private static readonly Dictionary<string, List<(string Text, string ToolTip)>> WhereObjectPatterns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FileInfo"] =
        [
            ("{ $_.Extension -eq '.txt' }", "Filter by .txt extension"),
            ("{ $_.Extension -eq '.log' }", "Filter by .log extension"),
            ("{ $_.Extension -eq '.cs' }", "Filter by .cs extension"),
            ("{ $_.Extension -eq '.json' }", "Filter by .json extension"),
            ("{ $_.Length -gt 1MB }", "Files larger than 1MB"),
            ("{ $_.Length -eq 0 }", "Empty files (zero bytes)"),
            ("{ $_.LastWriteTime -gt (Get-Date).AddDays(-7) }", "Modified in last 7 days"),
            ("{ $_.LastWriteTime -gt (Get-Date).AddDays(-1) }", "Modified in last 24 hours"),
            ("{ $_.Name -match 'pattern' }", "Filter by name regex pattern"),
            ("{ $_.Name -like '*.txt' }", "Filter by name wildcard"),
            ("{ -not $_.PSIsContainer }", "Files only (exclude directories)"),
            ("{ $_.IsReadOnly }", "Read-only files"),
            ("{ $_.Attributes -band [IO.FileAttributes]::Hidden }", "Hidden files"),
        ],
        ["DirectoryInfo"] =
        [
            ("{ $_.Name -match 'pattern' }", "Filter by directory name"),
            ("{ $_.LastWriteTime -gt (Get-Date).AddDays(-7) }", "Modified in last 7 days"),
            ("{ $_.GetFiles().Count -gt 0 }", "Non-empty directories"),
            ("{ $_.Name -notmatch '^\\..*' }", "Exclude dot-directories"),
        ],
        ["Process"] =
        [
            ("{ $_.CPU -gt 10 }", "Processes using >10s CPU time"),
            ("{ $_.WorkingSet64 -gt 100MB }", "Processes using >100MB memory"),
            ("{ $_.Name -match 'pattern' }", "Filter by process name"),
            ("{ $_.Responding -eq $false }", "Not responding processes"),
            ("{ $_.MainWindowTitle -ne '' }", "GUI processes with a window"),
            ("{ $_.Id -eq 1234 }", "Filter by specific PID"),
            ("{ $_.StartTime -gt (Get-Date).AddHours(-1) }", "Started in last hour"),
            ("{ $_.Threads.Count -gt 10 }", "Processes with >10 threads"),
            ("{ $_.PriorityClass -eq 'High' }", "High priority processes"),
        ],
        ["ServiceController"] =
        [
            ("{ $_.Status -eq 'Running' }", "Running services"),
            ("{ $_.Status -eq 'Stopped' }", "Stopped services"),
            ("{ $_.StartType -eq 'Automatic' }", "Auto-start services"),
            ("{ $_.StartType -eq 'Disabled' }", "Disabled services"),
            ("{ $_.StartType -eq 'Manual' }", "Manual start services"),
            ("{ $_.Name -match 'pattern' }", "Filter by service name"),
            ("{ $_.DisplayName -match 'pattern' }", "Filter by display name"),
            ("{ $_.DependentServices.Count -gt 0 }", "Services with dependents"),
            ("{ $_.CanStop }", "Services that can be stopped"),
        ],
        ["String"] =
        [
            ("{ $_ -match 'pattern' }", "Lines matching regex"),
            ("{ $_ -notmatch 'pattern' }", "Lines not matching regex"),
            ("{ $_.Length -gt 0 }", "Non-empty lines"),
            ("{ $_.Trim() -ne '' }", "Non-blank lines"),
            ("{ $_ -like '*keyword*' }", "Lines containing keyword"),
        ],
        ["PSModuleInfo"] =
        [
            ("{ $_.Name -match 'pattern' }", "Filter by module name"),
            ("{ $_.Version -gt '1.0' }", "Modules newer than v1.0"),
            ("{ $_.ModuleType -eq 'Script' }", "Script modules only"),
            ("{ $_.ExportedCommands.Count -gt 0 }", "Modules with exported commands"),
        ],
        ["CommandInfo"] =
        [
            ("{ $_.CommandType -eq 'Cmdlet' }", "Cmdlets only"),
            ("{ $_.CommandType -eq 'Function' }", "Functions only"),
            ("{ $_.CommandType -eq 'Alias' }", "Aliases only"),
            ("{ $_.Name -match 'pattern' }", "Filter by command name"),
            ("{ $_.Module -ne $null }", "Commands from modules"),
        ],
        ["DateTime"] =
        [
            ("{ $_ -gt (Get-Date).AddDays(-1) }", "In the last day"),
            ("{ $_.DayOfWeek -eq 'Monday' }", "Mondays only"),
        ],
        ["BeagleGitCommit"] =
        [
            ("{ $_.Author -match 'pattern' }", "Filter by commit author"),
            ("{ $_.Subject -match 'pattern' }", "Filter by commit subject"),
            ("{ $_.AuthorDate -gt (Get-Date).AddDays(-7) }", "Commits in last 7 days"),
            ("{ $_.AuthorDate -gt (Get-Date).AddDays(-30) }", "Commits in last 30 days"),
            ("{ $_.Tags.Count -gt 0 }", "Tagged commits"),
            ("{ $_.Parents.Count -gt 1 }", "Merge commits"),
            ("{ $_.Hash -match '^abc' }", "Filter by hash prefix"),
            ("{ $_.Branches -contains 'main' }", "Commits on main branch"),
        ],
        ["BeagleGitBranch"] =
        [
            ("{ $_.IsCurrent }", "Current branch"),
            ("{ -not $_.IsRemote }", "Local branches only"),
            ("{ $_.IsRemote }", "Remote branches only"),
            ("{ $_.AheadCount -gt 0 }", "Branches ahead of tracking"),
            ("{ $_.BehindCount -gt 0 }", "Branches behind tracking"),
            ("{ $_.Name -match 'feature' }", "Feature branches"),
            ("{ $_.Name -match 'fix' }", "Fix branches"),
            ("{ $_.TrackingBranch -ne $null }", "Branches with tracking"),
        ],
        ["BeagleGitStash"] =
        [
            ("{ $_.Message -match '' }", "Filter by stash message"),
            ("{ $_.Branch -eq '' }", "Filter by branch name"),
            ("{ $_.Index -eq 0 }", "Filter by stash index"),
            ("{ $_.Date -gt (Get-Date).AddDays(-7) }", "Stashes in last 7 days"),
        ],
        ["BeagleGitReflog"] =
        [
            ("{ $_.Action -eq 'commit' }", "Commit actions"),
            ("{ $_.Action -eq 'checkout' }", "Checkout actions"),
            ("{ $_.Action -eq 'merge' }", "Merge actions"),
            ("{ $_.Action -eq 'rebase' }", "Rebase actions"),
            ("{ $_.Message -match '' }", "Filter by reflog message"),
            ("{ $_.Date -gt (Get-Date).AddDays(-7) }", "Reflog entries in last 7 days"),
        ],
        ["BeagleGitTag"] =
        [
            ("{ $_.Name -match '' }", "Filter by tag name"),
            ("{ $_.IsAnnotated -eq $true }", "Annotated tags only"),
            ("{ $_.Tagger -match '' }", "Filter by tagger name"),
            ("{ $_.Date -gt (Get-Date).AddDays(-30) }", "Tags in last 30 days"),
        ],
        ["BeagleApiResponse"] =
        [
            ("{ $_.StatusCode -eq 200 }", "Successful responses"),
            ("{ $_.StatusCode -ge 400 }", "Error responses"),
            ("{ $_.StatusCode -ge 500 }", "Server error responses"),
            ("{ $_.ContentType -match 'json' }", "JSON responses"),
            ("{ $_.ContentType -match 'xml' }", "XML responses"),
            ("{ $_.Body -ne $null }", "Responses with body"),
            ("{ $_.Duration -ne '' }", "Responses with timing"),
        ],
        ["BeagleApiSession"] =
        [
            ("{ $_.Name -match 'pattern' }", "Filter by session name"),
            ("{ $_.BaseUrl -match 'pattern' }", "Filter by base URL"),
            ("{ $_.Auth -eq 'Bearer' }", "Sessions with Bearer auth"),
            ("{ $_.Auth -eq 'None' }", "Sessions without auth"),
        ],
        ["BeagleApiHistory"] =
        [
            ("{ $_.StatusCode -ge 400 }", "Failed requests"),
            ("{ $_.StatusCode -eq 200 }", "Successful requests"),
            ("{ $_.Method -eq 'GET' }", "GET requests"),
            ("{ $_.Method -eq 'POST' }", "POST requests"),
            ("{ $_.Url -match 'pattern' }", "Filter by URL"),
            ("{ $_.Timestamp -gt (Get-Date).AddMinutes(-30) }", "Requests in last 30 minutes"),
        ],
        ["BeagleDbQueryResult"] =
        [
            ("{ $_.RowCount -gt 0 }", "Results with rows"),
            ("{ $_.RowCount -eq 0 }", "Empty results"),
            ("{ $_.ExecutionTime -gt '00:00:01' }", "Queries over 1 second"),
            ("{ $_.AffectedRows -gt 0 }", "Queries that modified rows"),
            ("{ $_.IsNonQuery }", "Non-query results (INSERT/UPDATE/DELETE)"),
            ("{ $_.Error -ne $null }", "Queries with errors"),
            ("{ $_.Error -eq $null }", "Successful queries"),
        ],
        ["BeagleDbSession"] =
        [
            ("{ $_.Name -match 'pattern' }", "Filter by connection name"),
            ("{ $_.Provider -eq 'SQLite' }", "SQLite connections"),
            ("{ $_.Provider -eq 'PostgreSQL' }", "PostgreSQL connections"),
            ("{ $_.IsConnected }", "Connected sessions"),
            ("{ -not $_.IsConnected }", "Disconnected sessions"),
            ("{ $_.Database -match 'pattern' }", "Filter by database name"),
        ],
        ["BeagleDbTable"] =
        [
            ("{ $_.Name -match 'pattern' }", "Filter by table name"),
            ("{ $_.Schema -eq 'dbo' }", "Filter by schema"),
            ("{ $_.TableType -eq 'TABLE' }", "Tables only"),
            ("{ $_.TableType -eq 'VIEW' }", "Views only"),
            ("{ $_.RowCount -gt 1000 }", "Tables with over 1000 rows"),
            ("{ $_.RowCount -eq 0 }", "Empty tables"),
        ],
        ["BeagleFileEntry"] =
        [
            ("{ $_.Extension -eq '.cs' }", "Filter by .cs extension"),
            ("{ $_.Extension -eq '.json' }", "Filter by .json extension"),
            ("{ $_.Size -gt 1MB }", "Files larger than 1MB"),
            ("{ $_.Modified -gt (Get-Date).AddDays(-7) }", "Modified in last 7 days"),
            ("{ $_.IsDirectory }", "Directories only"),
            ("{ -not $_.IsDirectory }", "Files only"),
            ("{ $_.IsHidden }", "Hidden files"),
            ("{ $_.IsSymlink }", "Symlinks"),
            ("{ $_.Name -match 'pattern' }", "Filter by name pattern"),
        ],
        ["BeagleFileSearchResult"] =
        [
            ("{ $_.MatchLine -match 'pattern' }", "Filter by match line content"),
            ("{ $_.MatchLineNumber -gt 0 -and $_.MatchLineNumber -lt 100 }", "Line number range"),
            ("{ $_.Size -gt 1MB }", "Files larger than 1MB"),
            ("{ $_.Extension -eq '.cs' }", "Filter by extension"),
        ],
        ["BeagleDiskUsageEntry"] =
        [
            ("{ $_.Size -gt 100MB }", "Entries larger than 100MB"),
            ("{ $_.FileCount -gt 100 }", "Entries with over 100 files"),
            ("{ $_.DirectoryCount -gt 10 }", "Entries with over 10 directories"),
            ("{ $_.Depth -eq 0 }", "Top-level entries only"),
            ("{ $_.Name -match 'pattern' }", "Filter by name"),
        ],
        ["BeagleProcessEntry"] =
        [
            ("{ $_.CpuPercent -gt 10 }", "Processes using >10% CPU"),
            ("{ $_.MemoryResident -gt 100MB }", "Processes using >100MB memory"),
            ("{ $_.MemoryResident -gt 1GB }", "Processes using >1GB memory"),
            ("{ $_.Name -match 'pattern' }", "Filter by process name"),
            ("{ $_.Status -eq 'Running' }", "Running processes"),
            ("{ $_.Status -eq 'Sleeping' }", "Sleeping processes"),
            ("{ $_.Status -eq 'Zombie' }", "Zombie processes"),
            ("{ $_.User -match 'root' }", "Root-owned processes"),
            ("{ $_.ThreadCount -gt 10 }", "Processes with >10 threads"),
            ("{ $_.HandleCount -gt 100 }", "Processes with >100 handles"),
            ("{ $_.Uptime -gt '01:00:00' }", "Processes running >1 hour"),
            ("{ $_.CommandLine -match 'pattern' }", "Filter by command line"),
        ],
        ["BeagleServiceEntry"] =
        [
            ("{ $_.Status -eq 'Running' }", "Running services"),
            ("{ $_.MemoryBytes -gt 100MB }", "Services using >100MB"),
            ("{ $_.CpuPercent -gt 5 }", "Services using >5% CPU"),
            ("{ $_.StartType -eq 'Automatic' }", "Auto-start services"),
            ("{ $_.Name -match 'pattern' }", "Filter by name"),
        ],
        ["BeagleServiceLog"] =
        [
            ("{ $_.Level -eq 'Error' }", "Error log entries"),
            ("{ $_.Level -eq 'Warning' }", "Warning entries"),
            ("{ $_.Message -match 'pattern' }", "Filter by message"),
        ],
        ["BeagleConnectionEntry"] =
        [
            ("{ $_.State -eq 'Established' }", "Established connections"),
            ("{ $_.State -eq 'Listen' }", "Listening sockets"),
            ("{ $_.Protocol -match 'Tcp' }", "TCP connections"),
            ("{ $_.RemotePort -eq 443 }", "HTTPS connections"),
            ("{ $_.ProcessName -match 'pattern' }", "Filter by process name"),
        ],
        ["BeagleListenerEntry"] =
        [
            ("{ $_.Port -lt 1024 }", "Well-known ports"),
            ("{ $_.ProcessName -match 'pattern' }", "Filter by process name"),
        ],
        ["BeagleInterfaceEntry"] =
        [
            ("{ $_.IsUp -eq $true }", "Active interfaces"),
            ("{ $_.Speed -gt 1000000000 }", "Gigabit+ interfaces"),
        ],
        ["BeaglePingResult"] =
        [
            ("{ $_.Success -eq $true }", "Successful pings"),
            ("{ $_.RoundtripMs -gt 100 }", "High latency pings"),
        ],
        ["BeagleTraceHop"] =
        [
            ("{ $_.TimedOut -eq $false }", "Responsive hops"),
            ("{ $_.RoundtripMs -gt 50 }", "Slow hops"),
        ],
        ["BeaglePortTestResult"] =
        [
            ("{ $_.IsOpen -eq $true }", "Open ports"),
            ("{ $_.IsOpen -eq $false }", "Closed ports"),
        ],
        ["BeagleCodeSymbol"] =
        [
            ("{ $_.Kind -eq 'Class' }", "Classes only"),
            ("{ $_.Kind -eq 'Method' }", "Methods only"),
            ("{ $_.IsStatic -eq $true }", "Static members"),
            ("{ $_.Visibility -eq 'public' }", "Public symbols"),
            ("{ $_.Language -eq 'CSharp' }", "C# symbols"),
        ],
        ["BeagleCodeFunction"] =
        [
            ("{ $_.CyclomaticComplexity -gt 10 }", "Complex functions (CC > 10)"),
            ("{ $_.LinesOfCode -gt 50 }", "Long functions (> 50 lines)"),
            ("{ $_.IsAsync -eq $true }", "Async functions"),
            ("{ $_.NestingDepth -gt 3 }", "Deeply nested functions"),
            ("{ $_.ParameterCount -gt 3 }", "Functions with many parameters"),
        ],
        ["BeagleCodeType"] =
        [
            ("{ $_.Kind -eq 'Class' }", "Classes"),
            ("{ $_.Kind -eq 'Interface' }", "Interfaces"),
            ("{ $_.IsAbstract -eq $true }", "Abstract types"),
            ("{ $_.MemberCount -gt 20 }", "Large types (> 20 members)"),
            ("{ $_.MethodCount -gt 10 }", "Types with many methods"),
        ],
        ["BeagleCodeSearchResult"] =
        [
            ("{ $_.Language -eq 'CSharp' }", "C# matches"),
            ("{ $_.EnclosingSymbol -ne $null }", "Matches inside symbols"),
        ],
        ["BeagleCodeComplexity"] =
        [
            ("{ $_.MaxComplexity -gt 10 }", "High max complexity"),
            ("{ $_.FunctionCount -gt 10 }", "Many functions"),
            ("{ $_.CommentLines -eq 0 }", "No comments"),
        ],
    };

    /// <summary>
    /// Type-specific property lists for Select-Object.
    /// </summary>
    private static readonly Dictionary<string, List<(string Text, string ToolTip)>> SelectObjectProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FileInfo"] =
        [
            ("Name", "File name"),
            ("FullName", "Full path"),
            ("Extension", "File extension"),
            ("Length", "File size in bytes"),
            ("LastWriteTime", "Last modified time"),
            ("CreationTime", "Creation time"),
            ("LastAccessTime", "Last access time"),
            ("Directory", "Parent directory"),
            ("IsReadOnly", "Read-only flag"),
            ("Attributes", "File attributes"),
        ],
        ["DirectoryInfo"] =
        [
            ("Name", "Directory name"),
            ("FullName", "Full path"),
            ("LastWriteTime", "Last modified time"),
            ("CreationTime", "Creation time"),
            ("Parent", "Parent directory"),
            ("Root", "Root directory"),
        ],
        ["Process"] =
        [
            ("Id", "Process ID"),
            ("Name", "Process name (alias: ProcessName)"),
            ("CPU", "CPU time in seconds"),
            ("WorkingSet64", "Memory usage in bytes"),
            ("StartTime", "Process start time"),
            ("MainWindowTitle", "Main window title"),
            ("Path", "Executable path"),
            ("Responding", "Whether process is responding"),
            ("PriorityClass", "Process priority class"),
            ("Threads", "Thread collection"),
            ("Handles", "Handle count (alias: HandleCount)"),
        ],
        ["ServiceController"] =
        [
            ("Name", "Service name"),
            ("DisplayName", "Display name"),
            ("Status", "Service status"),
            ("StartType", "Start type (Auto/Manual/Disabled)"),
            ("DependentServices", "Services that depend on this"),
            ("ServicesDependedOn", "Services this depends on"),
            ("CanStop", "Whether service can be stopped"),
            ("CanPauseAndContinue", "Whether service can pause"),
            ("MachineName", "Computer name"),
        ],
        ["PSModuleInfo"] =
        [
            ("Name", "Module name"),
            ("Version", "Module version"),
            ("Author", "Module author"),
            ("Description", "Module description"),
            ("Path", "Module path"),
            ("ModuleType", "Module type (Script/Binary/Manifest)"),
            ("ExportedCommands", "Exported commands"),
        ],
        ["CommandInfo"] =
        [
            ("Name", "Command name"),
            ("CommandType", "Command type (Cmdlet/Function/Alias)"),
            ("Module", "Parent module"),
            ("Definition", "Command definition"),
            ("Parameters", "Parameter dictionary"),
            ("OutputType", "Declared output types"),
        ],
        ["BeagleGitCommit"] =
        [
            ("ShortHash", "Short commit hash"),
            ("Subject", "Commit subject line"),
            ("Author", "Author name"),
            ("AuthorEmail", "Author email"),
            ("AuthorDate", "Author date"),
            ("Parents", "Parent commit hashes"),
            ("Tags", "Associated tags"),
            ("Branches", "Associated branches"),
            ("Body", "Full commit body"),
        ],
        ["BeagleGitBranch"] =
        [
            ("Name", "Branch name"),
            ("IsCurrent", "Is the current branch"),
            ("IsRemote", "Is a remote branch"),
            ("TrackingBranch", "Remote tracking branch"),
            ("AheadCount", "Commits ahead of tracking"),
            ("BehindCount", "Commits behind tracking"),
            ("LastCommitHash", "Latest commit hash"),
            ("LastCommitSubject", "Latest commit subject"),
            ("LastCommitDate", "Latest commit date"),
        ],
        ["BeagleGitStash"] =
        [
            ("Index", "Stash index"),
            ("Message", "Stash message"),
            ("Branch", "Branch stash was created on"),
            ("Date", "Stash creation date"),
            ("Hash", "Stash commit hash"),
        ],
        ["BeagleGitReflog"] =
        [
            ("Hash", "Full commit hash"),
            ("ShortHash", "Short commit hash"),
            ("Action", "Reflog action type"),
            ("Message", "Reflog message"),
            ("Date", "Entry date"),
            ("Ref", "Reference name"),
        ],
        ["BeagleGitTag"] =
        [
            ("Name", "Tag name"),
            ("Hash", "Tag commit hash"),
            ("Tagger", "Tagger name"),
            ("TaggerEmail", "Tagger email"),
            ("Date", "Tag date"),
            ("Message", "Tag message"),
            ("IsAnnotated", "Whether tag is annotated"),
        ],
        ["BeagleApiResponse"] =
        [
            ("StatusCode", "HTTP status code"),
            ("StatusDescription", "Status description"),
            ("Method", "HTTP method"),
            ("Url", "Request URL"),
            ("ContentType", "Response content type"),
            ("ContentLength", "Response content length"),
            ("Duration", "Request duration"),
            ("Body", "Response body"),
            ("RawBody", "Raw response body string"),
            ("Headers", "Response headers"),
        ],
        ["BeagleApiSession"] =
        [
            ("Name", "Session name"),
            ("BaseUrl", "Base URL"),
            ("Auth", "Authentication strategy"),
            ("HeaderCount", "Default header count"),
            ("Created", "Creation timestamp"),
        ],
        ["BeagleApiHistory"] =
        [
            ("Id", "History entry ID"),
            ("Timestamp", "Request timestamp"),
            ("Method", "HTTP method"),
            ("Url", "Request URL"),
            ("StatusCode", "Response status code"),
            ("Duration", "Request duration"),
        ],
        ["BeagleDbQueryResult"] =
        [
            ("RowCount", "Number of rows returned"),
            ("AffectedRows", "Number of rows affected"),
            ("ExecutionTime", "Query execution time"),
            ("Query", "SQL query text"),
            ("Columns", "Column definitions"),
            ("Rows", "Result rows"),
            ("IsNonQuery", "Whether this was a non-query"),
            ("Error", "Error message if failed"),
        ],
        ["BeagleDbSession"] =
        [
            ("Name", "Connection name"),
            ("Provider", "Database provider"),
            ("Database", "Database name"),
            ("Server", "Server address"),
            ("IsConnected", "Connection status"),
            ("ServerVersion", "Server version"),
            ("Created", "Creation timestamp"),
        ],
        ["BeagleDbTable"] =
        [
            ("Name", "Table name"),
            ("Schema", "Schema name"),
            ("TableType", "Table or view"),
            ("ColumnCount", "Number of columns"),
            ("RowCount", "Number of rows"),
            ("Columns", "Column definitions"),
        ],
        ["BeagleFileEntry"] =
        [
            ("Name", "File or directory name"),
            ("FullPath", "Full path"),
            ("Size", "Size in bytes"),
            ("SizeHuman", "Human-readable size"),
            ("Modified", "Last modified time"),
            ("Created", "Creation time"),
            ("Extension", "File extension"),
            ("MimeType", "MIME type"),
            ("IsDirectory", "Is a directory"),
            ("IsSymlink", "Is a symbolic link"),
            ("IsHidden", "Is hidden"),
            ("Permissions", "Unix permissions"),
        ],
        ["BeagleFileSearchResult"] =
        [
            ("Name", "File name"),
            ("FullPath", "Full path"),
            ("Size", "Size in bytes"),
            ("SizeHuman", "Human-readable size"),
            ("Modified", "Last modified time"),
            ("Extension", "File extension"),
            ("MatchLine", "Matching line content"),
            ("MatchLineNumber", "Matching line number"),
        ],
        ["BeagleDiskUsageEntry"] =
        [
            ("Name", "Directory name"),
            ("Path", "Full path"),
            ("Size", "Size in bytes"),
            ("SizeHuman", "Human-readable size"),
            ("FileCount", "Number of files"),
            ("DirectoryCount", "Number of directories"),
            ("Depth", "Directory depth"),
        ],
        ["BeagleProcessEntry"] =
        [
            ("Name", "Process name"),
            ("Id", "Process ID"),
            ("CpuPercent", "CPU usage percentage"),
            ("MemoryResident", "Resident memory (bytes)"),
            ("MemoryVirtual", "Virtual memory (bytes)"),
            ("MemoryPercent", "Memory usage percentage"),
            ("ThreadCount", "Thread count"),
            ("HandleCount", "Handle/FD count"),
            ("User", "Process owner"),
            ("Status", "Process status"),
            ("StartTime", "Start time"),
            ("Uptime", "Time since start"),
            ("CommandLine", "Full command line"),
            ("ExecutablePath", "Executable path"),
            ("ParentId", "Parent process ID"),
            ("Priority", "Process priority"),
        ],
        ["BeagleServiceEntry"] =
        [
            ("Name", "Service name"),
            ("DisplayName", "Display name"),
            ("Status", "Service status"),
            ("StartType", "Start type"),
            ("Pid", "Process ID"),
            ("MemoryBytes", "Memory usage (bytes)"),
            ("CpuPercent", "CPU usage percentage"),
            ("User", "Service owner"),
            ("Uptime", "Time since start"),
            ("Description", "Service description"),
            ("Ports", "Listening ports"),
            ("ExecStart", "Executable command"),
        ],
        ["BeagleServiceLog"] =
        [
            ("Timestamp", "Log timestamp"),
            ("Level", "Log level"),
            ("Message", "Log message"),
            ("Unit", "Systemd unit name"),
        ],
        ["BeagleConnectionEntry"] =
        [
            ("Protocol", "Network protocol"),
            ("LocalAddress", "Local address"),
            ("LocalPort", "Local port"),
            ("RemoteAddress", "Remote address"),
            ("RemotePort", "Remote port"),
            ("State", "Connection state"),
            ("ProcessId", "Process ID"),
            ("ProcessName", "Process name"),
        ],
        ["BeagleListenerEntry"] =
        [
            ("Protocol", "Network protocol"),
            ("Address", "Listening address"),
            ("Port", "Listening port"),
            ("ProcessId", "Process ID"),
            ("ProcessName", "Process name"),
            ("ServiceName", "Service name"),
        ],
        ["BeagleInterfaceEntry"] =
        [
            ("Name", "Interface name"),
            ("MacAddress", "MAC address"),
            ("IPv4Address", "IPv4 address"),
            ("IPv6Address", "IPv6 address"),
            ("Speed", "Link speed"),
            ("BytesSent", "Bytes sent"),
            ("BytesReceived", "Bytes received"),
            ("IsUp", "Interface is up"),
        ],
        ["BeaglePingResult"] =
        [
            ("Target", "Ping target"),
            ("Address", "Resolved address"),
            ("RoundtripMs", "Round-trip time (ms)"),
            ("Ttl", "Time to live"),
            ("Success", "Ping succeeded"),
            ("Sequence", "Sequence number"),
        ],
        ["BeagleTraceHop"] =
        [
            ("HopNumber", "Hop number"),
            ("Address", "Hop address"),
            ("Hostname", "Hop hostname"),
            ("RoundtripMs", "Round-trip time (ms)"),
            ("TimedOut", "Hop timed out"),
        ],
        ["BeaglePortTestResult"] =
        [
            ("Host", "Target host"),
            ("Port", "Target port"),
            ("IsOpen", "Port is open"),
            ("Protocol", "Protocol"),
            ("ServiceName", "Service name"),
            ("ResponseTimeMs", "Response time (ms)"),
        ],
        ["BeagleCodeSymbol"] =
        [
            ("Name", "Symbol name"),
            ("Kind", "Symbol kind"),
            ("Language", "Language"),
            ("FilePath", "File path"),
            ("Line", "Line number"),
            ("Visibility", "Access modifier"),
            ("IsStatic", "Is static member"),
        ],
        ["BeagleCodeFunction"] =
        [
            ("Name", "Function name"),
            ("Signature", "Full signature"),
            ("CyclomaticComplexity", "Cyclomatic complexity"),
            ("NestingDepth", "Max nesting depth"),
            ("LinesOfCode", "Lines of code"),
            ("ParameterCount", "Parameter count"),
            ("IsAsync", "Is async"),
            ("ReturnType", "Return type"),
        ],
        ["BeagleCodeType"] =
        [
            ("Name", "Type name"),
            ("Kind", "Type kind"),
            ("MemberCount", "Total members"),
            ("MethodCount", "Method count"),
            ("PropertyCount", "Property count"),
            ("BaseType", "Base type"),
            ("Interfaces", "Implemented interfaces"),
        ],
        ["BeagleCodeSearchResult"] =
        [
            ("FilePath", "File path"),
            ("Line", "Line number"),
            ("MatchText", "Matched text"),
            ("ContextBefore", "Context before"),
            ("ContextAfter", "Context after"),
            ("EnclosingSymbol", "Enclosing symbol"),
        ],
        ["BeagleCodeComplexity"] =
        [
            ("FilePath", "File path"),
            ("TotalLines", "Total lines"),
            ("CodeLines", "Code lines"),
            ("CommentLines", "Comment lines"),
            ("FunctionCount", "Function count"),
            ("MaxComplexity", "Max complexity"),
            ("AvgComplexity", "Average complexity"),
        ],
    };

    /// <summary>
    /// Type-specific sort properties for Sort-Object.
    /// </summary>
    private static readonly Dictionary<string, List<(string Text, string ToolTip)>> SortObjectProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FileInfo"] =
        [
            ("Name", "Sort by file name"),
            ("Length", "Sort by file size"),
            ("Extension", "Sort by file extension"),
            ("LastWriteTime", "Sort by last modified"),
            ("CreationTime", "Sort by creation time"),
            ("-Descending Length", "Sort by size (largest first)"),
            ("-Descending LastWriteTime", "Sort by newest first"),
        ],
        ["DirectoryInfo"] =
        [
            ("Name", "Sort by directory name"),
            ("LastWriteTime", "Sort by last modified"),
            ("CreationTime", "Sort by creation time"),
            ("-Descending LastWriteTime", "Sort by newest first"),
        ],
        ["Process"] =
        [
            ("CPU", "Sort by CPU usage"),
            ("WorkingSet64", "Sort by memory usage"),
            ("Name", "Sort by process name"),
            ("Id", "Sort by process ID"),
            ("StartTime", "Sort by start time"),
            ("-Descending CPU", "Sort by CPU (highest first)"),
            ("-Descending WorkingSet64", "Sort by memory (highest first)"),
        ],
        ["ServiceController"] =
        [
            ("Name", "Sort by service name"),
            ("DisplayName", "Sort by display name"),
            ("Status", "Sort by status"),
            ("StartType", "Sort by start type"),
        ],
        ["String"] =
        [
            ("Length", "Sort by line length"),
            ("-Unique", "Sort and remove duplicates"),
            ("-Descending", "Sort in reverse order"),
        ],
        ["BeagleGitCommit"] =
        [
            ("AuthorDate", "Sort by commit date"),
            ("-Descending AuthorDate", "Sort by newest first"),
            ("Author", "Sort by author name"),
            ("Subject", "Sort by subject"),
        ],
        ["BeagleGitBranch"] =
        [
            ("Name", "Sort by branch name"),
            ("LastCommitDate", "Sort by last commit date"),
            ("-Descending LastCommitDate", "Sort by most recent activity"),
            ("AheadCount", "Sort by commits ahead"),
        ],
        ["BeagleGitStash"] =
        [
            ("Index", "Sort by stash index"),
            ("Date", "Sort by stash date"),
            ("Branch", "Sort by branch name"),
        ],
        ["BeagleGitReflog"] =
        [
            ("Date", "Sort by entry date"),
        ],
        ["BeagleGitTag"] =
        [
            ("Name", "Sort by tag name"),
            ("Date", "Sort by tag date"),
            ("Tagger", "Sort by tagger name"),
        ],
        ["BeagleApiResponse"] =
        [
            ("StatusCode", "Sort by status code"),
            ("Duration", "Sort by duration"),
            ("ContentLength", "Sort by content length"),
            ("-Descending Duration", "Sort by slowest first"),
        ],
        ["BeagleApiSession"] =
        [
            ("Name", "Sort by session name"),
            ("BaseUrl", "Sort by base URL"),
            ("Created", "Sort by creation time"),
            ("-Descending Created", "Sort by newest first"),
        ],
        ["BeagleApiHistory"] =
        [
            ("Id", "Sort by history ID"),
            ("Timestamp", "Sort by timestamp"),
            ("StatusCode", "Sort by status code"),
            ("Method", "Sort by HTTP method"),
            ("-Descending Timestamp", "Sort by most recent first"),
        ],
        ["BeagleDbQueryResult"] =
        [
            ("RowCount", "Sort by row count"),
            ("ExecutionTime", "Sort by execution time"),
            ("AffectedRows", "Sort by affected rows"),
            ("-Descending RowCount", "Sort by most rows first"),
            ("-Descending ExecutionTime", "Sort by slowest first"),
        ],
        ["BeagleDbSession"] =
        [
            ("Name", "Sort by connection name"),
            ("Provider", "Sort by provider"),
            ("Database", "Sort by database name"),
            ("Created", "Sort by creation time"),
            ("-Descending Created", "Sort by newest first"),
        ],
        ["BeagleDbTable"] =
        [
            ("Name", "Sort by table name"),
            ("Schema", "Sort by schema"),
            ("RowCount", "Sort by row count"),
            ("ColumnCount", "Sort by column count"),
            ("-Descending RowCount", "Sort by most rows first"),
        ],
        ["BeagleFileEntry"] =
        [
            ("Name", "Sort by name"),
            ("Size", "Sort by size"),
            ("Modified", "Sort by last modified"),
            ("Created", "Sort by creation time"),
            ("Extension", "Sort by extension"),
            ("-Descending Size", "Sort by size (largest first)"),
            ("-Descending Modified", "Sort by newest first"),
        ],
        ["BeagleFileSearchResult"] =
        [
            ("Name", "Sort by file name"),
            ("Size", "Sort by file size"),
            ("Modified", "Sort by last modified"),
            ("MatchLineNumber", "Sort by line number"),
            ("-Descending Size", "Sort by size (largest first)"),
        ],
        ["BeagleDiskUsageEntry"] =
        [
            ("Name", "Sort by name"),
            ("Size", "Sort by size"),
            ("FileCount", "Sort by file count"),
            ("DirectoryCount", "Sort by directory count"),
            ("-Descending Size", "Sort by size (largest first)"),
            ("-Descending FileCount", "Sort by most files first"),
        ],
        ["BeagleProcessEntry"] =
        [
            ("CpuPercent", "Sort by CPU usage"),
            ("-Descending CpuPercent", "Sort by CPU (highest first)"),
            ("MemoryResident", "Sort by memory usage"),
            ("-Descending MemoryResident", "Sort by memory (highest first)"),
            ("Name", "Sort by process name"),
            ("Id", "Sort by PID"),
            ("ThreadCount", "Sort by thread count"),
            ("StartTime", "Sort by start time"),
            ("-Descending StartTime", "Sort by newest first"),
            ("HandleCount", "Sort by handle count"),
        ],
        ["BeagleServiceEntry"] =
        [
            ("Name", "Sort by service name"),
            ("Status", "Sort by status"),
            ("MemoryBytes", "Sort by memory usage"),
            ("CpuPercent", "Sort by CPU usage"),
            ("Uptime", "Sort by uptime"),
            ("StartType", "Sort by start type"),
            ("-Descending MemoryBytes", "Sort by memory (highest first)"),
            ("-Descending CpuPercent", "Sort by CPU (highest first)"),
        ],
        ["BeagleServiceLog"] =
        [
            ("Timestamp", "Sort by timestamp"),
            ("Level", "Sort by log level"),
            ("-Descending Timestamp", "Sort by newest first"),
        ],
        ["BeagleConnectionEntry"] =
        [
            ("State", "Sort by state"),
            ("Protocol", "Sort by protocol"),
            ("LocalPort", "Sort by local port"),
            ("RemoteAddress", "Sort by remote address"),
            ("ProcessName", "Sort by process name"),
            ("-Descending LocalPort", "Sort by port (highest first)"),
        ],
        ["BeagleListenerEntry"] =
        [
            ("Port", "Sort by port"),
            ("Protocol", "Sort by protocol"),
            ("ProcessName", "Sort by process name"),
            ("-Descending Port", "Sort by port (highest first)"),
        ],
        ["BeagleInterfaceEntry"] =
        [
            ("Name", "Sort by interface name"),
            ("Speed", "Sort by link speed"),
            ("BytesSent", "Sort by bytes sent"),
            ("-Descending BytesReceived", "Sort by bytes received (highest first)"),
        ],
        ["BeaglePingResult"] =
        [
            ("Sequence", "Sort by sequence"),
            ("RoundtripMs", "Sort by latency"),
            ("-Descending RoundtripMs", "Sort by latency (highest first)"),
        ],
        ["BeagleTraceHop"] =
        [
            ("HopNumber", "Sort by hop number"),
            ("RoundtripMs", "Sort by latency"),
            ("-Descending RoundtripMs", "Sort by latency (highest first)"),
        ],
        ["BeaglePortTestResult"] =
        [
            ("Port", "Sort by port"),
            ("ResponseTimeMs", "Sort by response time"),
            ("-Descending ResponseTimeMs", "Sort by response time (slowest first)"),
        ],
        ["BeagleCodeSymbol"] =
        [
            ("Name", "Sort by name"),
            ("Kind", "Sort by kind"),
            ("Line", "Sort by line number"),
            ("-Descending Line", "Sort by line (descending)"),
        ],
        ["BeagleCodeFunction"] =
        [
            ("Name", "Sort by name"),
            ("-Descending CyclomaticComplexity", "Sort by complexity (highest first)"),
            ("-Descending LinesOfCode", "Sort by size (largest first)"),
            ("-Descending NestingDepth", "Sort by nesting (deepest first)"),
        ],
        ["BeagleCodeType"] =
        [
            ("Name", "Sort by name"),
            ("-Descending MemberCount", "Sort by size (most members first)"),
            ("-Descending MethodCount", "Sort by methods (most first)"),
        ],
        ["BeagleCodeSearchResult"] =
        [
            ("FilePath", "Sort by file"),
            ("Line", "Sort by line number"),
        ],
        ["BeagleCodeComplexity"] =
        [
            ("-Descending MaxComplexity", "Sort by complexity (highest first)"),
            ("-Descending TotalLines", "Sort by size (largest first)"),
            ("-Descending FunctionCount", "Sort by function count"),
        ],
    };

    /// <summary>
    /// ForEach-Object patterns per type.
    /// </summary>
    private static readonly Dictionary<string, List<(string Text, string ToolTip)>> ForEachObjectPatterns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FileInfo"] =
        [
            ("{ $_.FullName }", "Output full path of each file"),
            ("{ $_.Name }", "Output file name only"),
            ("{ \"$($_.Name): $($_.Length) bytes\" }", "Format name and size"),
            ("{ $_ | Rename-Item -NewName { $_.Name -replace 'old','new' } }", "Rename files"),
        ],
        ["Process"] =
        [
            ("{ $_.Name }", "Output process names"),
            ("{ \"$($_.Name): $([math]::Round($_.WorkingSet64/1MB,1))MB\" }", "Format name and memory"),
            ("{ $_ | Stop-Process -Force }", "Stop each process"),
        ],
        ["ServiceController"] =
        [
            ("{ $_.DisplayName }", "Output display names"),
            ("{ Start-Service $_.Name }", "Start each service"),
            ("{ Stop-Service $_.Name }", "Stop each service"),
            ("{ Restart-Service $_.Name }", "Restart each service"),
        ],
        ["String"] =
        [
            ("{ $_.Trim() }", "Trim whitespace from each line"),
            ("{ $_.ToUpper() }", "Convert to uppercase"),
            ("{ $_.ToLower() }", "Convert to lowercase"),
            ("{ $_ -replace 'old','new' }", "Replace text in each line"),
        ],
    };

    /// <summary>
    /// Gets smart completions for the given pipeline context.
    /// When output types are unknown (null/empty), falls back to common pipeline commands.
    /// </summary>
    public List<TabCompletionItem> GetSmartCompletions(PipelineContext context)
    {
        var completions = new List<TabCompletionItem>();

        // Get the short type name for lookup (use first/primary type)
        var primaryType = context.OutputTypes.FirstOrDefault();
        string? shortType = primaryType != null ? OutputTypeRegistry.GetShortTypeName(primaryType) : null;

        // Dispatch based on downstream cmdlet
        var downstream = context.DownstreamCmdlet;
        List<(string Text, string ToolTip)> patterns;
        if (shortType != null)
        {
            patterns = downstream switch
            {
                "Where-Object" => GetPatternsForType(WhereObjectPatterns, shortType),
                "Select-Object" => GetPatternsForType(SelectObjectProperties, shortType),
                "Sort-Object" => GetPatternsForType(SortObjectProperties, shortType),
                "ForEach-Object" => GetPatternsForType(ForEachObjectPatterns, shortType),
                _ => GetDefaultPatterns(shortType, downstream)
            };
        }
        else
        {
            // Unknown output types — still suggest common pipeline commands if no downstream yet
            patterns = GetDefaultPatterns(null, downstream);
        }

        var completionKind = downstream switch
        {
            "Where-Object" => "pipelineFilter",
            "Select-Object" => "pipelineProperty",
            "Sort-Object" => "pipelineSort",
            "ForEach-Object" => "pipelineForEach",
            _ => "pipelineFilter"
        };

        foreach (var (text, toolTip) in patterns)
        {
            // Filter based on partial argument if provided
            if (context.PartialArgument != null)
            {
                if (!text.Contains(context.PartialArgument, StringComparison.OrdinalIgnoreCase)
                    && !toolTip.Contains(context.PartialArgument, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            completions.Add(new TabCompletionItem
            {
                CompletionText = text,
                ListItemText = text.Length > 60 ? text[..57] + "..." : text,
                ResultType = completionKind,
                ToolTip = toolTip,
                CompletionKind = completionKind,
                SourceTypeName = shortType
            });

            // Use higher limit for common pipeline commands (no downstream cmdlet yet)
            var limit = string.IsNullOrEmpty(downstream) ? MaxPipelineCommandCompletions : MaxSmartCompletions;
            if (completions.Count >= limit)
                break;
        }

        return completions;
    }

    /// <summary>
    /// Gets patterns from the dictionary for the given type, falling back to generic patterns.
    /// </summary>
    private static List<(string Text, string ToolTip)> GetPatternsForType(
        Dictionary<string, List<(string Text, string ToolTip)>> patternMap,
        string shortTypeName)
    {
        if (patternMap.TryGetValue(shortTypeName, out var patterns))
            return patterns;

        // Return empty - let the caller handle fallback
        return [];
    }

    /// <summary>
    /// Common pipeline commands with their aliases, shown when the user hasn't typed
    /// anything after the pipe character. Includes both full cmdlet names and common aliases.
    /// </summary>
    private static readonly List<(string Text, string ToolTip)> CommonPipelineCommands =
    [
        ("Where-Object", "Filter objects (alias: where, ?)"),
        ("?", "Filter objects (Where-Object)"),
        ("Select-Object", "Select properties (alias: select)"),
        ("select", "Select properties (Select-Object)"),
        ("Sort-Object", "Sort objects (alias: sort)"),
        ("sort", "Sort objects (Sort-Object)"),
        ("ForEach-Object", "Process each object (alias: foreach, %)"),
        ("%", "Process each object (ForEach-Object)"),
        ("Format-Table", "Format as table (alias: ft)"),
        ("ft", "Format as table (Format-Table)"),
        ("Format-List", "Format as list (alias: fl)"),
        ("fl", "Format as list (Format-List)"),
        ("Measure-Object", "Calculate statistics (alias: measure)"),
        ("measure", "Calculate statistics (Measure-Object)"),
        ("Group-Object", "Group objects (alias: group)"),
        ("group", "Group objects (Group-Object)"),
        ("Get-Member", "Show object members (alias: gm)"),
        ("gm", "Show object members (Get-Member)"),
        ("Out-GridView", "Display in grid view (alias: ogv)"),
        ("Export-Csv", "Export to CSV file"),
        ("ConvertTo-Json", "Convert to JSON"),
        ("Tee-Object", "Split output to file and pipeline (alias: tee)"),
        ("tee", "Split output to file and pipeline (Tee-Object)"),
        ("Out-File", "Write output to file"),
    ];

    /// <summary>
    /// Gets default patterns when the downstream cmdlet is unknown or unrecognized.
    /// Falls back to Where-Object patterns for the type.
    /// </summary>
    internal static List<(string Text, string ToolTip)> GetDefaultPatterns(string? shortTypeName, string? downstream)
    {
        // If downstream is null (user hasn't typed anything after the pipe),
        // suggest common pipeline cmdlets as completions
        if (string.IsNullOrEmpty(downstream))
        {
            return CommonPipelineCommands;
        }

        // Fall back to Where-Object patterns for the type
        if (shortTypeName != null)
            return GetPatternsForType(WhereObjectPatterns, shortTypeName);

        return [];
    }
}
