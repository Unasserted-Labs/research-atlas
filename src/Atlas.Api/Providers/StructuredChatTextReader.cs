using System.Text;

namespace Atlas.Api.Providers;

/// <summary>
/// Reads only the top-level content string from an incomplete structured answer. This is a
/// presentation aid, not a JSON validator: the complete answer must still pass the ordinary
/// schema, size, scope and evidence checks before it becomes a saved assistant message.
/// </summary>
internal sealed class StructuredChatTextReader
{
    private enum State { Root, Property, Key, Colon, Value, Content, OtherString, Compound, Primitive, Separator, Done, Invalid }
    private State state;
    private readonly StringBuilder key = new();
    private readonly StringBuilder content = new();
    private bool hasContent;
    private bool escape;
    private int unicodeDigits;
    private int unicodeValue;
    private int depth;
    private bool compoundString;
    private bool compoundEscape;

    public string? Content
    {
        get
        {
            if (!hasContent) return null;
            // A split UTF-16 surrogate pair must never appear as a replacement character in
            // serialized progress. Wait for its second half before publishing that character.
            var length = content.Length;
            if (length > 0 && char.IsHighSurrogate(content[length - 1])) length--;
            return content.ToString(0, length);
        }
    }

    public void Append(string chunk)
    {
        foreach (var c in chunk)
        {
            if (state is State.Invalid or State.Done) return;
            if (state is State.Key or State.Content or State.OtherString)
            {
                ReadString(c);
                continue;
            }
            if (state == State.Compound)
            {
                if (compoundString)
                {
                    if (compoundEscape) compoundEscape = false;
                    else if (c == '\\') compoundEscape = true;
                    else if (c == '"') compoundString = false;
                }
                else if (c == '"') compoundString = true;
                else if (c is '{' or '[') depth++;
                else if ((c is '}' or ']') && --depth == 0) state = State.Separator;
                continue;
            }
            if (state == State.Primitive)
            {
                if (c == ',') state = State.Property;
                else if (c == '}') state = State.Done;
                else if (char.IsWhiteSpace(c)) state = State.Separator;
                continue;
            }
            if (char.IsWhiteSpace(c)) continue;
            switch (state)
            {
                case State.Root:
                    state = c == '{' ? State.Property : State.Invalid;
                    break;
                case State.Property:
                    if (c == '"') { key.Clear(); state = State.Key; }
                    else state = c == '}' ? State.Done : State.Invalid;
                    break;
                case State.Colon:
                    state = c == ':' ? State.Value : State.Invalid;
                    break;
                case State.Value:
                    if (c == '"')
                    {
                        if (key.ToString().Equals("content", StringComparison.OrdinalIgnoreCase))
                        { content.Clear(); hasContent = true; state = State.Content; }
                        else state = State.OtherString;
                    }
                    else if (c is '{' or '[') { depth = 1; state = State.Compound; }
                    else if (c is 't' or 'f' or 'n' or '-' || char.IsAsciiDigit(c)) state = State.Primitive;
                    else state = State.Invalid;
                    break;
                case State.Separator:
                    state = c == ',' ? State.Property : c == '}' ? State.Done : State.Invalid;
                    break;
            }
        }
    }

    private void ReadString(char c)
    {
        if (unicodeDigits > 0)
        {
            var digit = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 : c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
            if (digit < 0) { state = State.Invalid; return; }
            unicodeValue = unicodeValue * 16 + digit;
            if (--unicodeDigits == 0) AppendDecoded((char)unicodeValue);
            return;
        }
        if (escape)
        {
            escape = false;
            if (c == 'u') { unicodeDigits = 4; unicodeValue = 0; return; }
            var decoded = c switch { '"' => '"', '\\' => '\\', '/' => '/', 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => '\0' };
            if (decoded == '\0') { state = State.Invalid; return; }
            AppendDecoded(decoded);
        }
        else if (c == '\\') escape = true;
        else if (c == '"') state = state == State.Key ? State.Colon : State.Separator;
        else if (c < ' ') state = State.Invalid;
        else AppendDecoded(c);
    }

    private void AppendDecoded(char c)
    {
        if (state == State.Key) key.Append(c);
        else if (state == State.Content)
        {
            if (content.Length > 0 && char.IsHighSurrogate(content[^1]) && !char.IsLowSurrogate(c))
            { state = State.Invalid; return; }
            if (char.IsLowSurrogate(c) && (content.Length == 0 || !char.IsHighSurrogate(content[^1])))
            { state = State.Invalid; return; }
            // The ordinary validator caps committed content at 50,000 characters. Keep the
            // same bound for drafts, while continuing to validate the full provider response.
            if (content.Length < 50_000) content.Append(c);
        }
    }
}
