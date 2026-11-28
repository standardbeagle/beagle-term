namespace XTerm.Parser;

/// <summary>
/// Manages parameters for escape sequences, with ECMA-48 / ITU T.416 sub-parameters: a parameter
/// may be followed by ':'-separated sub-parameters (<c>CSI 4:3 m</c> is parameter 4 with
/// sub-parameter 3, <c>CSI 38:2::255:0:0 m</c> is 38 with sub-parameters 2, empty, 255, 0, 0).
/// </summary>
/// <remarks>
/// Laid out like xterm.js's <c>Params</c>: the sub-parameters of every parameter live in one list,
/// and each parameter records the half-open range of it that is its own. An empty sub-parameter
/// is stored as -1, so <see cref="GetSubParam"/> can tell "absent" from "0" (the colour-space id in
/// <c>38:2::r:g:b</c> is the usual empty one).
/// </remarks>
public class Params : ICloneable
{
    private readonly List<int> _params;
    private readonly List<int> _subParams;

    /// <summary>
    /// Per parameter, its sub-parameter range in <see cref="_subParams"/>: start in the high 16 bits,
    /// end (exclusive) in the low 16. Both are bounded by <see cref="MaxSubParams"/>.
    /// </summary>
    private readonly List<int> _subParamRanges;

    public int Length => _params.Count;

    /// <summary>
    /// Most parameters one sequence keeps (xterm.js: 32). The parser stops adding at this count;
    /// <see cref="AddParam"/> enforces it too, so no caller can grow a sequence without bound.
    /// </summary>
    public const int MaxLength = 32;

    /// <summary>Most sub-parameters one sequence keeps, across all of its parameters (xterm.js: 32).</summary>
    public const int MaxSubParams = 32;

    /// <summary>
    /// Largest value a parameter takes; more digits saturate here. Well above any real count or
    /// coordinate, and low enough that a handler adding it to a cursor position cannot overflow
    /// into a negative (CSI 99999999999 C used to wrap and move the cursor LEFT).
    /// </summary>
    public const int MaxValue = (1 << 30) - 1;

    /// <summary>
    /// Default constructor.
    /// </summary>
    public Params()
    {
        _params = new List<int>(MaxLength);
        _subParams = new List<int>(MaxSubParams);
        _subParamRanges = new List<int>(MaxLength);
    }

    /// <summary>
    /// Copy constructor for cloning.
    /// </summary>
    public Params(Params other)
    {
        _params = new List<int>(other._params);
        _subParams = new List<int>(other._subParams);
        _subParamRanges = new List<int>(other._subParamRanges);
    }

    /// <summary>
    /// Gets a parameter at a specific index, or returns default value.
    /// </summary>
    public int GetParam(int index, int defaultValue = 0)
    {
        if (index >= 0 && index < _params.Count)
        {
            var value = _params[index];
            return value == -1 ? defaultValue : value;
        }
        return defaultValue;
    }

    /// <summary>
    /// Adds a parameter.
    /// </summary>
    public void AddParam(int value)
    {
        if (_params.Count >= MaxLength)
            return;
        _params.Add(value);
        var at = _subParams.Count;
        _subParamRanges.Add((at << 16) | at);
    }

    /// <summary>
    /// Updates the last parameter value.
    /// </summary>
    public void UpdateLastParam(int value)
    {
        if (_params.Count > 0)
        {
            _params[_params.Count - 1] = value;
        }
        else
        {
            AddParam(value);
        }
    }

    /// <summary>
    /// Adds a sub-parameter to the LAST parameter (-1 for an empty one). Ignored with no parameter
    /// to attach it to, or past <see cref="MaxSubParams"/>. Returns whether it was kept.
    /// </summary>
    public bool AddSubParam(int value)
    {
        if (_params.Count == 0 || _subParams.Count >= MaxSubParams)
            return false;
        // Sub-parameters belong to the last parameter only; the parser never adds a parameter
        // between two sub-parameters of the same one, so the last range always ends at Count.
        _subParams.Add(value);
        var last = _subParamRanges.Count - 1;
        var range = _subParamRanges[last];
        _subParamRanges[last] = (range & ~0xFFFF) | _subParams.Count;
        return true;
    }

    /// <summary>Replaces the last sub-parameter's value (the parser accumulating its digits).</summary>
    public void UpdateLastSubParam(int value)
    {
        if (_subParams.Count > 0)
            _subParams[_subParams.Count - 1] = value;
    }

    /// <summary>The last sub-parameter's value, or -1 when there is none (or it is empty).</summary>
    public int LastSubParam => _subParams.Count > 0 ? _subParams[_subParams.Count - 1] : -1;

    /// <summary>How many sub-parameters the parameter at <paramref name="index"/> has.</summary>
    public int SubParamCount(int index)
    {
        if (index < 0 || index >= _subParamRanges.Count)
            return 0;
        var range = _subParamRanges[index];
        return (range & 0xFFFF) - (range >> 16);
    }

    /// <summary>Whether the parameter at <paramref name="index"/> has any sub-parameters.</summary>
    public bool HasSubParams(int index) => SubParamCount(index) > 0;

    /// <summary>
    /// Sub-parameter <paramref name="sub"/> of parameter <paramref name="index"/>, or
    /// <paramref name="defaultValue"/> when it is absent or empty.
    /// </summary>
    public int GetSubParam(int index, int sub, int defaultValue = 0)
    {
        if (sub < 0 || sub >= SubParamCount(index))
            return defaultValue;
        var value = _subParams[(_subParamRanges[index] >> 16) + sub];
        return value == -1 ? defaultValue : value;
    }

    /// <summary>
    /// Gets sub-parameters for a specific parameter index (empty ones as -1). Allocates; handlers
    /// on the output path use <see cref="SubParamCount"/> and <see cref="GetSubParam"/>.
    /// </summary>
    public List<int> GetSubParams(int index)
    {
        var count = SubParamCount(index);
        var result = new List<int>(count);
        if (count > 0)
        {
            var start = _subParamRanges[index] >> 16;
            for (var i = 0; i < count; i++)
                result.Add(_subParams[start + i]);
        }
        return result;
    }

    /// <summary>
    /// Resets the parameters.
    /// </summary>
    public void Reset()
    {
        _params.Clear();
        _subParams.Clear();
        _subParamRanges.Clear();
    }

    /// <summary>
    /// Checks if a parameter exists at an index.
    /// </summary>
    public bool HasParam(int index)
    {
        return index >= 0 && index < _params.Count && _params[index] != -1;
    }

    /// <summary>
    /// Gets all parameters as an array.
    /// </summary>
    public int[] ToArray()
    {
        return _params.ToArray();
    }

    /// <summary>
    /// Creates a copy of this Params.
    /// </summary>
    public Params Clone()
    {
        return new Params(this);
    }

    /// <summary>
    /// Explicit interface implementation for ICloneable.
    /// </summary>
    object ICloneable.Clone()
    {
        return Clone();
    }
}
