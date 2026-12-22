namespace StationeersIC10Editor;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

using ImGuiNET;

using UnityEngine;

using static Settings;

public struct CodeSize
{
    public int NumLines;
    public int MaxLineLength;
    public int NumBytes;

    public static bool operator ==(CodeSize a, CodeSize b) => a.Equals(b);
    public static bool operator !=(CodeSize a, CodeSize b) => !a.Equals(b);

    public override bool Equals(object obj)
    {
        var other = (CodeSize)obj;
        if (other == null)
            return false;
        return NumLines == other.NumLines &&
               MaxLineLength == other.MaxLineLength &&
               NumBytes == other.NumBytes;
    }

    public override readonly int GetHashCode()
    {
        return NumLines.GetHashCode() ^ MaxLineLength.GetHashCode() ^ NumBytes.GetHashCode();
    }
}

public abstract class ICodeFormatter
{
    public static uint ColorDefault = 0xFFFFFFFF;
    public static uint ColorError = ColorFromHTML("#ff0000");
    public static uint ColorWarning = ColorFromHTML("#ff8f00");
    public static uint ColorComment = ColorFromHTML("#808080");
    public static uint ColorLineNumber = ColorFromHTML("#808080");
    public static uint ColorSelection = ColorFromHTML("#1a44b0ff");
    public static uint ColorNumber = ColorFromHTML("#20b2aa");

    public static Style DefaultStyle = new Style
    {
        Color = ColorDefault,
        Background = 0
    };

    public CodeSize CodeSize = new();
    public StyledText Lines = [];
    public string RawText => Lines.RawText;
    public StyledLine CurrentLine
    {
        get
        {
            if (_lastCaretPos.Line >= 0 && _lastCaretPos.Line < Lines.Count)
                return Lines[_lastCaretPos.Line];
            return null;
        }
    }
    public string Name = "";

    protected StyledText _status = null;
    protected StyledText _autocomplete = null;
    protected string _autocompleteInsertText = null;

    public const int MaxAutocompleteLines = 15;
    // full list of completions for the word starting at _suggestionStart
    protected List<StyledLine> _suggestions = null;
    protected TextPosition _suggestionStart;
    protected string _suggestionWord = null;

    // Tab cycling through _suggestions, index -1 is the originally typed word
    private List<StyledLine> _cycleSuggestions = null;
    private int _cycleIndex = -1;
    private string _cycleOriginal;
    private TextPosition _cycleStart;
    private TextPosition _cycleCaret;
    private string _cycleLineText;
    public bool IsCyclingAutocomplete => KeepAutocompleteCycle();
    protected StyledText _tooltip = null;
    protected TextPosition _lastCaretPos = new TextPosition(-1, -1);
    protected Vector2 _lastMousePos = new Vector2(-1, -1);
    public Editor Editor;

    public Vector2 MousePos => _lastMousePos;
    public TextPosition CaretPos => _lastCaretPos;

    public StyledText Status => _status;
    public StyledText Tooltip => _tooltip;

    public Action OnCodeChanged = () => { };
    public Action OnCaretMoved = () => { };

    public virtual StyledLine ParseLine(string line)
    {
        var sline = new StyledLine(line);
        sline.Add(new Token(0, line, DefaultStyle));
        return sline;
    }

    public ICodeFormatter()
    {
        OnCodeChanged += () =>
        {
            _status = null;
            _tooltip = null;
            UpdateStatus();
            if (!KeepAutocompleteCycle())
            {
                ClearAutocomplete();
                if (NeedsUpdateAutocomplete())
                    UpdateAutocomplete();
            }
            UpdateCodeSize();
        };

        OnCaretMoved += () =>
        {
            _status = null;
            UpdateStatus();
            if (!KeepAutocompleteCycle())
            {
                ClearAutocomplete();
                if (NeedsUpdateAutocomplete())
                    UpdateAutocomplete();
            }
        };
    }

    public static uint ColorFromHTML(string htmlColor)
    {
        if (string.IsNullOrWhiteSpace(htmlColor))
            return ColorDefault;

        if (htmlColor.StartsWith("0x"))
            htmlColor = htmlColor.Substring(2);
        if (!htmlColor.StartsWith("#"))
        {
            // Simple Color Map fallback
            switch (htmlColor.ToLower())
            {
                case "blue":
                    return 0xFFFF0000; // ImGui is ABGR/RGBA depending on backend, keeping logic same as before
                case "red":
                    return 0xFF0000FF;
                case "green":
                    return 0xFF00FF00;
                case "white":
                    return 0xFFFFFFFF;
                case "black":
                    return 0xFF000000;
                case "yellow":
                    return 0xFF00FFFF;
                case "orange":
                    return 0xFF2B66FF;
                case "purple":
                    return 0xFFA72C73;
                case "gray":
                case "grey":
                    return 0xFF808080;
                case "khaki":
                    return 0xFF3F6363;
                case "brown":
                    return 0xFF2B3C63;
                case "pink":
                    return 0xFF991CE4;
                default:
                    return ColorDefault;
            }
        }
        htmlColor = htmlColor.TrimStart('#');
        if (
            uint.TryParse(
                htmlColor,
                System.Globalization.NumberStyles.HexNumber,
                null,
                out uint rgb
            )
        )
        {
            byte a = 0xFF;
            if (htmlColor.Length > 6)
            {
                a = (byte)(rgb & 0xFF);
                rgb = rgb >> 8;
            }
            var r = (byte)((rgb >> 16) & 0xFF);
            var g = (byte)((rgb >> 8) & 0xFF);
            var b = (byte)(rgb & 0xFF);
            return ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
        }
        return ColorDefault;
    }

    public static uint ColorFromVector4(Vector4 color)
    {
        var r = (uint)(color.x * 255);
        var g = (uint)(color.y * 255);
        var b = (uint)(color.z * 255);
        var a = (uint)(color.w * 255);
        return (a << 24) | (b << 16) | (g << 8) | r;
    }

    public static uint ColorFromVector4(float r, float g, float b, float a = 1.0f)
    {
        return (uint)(a * 255) << 24 | (uint)(b * 255) << 16 | (uint)(g * 255) << 8 | (uint)(r * 255);
    }


    public virtual void ReplaceLine(int index, string newLine)
    {
        RemoveLine(index);
        InsertLine(index, newLine);
    }

    public virtual void AppendLine(string line)
    {
        Lines.Add(ParseLine(line));
    }

    public virtual void InsertLine(int index, string line)
    {
        Lines.Insert(index, ParseLine(line));
    }

    public virtual void RemoveLine(int index)
    {
        Lines.RemoveAt(index);
    }

    public virtual void ResetCode(string code)
    {
        var lines = code.Split('\n');
        Lines.Clear();
        // L.Debug($"Resetting code with {lines.Length} lines");
        foreach (var line in lines)
            AppendLine(line);
        OnCodeChanged();
    }

    public virtual void AfterDrawLines(Vector2 pos, Vector2 size)
    {
        // // Example: Draw a button at the top-right corner to toggle read-only mode
        // float width = 60;
        // ImGui.SetCursorScreenPos(
        //     pos + new Vector2(
        //         size.x - width - 10,
        //         0
        //     )
        // );
        //
        // string label = Editor.IsReadOnly ? "RO" : "RW";
        //
        // if (ImGui.Button(label, new Vector2(width, 0)))
        //     Editor.IsReadOnly = !Editor.IsReadOnly;
    }

    public Dictionary<int, Style> LineStyles = new Dictionary<int, Style>();

    public virtual void DrawLine(int lineIndex, TextRange selection)
    {
        Vector2 pos = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();

        StyledLine line = Lines[lineIndex];

        Style lineStyle = line.Style;

        if (LineStyles.TryGetValue(lineIndex, out Style style))
            lineStyle = style;

        if (lineStyle.Background > 0)
        {
            drawList.AddRectFilled(
                new Vector2(
                    pos.x,
                    pos.y
                ),
                new Vector2(
                    pos.x + ImGui.GetContentRegionAvail().x,
                    pos.y + LineHeight
                ),
                style.Background
            );
        }

        if (lineStyle.Color > 0)
        {
            if (style.Color > 0)
            {
                drawList.AddLine(
                    pos,
                    pos + LineHeight * Vector2.up,
                    style.Color,
                    5.0f
                );
            }
        }


        line.DrawBackground(pos, lineIndex);
        // Calculate Selection Rect
        if (selection)
        {
            float lineHeight = ImGui.GetTextLineHeightWithSpacing();
            if (selection.Start.Line <= lineIndex && selection.End.Line >= lineIndex)
            {
                var selectionMin = lineIndex == selection.Start.Line ? selection.Start.Col : 0;
                var selectionMax = lineIndex == selection.End.Line ? selection.End.Col : line.Length;

                selectionMin = Mathf.Clamp(selectionMin, 0, line.Length);
                selectionMax = Mathf.Clamp(selectionMax, 0, line.Length);

                Vector2 selStart = new Vector2(pos.x + (CharWidth * selectionMin), pos.y);
                Vector2 selEnd = new Vector2(
                    pos.x + (CharWidth * selectionMax),
                    pos.y + lineHeight
                );

                drawList.AddRectFilled(selStart, selEnd, ICodeFormatter.ColorSelection);
            }
        }

        // Draw the actual line content using its SemanticTokens
        DrawLineText(line, pos, lineIndex);
    }

    protected virtual void DrawLineText(StyledLine line, Vector2 pos, int lineIndex) => line.DrawText(pos, lineIndex);

    public virtual string Compile() => RawText;

    public virtual void UpdateCodeSize()
    {
        CodeSize.NumLines = Lines.Count;
        CodeSize.NumBytes = RawText.Length;
        CodeSize.MaxLineLength = 0;
        foreach (var line in Lines)
        {
            if (line.Length > CodeSize.MaxLineLength)
                CodeSize.MaxLineLength = line.Length;
        }
    }

    public virtual void UpdateTooltip(TextPosition mouseTextPos)
    {
        _tooltip = null;
        if (!(bool)mouseTextPos)
            return;

        var token = Lines.GetTokenAtPosition(mouseTextPos);
        if (token == null)
            return;

        _tooltip = token.Tooltip;
        if (token.Error != null)
        {
            _tooltip = token.Error;
        }
    }

    public virtual void UpdateStatus()
    {
        _status = null;
        if (!(bool)CaretPos)
            return;

        var token = Lines.GetTokenAtPosition(CaretPos);
        if (token == null)
            return;

        _status = token.Error;
    }

    public virtual bool NeedsUpdateAutocomplete()
    {
        if (!Settings.EnableAutoComplete)
            return false;

        if (Editor.KeyMode != KeyMode.Insert)
            return false;

        var caret = Editor.CaretPos;

        if (caret.Col == 0)
            return false;

        if (caret.Line >= Lines.Count)
            return false;

        if (!Editor.IsWordEnd(caret) && caret.Col < Lines[caret.Line].Length)
            return false;

        return true;
    }


    public virtual void UpdateAutocomplete()
    {
        ClearAutocomplete();
    }

    protected void ClearAutocomplete()
    {
        _autocomplete = null;
        _autocompleteInsertText = null;
        _suggestions = null;
        _suggestionWord = null;
    }

    // Sets the completions for word (starting at wordStart) and the text to insert with Tab (common prefix)
    protected void SetSuggestions(List<StyledLine> suggestions, TextPosition wordStart, string word, bool appendSpaceIfUnique)
    {
        _suggestions = suggestions;
        _suggestionStart = wordStart;
        _suggestionWord = word;
        _autocompleteInsertText = null;

        string commonPrefix = null;
        foreach (var s in suggestions)
        {
            if (commonPrefix == null)
            {
                commonPrefix = s.Text;
                continue;
            }
            int i = 0;
            int len = Math.Min(commonPrefix.Length, s.Text.Length);
            while (i < len && commonPrefix[i] == s.Text[i])
                i++;
            commonPrefix = commonPrefix.Substring(0, i);
        }

        if (commonPrefix != null && commonPrefix.StartsWith(word) && commonPrefix.Length > word.Length)
            _autocompleteInsertText = commonPrefix.Substring(word.Length) + (appendSpaceIfUnique && suggestions.Count == 1 ? " " : "");

        BuildAutocompleteDisplay(-1);
    }

    private void BuildAutocompleteDisplay(int selected)
    {
        var suggestions = _cycleSuggestions ?? _suggestions;
        int n = suggestions.Count;
        int first = n > MaxAutocompleteLines ? Mathf.Clamp(selected - MaxAutocompleteLines / 2, 0, n - MaxAutocompleteLines) : 0;
        int last = Math.Min(n, first + MaxAutocompleteLines);

        int width = 0;
        for (int i = first; i < last; i++)
            width = Math.Max(width, suggestions[i].Length);

        var text = new StyledText();
        var moreColor = ColorFromHTML("#888888");
        if (first > 0)
            text.AddLine($"... {first} more", moreColor);
        for (int i = first; i < last; i++)
        {
            if (i != selected)
            {
                text.Add(suggestions[i]);
                continue;
            }
            var line = new StyledLine(suggestions[i].Text.PadRight(width));
            foreach (var t in suggestions[i])
                line.Add(new Token(t.Column, t.Text, new Style(t.Style.Color, ColorSelection), t.Type));
            if (width > suggestions[i].Length)
                line.Add(new Token(suggestions[i].Length, new string(' ', width - suggestions[i].Length), new Style(0, ColorSelection)));
            text.Add(line);
        }
        if (last < n)
            text.AddLine($"... and {n - last} more", moreColor);
        _autocomplete = text;
    }

    private void ReplaceCycleWord(string word)
    {
        var line = Lines[_cycleStart.Line].Text;
        int end = Math.Min(_cycleCaret.Col, line.Length);
        line = line.Substring(0, _cycleStart.Col) + word + line.Substring(end);
        Editor.ReplaceLine(_cycleStart.Line, line);
        Editor.CaretPos = new TextPosition(_cycleStart.Line, _cycleStart.Col + word.Length);
        _cycleCaret = Editor.CaretPos;
        _cycleLineText = line;
    }

    private void StepAutocompleteCycle(int direction)
    {
        int n = _cycleSuggestions.Count + 1;
        _cycleIndex = ((_cycleIndex + 1 + direction) % n + n) % n - 1;
        ReplaceCycleWord(_cycleIndex < 0 ? _cycleOriginal : _cycleSuggestions[_cycleIndex].Text);
        BuildAutocompleteDisplay(_cycleIndex);
    }

    // The cycle ends (keeping the current suggestion) as soon as code or caret change by anything else
    private bool KeepAutocompleteCycle()
    {
        if (_cycleSuggestions == null)
            return false;
        if (Editor.CaretPos == _cycleCaret && _cycleCaret.Line < Lines.Count && Lines[_cycleCaret.Line].Text == _cycleLineText)
            return true;
        _cycleSuggestions = null;
        return false;
    }

    // Restores the originally typed word, returns false if not cycling
    public bool CancelAutocompleteCycle()
    {
        if (!KeepAutocompleteCycle())
            return false;
        ReplaceCycleWord(_cycleOriginal);
        _cycleSuggestions = null;
        return true;
    }

    public virtual void PerformAutocomplete(bool backwards = false)
    {
        if (KeepAutocompleteCycle())
        {
            StepAutocompleteCycle(backwards ? -1 : 1);
            return;
        }

        if (_autocompleteInsertText == null)
        {
            if (_suggestions == null || _suggestions.Count == 0 || _suggestionWord == null)
                return;
            var wordEnd = new TextPosition(_suggestionStart.Line, _suggestionStart.Col + _suggestionWord.Length);
            if (Editor.CaretPos != wordEnd)
                return;
            _cycleSuggestions = _suggestions;
            _cycleIndex = -1;
            _cycleOriginal = _suggestionWord;
            _cycleStart = _suggestionStart;
            _cycleCaret = wordEnd;
            StepAutocompleteCycle(backwards ? -1 : 1);
            return;
        }

        var newLine = CurrentLine.Text;
        newLine = newLine.Insert(
            _lastCaretPos.Col,
            _autocompleteInsertText
        );

        Editor.ReplaceLine(_lastCaretPos.Line, newLine);
        Editor.CaretPos = new TextPosition(
            Editor.CaretPos.Line,
            Editor.CaretPos.Col + _autocompleteInsertText.Length
        );
    }

    public virtual void Update(TextPosition caretPos, Vector2 mousePos, TextPosition mouseTextPos)
    {
        bool hasMouseMoved = !mousePos.Equals(_lastMousePos);
        bool hasCaretMoved = !caretPos.Equals(_lastCaretPos);

        _lastCaretPos = caretPos;
        _lastMousePos = mousePos;

        if (hasMouseMoved)
            UpdateTooltip(mouseTextPos);
        if (hasCaretMoved)
            OnCaretMoved();
    }

    public virtual void DrawStatus(Vector2 pos)
    {
        if (Status != null)
            Status.Draw(pos);
    }

    public virtual void DrawButtons()
    { }

    public virtual void DrawTooltip(Vector2 pos)
    {
        using var _cbg = new ScopedStyleColor(ImGuiCol.PopupBg, ColorFromVector4(0.1f, 0.1f, 0.2f, 1.0f));
        if (Tooltip == null || Tooltip.Count == 0)
            return;
        ImGui.SetNextWindowSize(
            new Vector2(Tooltip.Width, Tooltip.Height) + 2 * ImGui.GetStyle().WindowPadding
        );
        ImGui.BeginTooltip();
        Tooltip.Draw(ImGui.GetCursorScreenPos());
        ImGui.EndTooltip();
    }

    public virtual void DrawAutocomplete(Vector2 pos)
    {
        if (_autocomplete != null)
        {
            // align suggestions with the start of the word, so the list does not move while typing or cycling
            if (_suggestions != null && Editor.CaretLine == _suggestionStart.Line)
                pos.x -= CharWidth * (Editor.CaretCol - _suggestionStart.Col) + ImGui.GetStyle().WindowPadding.x;

            var completeSize = new Vector2(
                _autocomplete.Width + 2 * ImGui.GetStyle().WindowPadding.x,
                _autocomplete.Height + 2 * ImGui.GetStyle().WindowPadding.y
            );

            // content size is set explicitly to the text height, so measure against the visible window area instead
            float windowTop = ImGui.GetWindowPos().y;
            float windowBottom = windowTop + ImGui.GetWindowHeight() - 5.0f;
            if (ImGui.GetScrollMaxX() > 0.0f)
                windowBottom -= ImGui.GetStyle().ScrollbarSize;
            float bottomSize = windowBottom - pos.y;
            if (bottomSize < completeSize.y)
            {
                float above = pos.y - 2.0f * LineHeight - completeSize.y;
                if (above >= windowTop)
                    pos.y = above;
                else
                {
                    pos.y -= completeSize.y - bottomSize;
                    pos.x += CharWidth * 2;
                }
            }
            var list = ImGui.GetWindowDrawList();
            list.PushClipRectFullScreen();
            list.AddRectFilled(pos, pos + completeSize, ImGui.ColorConvertFloat4ToU32(new Vector4(0.2f, 0.2f, 0.2f, 0.9f)), 5.0f);
            _autocomplete.Draw(pos + ImGui.GetStyle().WindowPadding);
            list.PopClipRect();
        }
    }

    public static string EncodeB64(string source)
    {
        if (string.IsNullOrEmpty(source))
            return "";

        byte[] bytes = Encoding.UTF8.GetBytes(source);

        using (var memoryStream = new MemoryStream())
        {
            using (var gzipStream = new GZipStream(memoryStream, CompressionMode.Compress))
                gzipStream.Write(bytes, 0, bytes.Length);
            return Convert.ToBase64String(memoryStream.ToArray());
        }
    }

    public static string DecodeB64(string source)
    {
        if (string.IsNullOrEmpty(source))
            return "";

        byte[] compressedBytes = Convert.FromBase64String(source);

        using (var memoryStream = new MemoryStream(compressedBytes))
        using (var gzipStream = new GZipStream(memoryStream, CompressionMode.Decompress))
        using (var outputStream = new MemoryStream())
        {
            gzipStream.CopyTo(outputStream);

            return Encoding.UTF8.GetString(outputStream.ToArray());
        }
    }

    public static string EncodeSource(string source, string tag, int wrapLength = 90)
    {
        if (!string.IsNullOrEmpty(tag))
            tag += ": ";

        var result = new StringBuilder();

        var encoded = tag + EncodeB64(source);
        int i = 0;
        while (i < encoded.Length)
        {
            var chunk = encoded.Substring(i, Math.Min(90, encoded.Length - i));
            result.Append("\n# " + chunk);
            i += chunk.Length;
        }
        return result.ToString();
    }

    public static string ExtractEncodedSource(string code, string tag)
    {
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(tag))
        {
            L.Debug("No code or tag provided for extraction.");
            return "";
        }

        tag = "# " + tag + ":";

        if (!code.Contains(tag))
        {
            L.Debug("Tag not found in code for extraction.");
            return "";
        }

        try
        {
            var parts = code.Split(
                new string[] { tag },
                System.StringSplitOptions.None
            );

            if (parts.Length >= 2)
                return DecodeB64(parts[1].Replace("\n# ", "").Trim());
        }
        catch (Exception e)
        {
            L.Info($"Exception during extraction: {e}");
        }

        L.Debug("No encoded source found after tag for extraction.");
        return "";
    }
}
