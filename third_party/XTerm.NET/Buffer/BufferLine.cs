using System.Collections;
using System.Text;

namespace XTerm.Buffer;

/// <summary>
/// Represents a single line in the terminal buffer.
/// Contains an array of cells and metadata about the line.
/// </summary>
public class BufferLine : IEnumerable<BufferCell>
{
    private BufferCell[] _cells;

    /// <summary>
    /// OSC 8 hyperlink target per column, or null for the whole line when no cell on it has ever
    /// carried one since it was last blanked — which is nearly every line. Kept beside
    /// <see cref="_cells"/> rather than in each cell (see <see cref="BufferCell"/>'s remarks), and
    /// moved with the cells by every operation that moves them: copy, fill, resize, clone,
    /// recycle. Every cell in a link run shares one string reference.
    /// </summary>
    private string?[]? _links;

    /// <summary>
    /// Inline-image tile per column (<see cref="Images.ImageTile"/> packed: image id in the high
    /// 32 bits, tile index in the low; 0 for none), or null for the whole line when no image has
    /// touched it since it was last blanked. Local, not in the fork. Kept exactly like
    /// <see cref="_links"/> — any write of a cell clears its tile, which is what @xterm/addon-image
    /// does when text is printed or erased over a picture (the tile lives in the cell's extended
    /// attributes there).
    /// </summary>
    private long[]? _tiles;

    private int _length;
    private bool _isWrapped;
    private LineAttribute _lineAttribute;
    private bool _isPromptStart;

    /// <summary>The cells a narrower width cut off this line, from column <see cref="_cutAt"/> on; null when none were.</summary>
    private BufferCell[]? _cutCells;
    private int _cutAt;

    public int Length => _length;

    public bool IsWrapped
    {
        get => _isWrapped;
        set => _isWrapped = value;
    }

    /// <summary>
    /// True when a shell announced a prompt starting on this line (OSC 133;A). Travels with the line
    /// as it scrolls, is reproduced by <c>TerminalSerializer</c>, and is carried across a resize
    /// reflow onto the first row of the re-split line.
    /// </summary>
    public bool IsPromptStart
    {
        get => _isPromptStart;
        set => _isPromptStart = value;
    }

    /// <summary>
    /// The exit status the shell reported (OSC 133;D;&lt;code&gt;) for the command that started at
    /// this prompt line, or null while it is running or when no status was given. Set on the
    /// prompt line, not on the line the status arrived on; reproduced by <c>TerminalSerializer</c>.
    /// </summary>
    public int? ExitStatus { get; set; }

    /// <summary>
    /// True from OSC 133;A until the matching 133;D: the command that began at this prompt line is
    /// still running. It is a property of the LINE (not a reference the input handler holds) so it
    /// survives a reflow, which builds new lines.
    /// </summary>
    public bool AwaitingStatus { get; set; }

    /// <summary>Forgets any prompt mark: the line was erased, so nothing on it is a prompt.</summary>
    internal void ClearPromptMarks()
    {
        _isPromptStart = false;
        ExitStatus = null;
        AwaitingStatus = false;
    }

    /// <summary>
    /// Gets or sets the DEC line attribute (double-width/double-height).
    /// Set via ESC # sequences: ESC # 3 (top), ESC # 4 (bottom), ESC # 5 (normal), ESC # 6 (double-width).
    /// </summary>
    public LineAttribute LineAttribute
    {
        get => _lineAttribute;
        set
        {
            _lineAttribute = value;
            Cache = null;
        }
    }

    /// <summary>
    /// Returns true if this line has a double-width attribute (DECDWL or DECDHL).
    /// Double-width lines can only display cols/2 characters.
    /// </summary>
    public bool IsDoubleWidth => _lineAttribute.IsDoubleWidth();

    /// <summary>
    /// Cache object - this will be cleared on writes to the bufferline.
    /// </summary>
    public object? Cache { get; set; }

    public BufferLine(int cols, BufferCell? fillCell = null)
    {
        _length = cols;
        _cells = new BufferCell[cols];
        _isWrapped = false;
        _lineAttribute = LineAttribute.Normal;

        var fill = fillCell ?? BufferCell.Space;
        for (int i = 0; i < cols; i++)
        {
            _cells[i] = fill;
        }
        Cache = null;
    }

    /// <summary>
    /// Gets or sets a cell at a specific column. Setting a cell clears the column's hyperlink —
    /// a cell value does not carry one; use <see cref="SetCell(int, ref BufferCell, string?)"/>
    /// to write both.
    /// </summary>
    public BufferCell this[int index]
    {
        get
        {
            if (index < 0 || index >= _length)
                return BufferCell.Empty;
            return _cells[index];
        }
        set
        {
            if (index >= 0 && index < _length)
            {
                _cells[index] = value;
                CellsChanged(index, index + 1);
                if (_links is not null)
                    _links[index] = null;
                if (_tiles is not null)
                    _tiles[index] = 0;
                Cache = null;
            }
        }
    }

    /// <summary>
    /// Sets a cell at a specific column, clearing the column's hyperlink.
    /// </summary>
    public void SetCell(int index, ref BufferCell cell)
    {
        if (index >= 0 && index < _length)
        {
            _cells[index] = cell;
            CellsChanged(index, index + 1);
            if (_links is not null)
                _links[index] = null;
            if (_tiles is not null)
                _tiles[index] = 0;
            Cache = null;
        }
    }

    /// <summary>
    /// Sets a cell and its OSC 8 hyperlink target (null for none) at a specific column.
    /// </summary>
    public void SetCell(int index, ref BufferCell cell, string? hyperlink)
    {
        if (index >= 0 && index < _length)
        {
            _cells[index] = cell;
            CellsChanged(index, index + 1);
            SetLinkUnchecked(index, hyperlink);
            if (_tiles is not null)
                _tiles[index] = 0;
            Cache = null;
        }
    }

    /// <summary>
    /// The OSC 8 hyperlink target of the cell at <paramref name="index"/>, or null when it is not
    /// part of a link (or the column is out of range).
    /// </summary>
    /// <remarks>
    /// Line state keyed by column rather than cell state, but the meaning is the same: OSC 8 opens
    /// a run, the cells written inside it carry the target, and the closing sequence ends the run.
    /// Without it stored, a link exists only as a transient event — it cannot be hit-tested,
    /// survive a redraw, or be serialized.
    /// </remarks>
    public string? GetHyperlink(int index)
    {
        var links = _links;
        return links is not null && (uint)index < (uint)_length ? links[index] : null;
    }

    /// <summary>Sets the OSC 8 hyperlink target (null for none) of the cell at <paramref name="index"/>.</summary>
    public void SetHyperlink(int index, string? hyperlink)
    {
        if (index >= 0 && index < _length)
        {
            SetLinkUnchecked(index, hyperlink);
            Cache = null;
        }
    }

    /// <summary>
    /// True when the line keeps a hyperlink table — some cell on it has carried a link since it
    /// was last blanked. False means <see cref="GetHyperlink"/> is null for every column.
    /// </summary>
    public bool HasHyperlinks => _links is not null;

    /// <summary>
    /// The inline-image tile on the cell at <paramref name="index"/> (packed, see
    /// <see cref="Images.ImageTile"/>), or 0.
    /// </summary>
    public long GetImageTile(int index)
    {
        var tiles = _tiles;
        return tiles is not null && (uint)index < (uint)_length ? tiles[index] : 0;
    }

    /// <summary>Puts an inline-image tile on a cell (0 removes it). The cell's content is untouched.</summary>
    internal void SetImageTile(int index, long tile)
    {
        if ((uint)index >= (uint)_length) return;
        if (tile == 0)
        {
            if (_tiles is not null) _tiles[index] = 0;
            return;
        }
        (_tiles ??= new long[_cells.Length])[index] = tile;
        Cache = null;
    }

    /// <summary>True when some cell on the line has carried an image tile since it was last blanked.</summary>
    public bool HasImageTiles => _tiles is not null;

    /// <summary>Removes every image tile from the line.</summary>
    internal void ClearImageTiles() => _tiles = null;

    private void SetLinkUnchecked(int index, string? hyperlink)
    {
        if (hyperlink is null)
        {
            if (_links is not null)
                _links[index] = null;
            return;
        }
        (_links ??= new string?[_cells.Length])[index] = hyperlink;
    }

    /// <summary>
    /// Gets the cell code point at a specific column.
    /// </summary>
    public int GetCodePoint(int index)
    {
        if (index >= 0 && index < _length)
            return _cells[index].CodePoint;
        return 0;
    }

    /// <summary>
    /// Resizes the line to a new column count.
    /// </summary>
    public void Resize(int cols, BufferCell fillCell)
    {
        if (cols == _length)
            return;

        if (cols > _length)
        {
            var newCells = new BufferCell[cols];
            Array.Copy(_cells, newCells, _length);
            for (int i = _length; i < cols; i++)
            {
                newCells[i] = fillCell;
            }
            _cells = newCells;
        }
        else
        {
            KeepCutCells(cols);
            var newCells = new BufferCell[cols];
            Array.Copy(_cells, newCells, cols);
            _cells = newCells;
        }
        if (_links is not null)
        {
            // Truncating drops the links of the columns cut off; extending leaves the new ones
            // unlinked, as the fill cell has no link.
            var newLinks = new string?[cols];
            Array.Copy(_links, newLinks, Math.Min(cols, _length));
            _links = newLinks;
        }
        if (_tiles is not null)
        {
            var newTiles = new long[cols];
            Array.Copy(_tiles, newTiles, Math.Min(cols, _length));
            _tiles = newTiles;
        }
        Cache = null;
        _length = cols;
    }

    /// <summary>True when a narrower width cut this line and what it cut off is still kept.</summary>
    public bool IsCut => _cutCells is not null;

    /// <summary>
    /// The line's text, right-trimmed, with what a narrower width cut off it. What is written or erased beyond the cut later
    /// counts here too; writing the last column before the cut, or before the margin, ends what was kept from beyond it.
    /// </summary>
    public string WholeText()
    {
        if (_cutCells is null) return TranslateToString(trimRight: true);
        var sb = new StringBuilder();
        for (int i = 0; i < WholeLength; i++)
        {
            var content = WholeCell(i).Content;
            // A column that is on screen takes as many characters here as there, so both texts keep the same offsets.
            sb.Append(i < _length && _cells[i].Content.Length != content.Length ? _cells[i].Content : content);
        }
        return sb.ToString().TrimEnd();
    }

    private int WholeLength => _cutCells is null ? _length : Math.Max(_length, _cutAt + _cutCells.Length);

    private BufferCell WholeCell(int index) =>
        _cutCells is not null && index >= _cutAt && index - _cutAt < _cutCells.Length ? _cutCells[index - _cutAt] : _cells[index];

    private void KeepCutCells(int cols)
    {
        var cutAt = _cutCells is null ? cols : Math.Min(_cutAt, cols);
        var end = WholeLength;
        while (end > cutAt && WholeCell(end - 1) is var cell && (cell.IsSpace() || cell.IsEmpty())) end--;
        var kept = end > cutAt ? new BufferCell[end - cutAt] : null;
        for (int i = cutAt; i < end; i++)
            kept![i - cutAt] = WholeCell(i);
        _cutCells = kept;
        _cutAt = cutAt;
    }

    /// <summary>Tells the kept cells of a change to columns <paramref name="from"/> up to <paramref name="to"/>.</summary>
    private void CellsChanged(int from, int to)
    {
        if (_cutCells is null) return;
        if (from < _cutAt && to >= _cutAt)
        {
            _cutCells = null;
            return;
        }
        // The same at the present margin: what was kept from beyond it no longer continues this row.
        if (from < to && to >= _length && _cutCells.Length > _length - _cutAt)
            Array.Resize(ref _cutCells, _length - _cutAt);
        for (int i = Math.Max(from, _cutAt); i < to && i - _cutAt < _cutCells.Length; i++)
            _cutCells[i - _cutAt] = _cells[i];
    }

    /// <summary>
    /// Makes this line what <c>new BufferLine(Length, fillCell) { IsWrapped = isWrapped }</c>
    /// would be, without allocating — for reusing a line evicted from scrollback.
    /// </summary>
    internal void ResetToBlank(BufferCell fillCell, bool isWrapped)
    {
        Array.Fill(_cells, fillCell, 0, _length);
        _cutCells = null;
        _links = null;
        _tiles = null;
        _isWrapped = isWrapped;
        _lineAttribute = LineAttribute.Normal;
        ClearPromptMarks();
        Cache = null;
    }

    /// <summary>
    /// Fills a range of cells with a specific cell. The filled columns lose their hyperlinks.
    /// </summary>
    public void Fill(BufferCell fillCell, int startCol = 0, int endCol = -1)
    {
        if (endCol == -1)
            endCol = _length;

        for (int i = startCol; i < endCol && i < _length; i++)
        {
            _cells[i] = fillCell;
        }
        CellsChanged(Math.Max(startCol, 0), Math.Min(endCol, _length));

        if (_links is not null)
        {
            if (startCol <= 0 && endCol >= _length)
            {
                _links = null; // the whole line: no link survives, so no table is needed
            }
            else
            {
                for (int i = Math.Max(startCol, 0); i < endCol && i < _length; i++)
                    _links[i] = null;
            }
        }
        if (_tiles is not null)
        {
            if (startCol <= 0 && endCol >= _length)
            {
                _tiles = null;
            }
            else
            {
                for (int i = Math.Max(startCol, 0); i < endCol && i < _length; i++)
                    _tiles[i] = 0;
            }
        }
        Cache = null;
    }

    /// <summary>
    /// Copies cells, with their hyperlinks, from another line (or this one: <paramref name="applyInReverse"/>
    /// copies back to front, for an overlapping shift right).
    /// </summary>
    public void CopyCellsFrom(BufferLine src, int srcCol, int destCol, int length, bool applyInReverse)
    {
        // Links travel with their cells. With neither line holding a table there is nothing to
        // move; with only the destination holding one, the copied-over columns lose theirs.
        if (src._links is not null)
            _links ??= new string?[_cells.Length];
        var srcLinks = src._links;
        var links = _links;
        if (src._tiles is not null)
            _tiles ??= new long[_cells.Length];
        var srcTiles = src._tiles;
        var tiles = _tiles;

        if (applyInReverse)
        {
            for (int i = length - 1; i >= 0; i--)
            {
                if (destCol + i < _length && srcCol + i < src._length)
                {
                    _cells[destCol + i] = src._cells[srcCol + i];
                    if (links is not null)
                        links[destCol + i] = srcLinks?[srcCol + i];
                    if (tiles is not null)
                        tiles[destCol + i] = srcTiles is null ? 0 : srcTiles[srcCol + i];
                }
            }
        }
        else
        {
            for (int i = 0; i < length; i++)
            {
                if (destCol + i < _length && srcCol + i < src._length)
                {
                    _cells[destCol + i] = src._cells[srcCol + i];
                    if (links is not null)
                        links[destCol + i] = srcLinks?[srcCol + i];
                    if (tiles is not null)
                        tiles[destCol + i] = srcTiles is null ? 0 : srcTiles[srcCol + i];
                }
            }
        }
        CellsChanged(destCol, Math.Min(destCol + length, _length));
        Cache = null;
    }

    /// <summary>
    /// Translates the line to a string.
    /// </summary>
    public string TranslateToString(bool trimRight = false, int startCol = 0, int endCol = -1)
    {
        if (endCol == -1)
            endCol = _length;

        var sb = new StringBuilder();
        for (int i = startCol; i < endCol && i < _length; i++)
        {
            var cell = _cells[i];
            sb.Append(cell.Content);
        }

        if (trimRight)
        {
            return sb.ToString().TrimEnd();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Gets the last non-whitespace cell index.
    /// </summary>
    public int GetTrimmedLength()
    {
        for (int i = _length - 1; i >= 0; i--)
        {
            if (!_cells[i].IsSpace() && !_cells[i].IsEmpty())
                return i + 1;
        }
        return 0;
    }

    /// <summary>
    /// Clones the line.
    /// </summary>
    public BufferLine Clone()
    {
        var newLine = new BufferLine(_length);
        newLine._isWrapped = _isWrapped;
        newLine._lineAttribute = _lineAttribute;
        newLine._cutCells = (BufferCell[]?)_cutCells?.Clone();
        newLine._cutAt = _cutAt;
        for (int i = 0; i < _length; i++)
        {
            newLine._cells[i] = _cells[i];
        }
        newLine._links = (string?[]?)_links?.Clone();
        newLine._tiles = (long[]?)_tiles?.Clone();
        newLine.Cache = this.Cache;
        return newLine;
    }

    /// <summary>
    /// Copies the line into another line.
    /// </summary>
    public void CopyFrom(BufferLine line)
    {
        if (_length != line._length)
        {
            _cells = new BufferCell[line._length];
            _length = line._length;
        }

        for (int i = 0; i < _length; i++)
        {
            _cells[i] = line._cells[i];
        }
        _links = (string?[]?)line._links?.Clone();
        _tiles = (long[]?)line._tiles?.Clone();
        _isWrapped = line._isWrapped;
        _lineAttribute = line._lineAttribute;
        _cutCells = (BufferCell[]?)line._cutCells?.Clone();
        _cutAt = line._cutAt;
        this.Cache = line.Cache;
    }

    public IEnumerator<BufferCell> GetEnumerator()
    {
        return _cells.AsEnumerable().GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return _cells.GetEnumerator();
    }
}
