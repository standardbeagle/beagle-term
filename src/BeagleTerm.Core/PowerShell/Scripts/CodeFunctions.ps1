function Get-CodeSymbol {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Path,

        [Parameter()]
        [string]$Name,

        [Parameter()]
        [ValidateSet('Namespace','Class','Interface','Struct','Enum','Record','Function','Method','Property','Field','Constructor','Event','Module','Import','Variable','Constant')]
        [string]$Kind,

        [Parameter()]
        [ValidateSet('CSharp','TypeScript','JavaScript','Python','Go','Rust','Java')]
        [string]$Language,

        [Parameter()]
        [ValidateSet('Name','Kind','File','Line','Complexity','References')]
        [string]$Sort = 'Name',

        [Parameter()]
        [switch]$Descending
    )

    $svc = $global:__BeagleCodeService
    $ct = [System.Threading.CancellationToken]::None

    $kindVal = $null
    if ($PSBoundParameters.ContainsKey('Kind')) { $kindVal = $Kind }
    $nameVal = $null
    if ($PSBoundParameters.ContainsKey('Name')) { $nameVal = $Name }
    $langVal = $null
    if ($PSBoundParameters.ContainsKey('Language')) { $langVal = [Nullable[BeagleTerm.PowerShell.Code.CodeLanguage]][BeagleTerm.PowerShell.Code.CodeLanguage]$Language }
    $sortField = [BeagleTerm.PowerShell.Code.CodeSortField]$Sort

    $results = $svc.GetSymbolsAsync($Path, $kindVal, $nameVal, $langVal, $sortField, [bool]$Descending, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleCodeSymbol'
            Name = $entry.Name
            FullyQualifiedName = $entry.FullyQualifiedName
            Kind = $entry.Kind.ToString()
            Language = $entry.Language.ToString()
            FilePath = $entry.FilePath
            Line = $entry.Line
            Column = $entry.Column
            EndLine = $entry.EndLine
            Visibility = $entry.Visibility
            IsStatic = $entry.IsStatic
            IsAbstract = $entry.IsAbstract
            IsDeprecated = $entry.IsDeprecated
            SourceText = $entry.SourceText
            ReferenceCount = $entry.ReferenceCount
            __BeagleWidget = 'codeGrid'
        }
        $obj
    }
}

function Get-CodeFunction {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Path,

        [Parameter()]
        [string]$Name,

        [Parameter()]
        [ValidateSet('CSharp','TypeScript','JavaScript','Python','Go','Rust','Java')]
        [string]$Language
    )

    $svc = $global:__BeagleCodeService
    $ct = [System.Threading.CancellationToken]::None

    $nameVal = $null
    if ($PSBoundParameters.ContainsKey('Name')) { $nameVal = $Name }
    $langVal = $null
    if ($PSBoundParameters.ContainsKey('Language')) { $langVal = [Nullable[BeagleTerm.PowerShell.Code.CodeLanguage]][BeagleTerm.PowerShell.Code.CodeLanguage]$Language }

    $results = $svc.GetFunctionsAsync($Path, $nameVal, $langVal, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleCodeFunction'
            Name = $entry.Name
            FullyQualifiedName = $entry.FullyQualifiedName
            Kind = $entry.Kind.ToString()
            Language = $entry.Language.ToString()
            FilePath = $entry.FilePath
            Line = $entry.Line
            Column = $entry.Column
            EndLine = $entry.EndLine
            Visibility = $entry.Visibility
            IsStatic = $entry.IsStatic
            IsAsync = $entry.IsAsync
            ParameterCount = $entry.ParameterCount
            ReturnType = $entry.ReturnType
            CyclomaticComplexity = $entry.CyclomaticComplexity
            CognitiveComplexity = $entry.CognitiveComplexity
            NestingDepth = $entry.NestingDepth
            LinesOfCode = $entry.LinesOfCode
            Signature = $entry.Signature
            __BeagleWidget = 'codeGrid'
        }
        $obj
    }
}

function Get-CodeType {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Path,

        [Parameter()]
        [string]$Name,

        [Parameter()]
        [ValidateSet('CSharp','TypeScript','JavaScript','Python','Go','Rust','Java')]
        [string]$Language
    )

    $svc = $global:__BeagleCodeService
    $ct = [System.Threading.CancellationToken]::None

    $nameVal = $null
    if ($PSBoundParameters.ContainsKey('Name')) { $nameVal = $Name }
    $langVal = $null
    if ($PSBoundParameters.ContainsKey('Language')) { $langVal = [Nullable[BeagleTerm.PowerShell.Code.CodeLanguage]][BeagleTerm.PowerShell.Code.CodeLanguage]$Language }

    $results = $svc.GetTypesAsync($Path, $nameVal, $langVal, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleCodeType'
            Name = $entry.Name
            FullyQualifiedName = $entry.FullyQualifiedName
            Kind = $entry.Kind.ToString()
            Language = $entry.Language.ToString()
            FilePath = $entry.FilePath
            Line = $entry.Line
            Column = $entry.Column
            EndLine = $entry.EndLine
            Visibility = $entry.Visibility
            IsStatic = $entry.IsStatic
            IsAbstract = $entry.IsAbstract
            TypeKind = $entry.TypeKind
            MemberCount = $entry.MemberCount
            MethodCount = $entry.MethodCount
            PropertyCount = $entry.PropertyCount
            FieldCount = $entry.FieldCount
            BaseType = $entry.BaseType
            Interfaces = $entry.Interfaces
            __BeagleWidget = 'codeGrid'
        }
        $obj
    }
}

function Search-Code {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Path,

        [Parameter(Mandatory=$true, Position=1)]
        [string]$Query,

        [Parameter()]
        [int]$Context = 2,

        [Parameter()]
        [ValidateSet('CSharp','TypeScript','JavaScript','Python','Go','Rust','Java')]
        [string]$Language
    )

    $svc = $global:__BeagleCodeService
    $ct = [System.Threading.CancellationToken]::None

    $langVal = $null
    if ($PSBoundParameters.ContainsKey('Language')) { $langVal = [Nullable[BeagleTerm.PowerShell.Code.CodeLanguage]][BeagleTerm.PowerShell.Code.CodeLanguage]$Language }

    $results = $svc.SearchCodeAsync($Path, $Query, $Context, $langVal, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleCodeSearchResult'
            Query = $entry.Query
            FilePath = $entry.FilePath
            Line = $entry.Line
            Column = $entry.Column
            MatchText = $entry.MatchText
            ContextBefore = $entry.ContextBefore
            ContextAfter = $entry.ContextAfter
            EnclosingSymbol = $entry.EnclosingSymbol
            Language = $entry.Language.ToString()
            __BeagleWidget = 'codeGrid'
        }
        $obj
    }
}

function Measure-CodeComplexity {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Path
    )

    $svc = $global:__BeagleCodeService
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.MeasureComplexityAsync($Path, $ct).GetAwaiter().GetResult()

    $funcs = @()
    foreach ($f in $result.Functions) {
        $funcs += [PSCustomObject]@{
            Name = $f.Name
            Line = $f.Line
            CyclomaticComplexity = $f.CyclomaticComplexity
            NestingDepth = $f.NestingDepth
            LinesOfCode = $f.LinesOfCode
            Signature = $f.Signature
        }
    }

    $obj = [PSCustomObject]@{
        PSTypeName = 'BeagleCodeComplexity'
        FilePath = $result.FilePath
        Language = $result.Language.ToString()
        TotalLines = $result.TotalLines
        CodeLines = $result.CodeLines
        CommentLines = $result.CommentLines
        BlankLines = $result.BlankLines
        FunctionCount = $result.FunctionCount
        MaxComplexity = $result.MaxComplexity
        AvgComplexity = $result.AvgComplexity
        Functions = $funcs
        __BeagleWidget = 'codeGrid'
    }
    $obj
}

function Get-ProjectStats {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Path
    )

    $svc = $global:__BeagleCodeService
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.GetProjectStatsAsync($Path, $ct).GetAwaiter().GetResult()

    $obj = [PSCustomObject]@{
        PSTypeName = 'BeagleProjectStats'
    }

    foreach ($key in $result.Keys) {
        $obj | Add-Member -NotePropertyName $key -NotePropertyValue $result[$key]
    }
    $obj.PSObject.Properties.Add([System.Management.Automation.PSNoteProperty]::new('__BeagleWidget', 'codeGrid'))
    $obj
}

Set-Alias -Name csym -Value Get-CodeSymbol -Scope Global
Set-Alias -Name cfunc -Value Get-CodeFunction -Scope Global
Set-Alias -Name ctype -Value Get-CodeType -Scope Global
Set-Alias -Name csearch -Value Search-Code -Scope Global
Set-Alias -Name ccomplex -Value Measure-CodeComplexity -Scope Global
Set-Alias -Name pstats -Value Get-ProjectStats -Scope Global

Update-TypeData -TypeName 'BeagleCodeSymbol' -DefaultDisplayPropertySet 'Name', 'Kind', 'Language', 'FilePath', 'Line', 'Visibility' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleCodeFunction' -DefaultDisplayPropertySet 'Name', 'Language', 'FilePath', 'Line', 'CyclomaticComplexity', 'LinesOfCode', 'ParameterCount' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleCodeType' -DefaultDisplayPropertySet 'Name', 'Kind', 'Language', 'FilePath', 'Line', 'MemberCount', 'MethodCount' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleCodeSearchResult' -DefaultDisplayPropertySet 'FilePath', 'Line', 'MatchText', 'EnclosingSymbol', 'Language' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleCodeComplexity' -DefaultDisplayPropertySet 'FilePath', 'Language', 'TotalLines', 'CodeLines', 'FunctionCount', 'MaxComplexity', 'AvgComplexity' -Force -ErrorAction SilentlyContinue
