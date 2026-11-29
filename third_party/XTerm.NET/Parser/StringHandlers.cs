namespace XTerm.Parser;

/// <summary>
/// Receives a DCS sequence's payload as it streams (xterm.js's <c>IDcsHandler</c>). Local, not in
/// the fork: the parser used to discard every DCS payload.
/// </summary>
public interface IDcsHandler
{
    /// <summary>
    /// The introducer is complete. Return true to receive the payload. <paramref name="parameters"/>
    /// is the parser's own instance, valid only during the call.
    /// </summary>
    bool Hook(string collect, Params parameters, int finalChar);

    /// <summary>One payload character (printable, or a C0 control other than ESC / CAN / SUB).</summary>
    void Put(int code);

    /// <summary>The payload ended: <paramref name="success"/> for ST, false for CAN / SUB / reset.</summary>
    void Unhook(bool success);
}

/// <summary>
/// Receives an OSC payload as it streams, for payloads too large to accumulate (iTerm2 inline
/// images). Local, not in the fork.
/// </summary>
public interface IOscStreamHandler
{
    /// <summary>A payload begins (its recognised prefix has already been consumed).</summary>
    void Start();

    /// <summary>One payload code point.</summary>
    void Put(int code);

    /// <summary>The payload ended: <paramref name="success"/> for BEL / ST, false for CAN / SUB / reset.</summary>
    void End(bool success);
}
