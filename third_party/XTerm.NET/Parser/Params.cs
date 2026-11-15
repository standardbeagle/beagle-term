namespace XTerm.Parser;

/// <summary>
/// Manages parameters for escape sequences.
/// </summary>
public class Params : ICloneable
{
    private readonly List<int> _params;
    private readonly List<int> _subParams;
    private int _subParamsStart;

    public int Length => _params.Count;

    /// <summary>
    /// Most parameters one sequence keeps (xterm.js: 32). The parser stops adding at this count;
    /// <see cref="AddParam"/> enforces it too, so no caller can grow a sequence without bound.
    /// </summary>
    public const int MaxLength = 32;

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
        _params = new List<int>(32);
        _subParams = new List<int>(32);
        _subParamsStart = 0;
    }

    /// <summary>
    /// Copy constructor for cloning.
    /// </summary>
    public Params(Params other)
    {
        _params = new List<int>(other._params);
        _subParams = new List<int>(other._subParams);
        _subParamsStart = other._subParamsStart;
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
            _params.Add(value);
        }
    }

    /// <summary>
    /// Adds a sub-parameter.
    /// </summary>
    public void AddSubParam(int value)
    {
        if (_subParams.Count >= MaxLength)
            return;
        _subParams.Add(value);
    }

    /// <summary>
    /// Gets sub-parameters for a specific parameter index.
    /// </summary>
    public List<int> GetSubParams(int index)
    {
        var result = new List<int>();
        if (index >= 0 && index < _params.Count)
        {
            // Sub-parameters are stored contiguously
            // This is a simplified version
            return result;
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
        _subParamsStart = 0;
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
