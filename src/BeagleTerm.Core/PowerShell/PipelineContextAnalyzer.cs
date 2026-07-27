using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Context information about the cursor's position within a pipeline.
/// </summary>
public record PipelineContext
{
    /// <summary>
    /// The resolved canonical name of the upstream cmdlet (e.g., "Get-ChildItem").
    /// </summary>
    public required string UpstreamCmdlet { get; init; }

    /// <summary>
    /// Output .NET type names from the upstream command.
    /// </summary>
    public required string[] OutputTypes { get; init; }

    /// <summary>
    /// The resolved canonical name of the downstream cmdlet fragment (e.g., "Where-Object").
    /// May be empty if user hasn't typed the downstream command yet.
    /// </summary>
    public string? DownstreamCmdlet { get; init; }

    /// <summary>
    /// The text fragment after the downstream cmdlet that the user is currently typing.
    /// Used for filtering completions.
    /// </summary>
    public string? PartialArgument { get; init; }

    /// <summary>
    /// Zero-based position of the cursor's pipeline element (0 = first command, 1 = after first pipe, etc.).
    /// </summary>
    public int PipePosition { get; init; }
}

/// <summary>
/// Analyzes PowerShell input to determine pipeline context at the cursor position.
/// Uses the PowerShell AST parser to walk PipelineAst nodes.
/// </summary>
public sealed class PipelineContextAnalyzer
{
    private readonly OutputTypeRegistry _typeRegistry;

    // Cmdlets that preserve input type through the pipeline
    private static readonly HashSet<string> TypePreservingCmdlets = new(StringComparer.OrdinalIgnoreCase)
    {
        "Where-Object",
        "Sort-Object",
        "Tee-Object",
        "Group-Object",
    };

    // Cmdlets that break the type chain (output is different from input)
    private static readonly HashSet<string> TypeBreakingCmdlets = new(StringComparer.OrdinalIgnoreCase)
    {
        "Select-Object",
        "Measure-Object",
        "ForEach-Object",
        "Format-Table",
        "Format-List",
        "Format-Wide",
        "Format-Custom",
        "Out-String",
        "Out-File",
        "Out-Null",
        "Get-Member",
    };

    public PipelineContextAnalyzer(OutputTypeRegistry typeRegistry)
    {
        _typeRegistry = typeRegistry;
    }

    /// <summary>
    /// Analyzes the input at the given cursor position to determine pipeline context.
    /// Returns null if the cursor is not in a pipeline context.
    /// </summary>
    public PipelineContext? AnalyzeCursorContext(string input, int cursorPosition, Runspace? runspace = null)
    {
        if (string.IsNullOrWhiteSpace(input) || cursorPosition < 0 || cursorPosition > input.Length)
            return null;

        // Parse the input using PowerShell's AST parser
        var ast = Parser.ParseInput(input, out _, out var errors);

        // Find the pipeline AST that contains the cursor
        var pipelineAst = FindPipelineAtCursor(ast, cursorPosition, input);
        if (pipelineAst == null)
            return null;

        // Check for trailing pipe: when the user typed "cmd |" but nothing after,
        // the AST only has one element. Detect via a pipe character between the
        // last element's end and the cursor position.
        bool hasTrailingPipe = false;
        if (pipelineAst.PipelineElements.Count < 2)
        {
            var lastEnd = pipelineAst.PipelineElements[^1].Extent.EndOffset;
            if (cursorPosition > lastEnd)
            {
                var trailing = input.AsSpan(lastEnd, cursorPosition - lastEnd);
                hasTrailingPipe = trailing.Contains('|');
            }
            if (!hasTrailingPipe)
                return null;
        }

        // Find which pipeline element the cursor is in
        int cursorElementIndex;
        string? partialArgument;

        if (hasTrailingPipe)
        {
            // Cursor is after a trailing pipe with no downstream command yet
            cursorElementIndex = pipelineAst.PipelineElements.Count;
            var afterPipe = input.AsSpan(input.AsSpan(0, cursorPosition).LastIndexOf('|') + 1).TrimStart();
            partialArgument = afterPipe.Length > 0 ? afterPipe.ToString() : null;
        }
        else
        {
            (cursorElementIndex, partialArgument) = FindCursorElement(pipelineAst, cursorPosition, input);
        }

        if (cursorElementIndex < 1)
            return null; // Cursor is in the first element or not found

        // Walk backwards from cursor to find the effective upstream types
        var (upstreamCmdlet, outputTypes) = ResolveUpstreamTypes(pipelineAst, cursorElementIndex, runspace);
        if (outputTypes == null || outputTypes.Length == 0)
            return null;

        // Resolve the downstream cmdlet at cursor position
        string? downstreamCmdlet = null;
        if (cursorElementIndex < pipelineAst.PipelineElements.Count)
        {
            var element = pipelineAst.PipelineElements[cursorElementIndex];
            if (element is CommandAst cmdAst && cmdAst.CommandElements.Count > 0)
            {
                var cmdName = cmdAst.CommandElements[0].ToString();
                downstreamCmdlet = CommandAliasResolver.Resolve(cmdName);
            }
        }

        return new PipelineContext
        {
            UpstreamCmdlet = upstreamCmdlet,
            OutputTypes = outputTypes,
            DownstreamCmdlet = downstreamCmdlet,
            PartialArgument = partialArgument,
            PipePosition = cursorElementIndex
        };
    }

    /// <summary>
    /// Finds the PipelineAst that contains the cursor position.
    /// </summary>
    private static PipelineAst? FindPipelineAtCursor(Ast root, int cursorPosition, string input)
    {
        PipelineAst? found = null;

        root.Visit(new AstVisitor(ast =>
        {
            if (ast is PipelineAst pipeline)
            {
                var extent = pipeline.Extent;
                // The AST extent excludes trailing whitespace after the last element,
                // but the cursor may sit in that whitespace (e.g. "Get-ChildItem | Where-Object ").
                // Also accept when the trailing text contains only whitespace and pipe characters
                // (e.g. "ls |" where the cursor is after the trailing pipe).
                if (cursorPosition >= extent.StartOffset &&
                    (cursorPosition <= extent.EndOffset ||
                     (cursorPosition <= input.Length &&
                      IsTrailingPipeOrWhitespace(input.AsSpan(extent.EndOffset, cursorPosition - extent.EndOffset)))))
                {
                    // Prefer the innermost (most specific) pipeline
                    if (found == null || (extent.StartOffset >= found.Extent.StartOffset && extent.EndOffset <= found.Extent.EndOffset))
                    {
                        found = pipeline;
                    }
                }
            }
            return AstVisitAction.Continue;
        }));

        return found;
    }

    /// <summary>
    /// Returns true if the span contains only whitespace and/or pipe characters.
    /// This handles the case where the cursor sits after a trailing pipe (e.g. "ls | ").
    /// </summary>
    private static bool IsTrailingPipeOrWhitespace(ReadOnlySpan<char> span)
    {
        foreach (var c in span)
        {
            if (c != '|' && !char.IsWhiteSpace(c))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Determines which pipeline element the cursor is in, and extracts partial argument text.
    /// </summary>
    private static (int elementIndex, string? partialArgument) FindCursorElement(PipelineAst pipeline, int cursorPosition, string input)
    {
        var elements = pipeline.PipelineElements;

        for (int i = elements.Count - 1; i >= 0; i--)
        {
            var element = elements[i];
            if (cursorPosition >= element.Extent.StartOffset)
            {
                // Extract partial argument: text after the command name at cursor element
                string? partial = null;
                if (element is CommandAst cmdAst && cmdAst.CommandElements.Count > 0)
                {
                    var lastElement = cmdAst.CommandElements[^1];
                    // If cursor is past the last element, extract trailing text as partial
                    if (cursorPosition > lastElement.Extent.EndOffset)
                    {
                        partial = input[lastElement.Extent.EndOffset..cursorPosition].TrimStart();
                    }
                    else if (cmdAst.CommandElements.Count > 1)
                    {
                        // Cursor is within an argument
                        partial = input[cmdAst.CommandElements[^1].Extent.StartOffset..cursorPosition];
                    }
                }
                else
                {
                    // Cursor is after the pipe symbol but before any command text
                    partial = input[element.Extent.StartOffset..cursorPosition].Trim();
                }

                return (i, string.IsNullOrEmpty(partial) ? null : partial);
            }
        }

        // Cursor might be after the last pipe symbol but before any element
        // Check if cursor is past the last element
        if (elements.Count > 0 && cursorPosition > elements[^1].Extent.EndOffset)
        {
            var trailing = input[elements[^1].Extent.EndOffset..cursorPosition];
            if (trailing.Contains('|'))
            {
                var afterPipe = trailing[(trailing.LastIndexOf('|') + 1)..].Trim();
                return (elements.Count, string.IsNullOrEmpty(afterPipe) ? null : afterPipe);
            }
        }

        return (-1, null);
    }

    /// <summary>
    /// Walks backward through pipeline elements to resolve the effective output types
    /// at the cursor position, accounting for type-preserving vs type-breaking cmdlets.
    /// </summary>
    private (string upstreamCmdlet, string[]? outputTypes) ResolveUpstreamTypes(PipelineAst pipeline, int cursorElementIndex, Runspace? runspace)
    {
        string? sourceCommand = null;
        string[]? currentTypes = null;

        for (int i = 0; i < cursorElementIndex && i < pipeline.PipelineElements.Count; i++)
        {
            var element = pipeline.PipelineElements[i];
            if (element is not CommandAst cmdAst || cmdAst.CommandElements.Count == 0)
                continue;

            var cmdName = cmdAst.CommandElements[0].ToString();
            var resolvedName = CommandAliasResolver.Resolve(cmdName);

            if (i == 0)
            {
                // First command in pipeline - look up its output types
                sourceCommand = resolvedName;
                currentTypes = _typeRegistry.GetOutputTypes(resolvedName, runspace);
            }
            else if (currentTypes != null)
            {
                // Intermediate pipeline element
                if (TypePreservingCmdlets.Contains(resolvedName))
                {
                    // Type passes through unchanged
                    continue;
                }
                else if (TypeBreakingCmdlets.Contains(resolvedName))
                {
                    // Type chain is broken - we can't determine output type
                    return (sourceCommand ?? resolvedName, null);
                }
                else
                {
                    // Unknown intermediate cmdlet - try to get its output types
                    var intermediateTypes = _typeRegistry.GetOutputTypes(resolvedName, runspace);
                    if (intermediateTypes != null)
                    {
                        sourceCommand = resolvedName;
                        currentTypes = intermediateTypes;
                    }
                    else
                    {
                        // Can't determine type - break the chain
                        return (sourceCommand ?? resolvedName, null);
                    }
                }
            }
        }

        return (sourceCommand ?? "Unknown", currentTypes);
    }

    /// <summary>
    /// Simple AST visitor that invokes a callback for each node.
    /// </summary>
    private sealed class AstVisitor : ICustomAstVisitor2
    {
        private readonly Func<Ast, AstVisitAction> _visit;

        public AstVisitor(Func<Ast, AstVisitAction> visit)
        {
            _visit = visit;
        }

        public object? VisitDefault(Ast ast)
        {
            _visit(ast);
            foreach (var child in GetChildren(ast))
            {
                child.Visit(this);
            }
            return null;
        }

        private static IEnumerable<Ast> GetChildren(Ast ast)
        {
            // Use reflection-free approach: find children through known AST types
            return ast switch
            {
                ScriptBlockAst sb => GetNonNull(sb.BeginBlock, sb.ProcessBlock, sb.EndBlock, sb.DynamicParamBlock),
                NamedBlockAst nb => nb.Statements?.Cast<Ast>() ?? [],
                PipelineAst pa => pa.PipelineElements?.Cast<Ast>() ?? [],
                CommandAst ca => ca.CommandElements?.Cast<Ast>() ?? [],
                CommandExpressionAst ce => GetNonNull(ce.Expression),
                ParenExpressionAst pe => GetNonNull(pe.Pipeline),
                SubExpressionAst se => GetNonNull(se.SubExpression),
                _ => []
            };
        }

        private static IEnumerable<Ast> GetNonNull(params Ast?[] asts)
        {
            return asts.OfType<Ast>();
        }

        // ICustomAstVisitor2 methods - delegate to VisitDefault
        public object? VisitErrorStatement(ErrorStatementAst ast) => VisitDefault(ast);
        public object? VisitErrorExpression(ErrorExpressionAst ast) => VisitDefault(ast);
        public object? VisitScriptBlock(ScriptBlockAst ast) => VisitDefault(ast);
        public object? VisitParamBlock(ParamBlockAst ast) => VisitDefault(ast);
        public object? VisitNamedBlock(NamedBlockAst ast) => VisitDefault(ast);
        public object? VisitTypeConstraint(TypeConstraintAst ast) => VisitDefault(ast);
        public object? VisitAttribute(AttributeAst ast) => VisitDefault(ast);
        public object? VisitNamedAttributeArgument(NamedAttributeArgumentAst ast) => VisitDefault(ast);
        public object? VisitParameter(ParameterAst ast) => VisitDefault(ast);
        public object? VisitFunctionDefinition(FunctionDefinitionAst ast) => VisitDefault(ast);
        public object? VisitStatementBlock(StatementBlockAst ast) => VisitDefault(ast);
        public object? VisitIfStatement(IfStatementAst ast) => VisitDefault(ast);
        public object? VisitTrap(TrapStatementAst ast) => VisitDefault(ast);
        public object? VisitSwitchStatement(SwitchStatementAst ast) => VisitDefault(ast);
        public object? VisitDataStatement(DataStatementAst ast) => VisitDefault(ast);
        public object? VisitForEachStatement(ForEachStatementAst ast) => VisitDefault(ast);
        public object? VisitDoWhileStatement(DoWhileStatementAst ast) => VisitDefault(ast);
        public object? VisitForStatement(ForStatementAst ast) => VisitDefault(ast);
        public object? VisitWhileStatement(WhileStatementAst ast) => VisitDefault(ast);
        public object? VisitCatchClause(CatchClauseAst ast) => VisitDefault(ast);
        public object? VisitTryStatement(TryStatementAst ast) => VisitDefault(ast);
        public object? VisitBreakStatement(BreakStatementAst ast) => VisitDefault(ast);
        public object? VisitContinueStatement(ContinueStatementAst ast) => VisitDefault(ast);
        public object? VisitReturnStatement(ReturnStatementAst ast) => VisitDefault(ast);
        public object? VisitExitStatement(ExitStatementAst ast) => VisitDefault(ast);
        public object? VisitThrowStatement(ThrowStatementAst ast) => VisitDefault(ast);
        public object? VisitDoUntilStatement(DoUntilStatementAst ast) => VisitDefault(ast);
        public object? VisitAssignmentStatement(AssignmentStatementAst ast) => VisitDefault(ast);
        public object? VisitPipeline(PipelineAst ast) => VisitDefault(ast);
        public object? VisitCommand(CommandAst ast) => VisitDefault(ast);
        public object? VisitCommandExpression(CommandExpressionAst ast) => VisitDefault(ast);
        public object? VisitCommandParameter(CommandParameterAst ast) => VisitDefault(ast);
        public object? VisitFileRedirection(FileRedirectionAst ast) => VisitDefault(ast);
        public object? VisitMergingRedirection(MergingRedirectionAst ast) => VisitDefault(ast);
        public object? VisitBinaryExpression(BinaryExpressionAst ast) => VisitDefault(ast);
        public object? VisitUnaryExpression(UnaryExpressionAst ast) => VisitDefault(ast);
        public object? VisitConvertExpression(ConvertExpressionAst ast) => VisitDefault(ast);
        public object? VisitConstantExpression(ConstantExpressionAst ast) => VisitDefault(ast);
        public object? VisitStringConstantExpression(StringConstantExpressionAst ast) => VisitDefault(ast);
        public object? VisitSubExpression(SubExpressionAst ast) => VisitDefault(ast);
        public object? VisitUsingExpression(UsingExpressionAst ast) => VisitDefault(ast);
        public object? VisitVariableExpression(VariableExpressionAst ast) => VisitDefault(ast);
        public object? VisitTypeExpression(TypeExpressionAst ast) => VisitDefault(ast);
        public object? VisitMemberExpression(MemberExpressionAst ast) => VisitDefault(ast);
        public object? VisitInvokeMemberExpression(InvokeMemberExpressionAst ast) => VisitDefault(ast);
        public object? VisitArrayExpression(ArrayExpressionAst ast) => VisitDefault(ast);
        public object? VisitArrayLiteral(ArrayLiteralAst ast) => VisitDefault(ast);
        public object? VisitHashtable(HashtableAst ast) => VisitDefault(ast);
        public object? VisitScriptBlockExpression(ScriptBlockExpressionAst ast) => VisitDefault(ast);
        public object? VisitParenExpression(ParenExpressionAst ast) => VisitDefault(ast);
        public object? VisitExpandableStringExpression(ExpandableStringExpressionAst ast) => VisitDefault(ast);
        public object? VisitIndexExpression(IndexExpressionAst ast) => VisitDefault(ast);
        public object? VisitAttributedExpression(AttributedExpressionAst ast) => VisitDefault(ast);
        public object? VisitBlockStatement(BlockStatementAst ast) => VisitDefault(ast);
        public object? VisitConfigurationDefinition(ConfigurationDefinitionAst ast) => VisitDefault(ast);
        public object? VisitDynamicKeywordStatement(DynamicKeywordStatementAst ast) => VisitDefault(ast);
        public object? VisitTernaryExpression(TernaryExpressionAst ast) => VisitDefault(ast);
        public object? VisitPipelineChain(PipelineChainAst ast) => VisitDefault(ast);
    }
}
