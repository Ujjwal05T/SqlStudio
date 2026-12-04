namespace SqlStudio.Services;

/// <summary>What a stretch of query text is, using the categories SSMS colours (Tools > Options > Fonts and Colors).</summary>
public enum SqlToken
{
    Keyword,
    DataType,
    String,
    Comment,
    SystemFunction,   // COUNT, GETDATE, OBJECT_ID, @@ROWCOUNT
    SystemObject,     // sys.objects, INFORMATION_SCHEMA.TABLES, sysobjects
    StoredProcedure,  // sp_help, xp_cmdshell
    Operator,         // = + * ( ) , . ;
    Variable,         // @name
    Number,
}

/// <summary>Where a line starts: inside a block comment (T-SQL nests them), inside a string, or in plain code.</summary>
public readonly record struct SqlLineState(int CommentDepth, char Quote)
{
    public static readonly SqlLineState Code = new(0, '\0');
}

/// <summary>
/// A small T-SQL scanner. It only needs the state at the start of a line (comment depth, open quote), so the editor can colour just
/// the lines on screen of a file of any size: <see cref="Advance"/> finds the state at the end of a line without building tokens.
/// </summary>
public static class SqlSyntax
{
    /// <summary>The state after this line, without producing tokens. Cheap enough to run over millions of characters.</summary>
    public static SqlLineState Advance(string line, SqlLineState state) => Scan(line, state, null);

    /// <summary>Reports every coloured stretch of the line (plain identifiers and spaces are not reported) and returns the state after it.</summary>
    public static SqlLineState Tokenize(string line, SqlLineState state, Action<int, int, SqlToken> emit) => Scan(line, state, emit);

    static SqlLineState Scan(string s, SqlLineState state, Action<int, int, SqlToken>? emit)
    {
        var depth = state.CommentDepth;
        var quote = state.Quote;
        var i = 0;
        var n = s.Length;
        while (i < n)
        {
            if (depth > 0)
            {
                var start = i;
                while (i < n && depth > 0)
                {
                    if (s[i] == '*' && i + 1 < n && s[i + 1] == '/') { depth--; i += 2; }
                    else if (s[i] == '/' && i + 1 < n && s[i + 1] == '*') { depth++; i += 2; }
                    else i++;
                }
                emit?.Invoke(start, i - start, SqlToken.Comment);
                continue;
            }
            if (quote != '\0')
            {
                var start = i;
                while (i < n)
                {
                    if (s[i] == quote)
                    {
                        if (i + 1 < n && s[i + 1] == quote) { i += 2; continue; } // '' is an escaped quote
                        i++;
                        quote = '\0';
                        break;
                    }
                    i++;
                }
                emit?.Invoke(start, i - start, SqlToken.String);
                continue;
            }

            var c = s[i];
            if (c == '-' && i + 1 < n && s[i + 1] == '-')
            {
                emit?.Invoke(i, n - i, SqlToken.Comment);
                break;
            }
            if (c == '/' && i + 1 < n && s[i + 1] == '*')
            {
                depth = 1;
                var start = i;
                i += 2;
                while (i < n && depth > 0)
                {
                    if (s[i] == '*' && i + 1 < n && s[i + 1] == '/') { depth--; i += 2; }
                    else if (s[i] == '/' && i + 1 < n && s[i + 1] == '*') { depth++; i += 2; }
                    else i++;
                }
                emit?.Invoke(start, i - start, SqlToken.Comment);
                continue;
            }
            if (c == '\'' || c == '"')
            {
                quote = c;
                // The opening quote starts a string stretch; the loop above colours it (and carries it onto the next line if unclosed).
                var start = i;
                i++;
                while (i < n)
                {
                    if (s[i] == quote)
                    {
                        if (i + 1 < n && s[i + 1] == quote) { i += 2; continue; }
                        i++;
                        quote = '\0';
                        break;
                    }
                    i++;
                }
                emit?.Invoke(start, i - start, SqlToken.String);
                continue;
            }
            if (c == '[')
            {
                // [bracketed identifier]: plain text, but ]] is an escaped bracket
                i++;
                while (i < n)
                {
                    if (s[i] == ']')
                    {
                        if (i + 1 < n && s[i + 1] == ']') { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                continue;
            }
            if (emit is null)
            {
                i++;
                continue;
            }

            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < n && char.IsAsciiDigit(s[i + 1]) && !PrecededByWord(s, i)))
            {
                var start = i;
                if (c == '0' && i + 1 < n && (s[i + 1] == 'x' || s[i + 1] == 'X'))
                {
                    i += 2;
                    while (i < n && char.IsAsciiHexDigit(s[i])) i++;
                }
                else
                {
                    while (i < n && (char.IsAsciiDigit(s[i]) || s[i] == '.')) i++;
                    if (i < n && (s[i] == 'e' || s[i] == 'E'))
                    {
                        var j = i + 1;
                        if (j < n && (s[j] == '+' || s[j] == '-')) j++;
                        if (j < n && char.IsAsciiDigit(s[j]))
                        {
                            while (j < n && char.IsAsciiDigit(s[j])) j++;
                            i = j;
                        }
                    }
                }
                emit(start, i - start, SqlToken.Number);
                continue;
            }
            if (c == '@')
            {
                var start = i;
                i++;
                var global = i < n && s[i] == '@';
                if (global) i++;
                while (i < n && IsWordChar(s[i])) i++;
                emit(start, i - start, global ? SqlToken.SystemFunction : SqlToken.Variable);
                continue;
            }
            if (IsWordStart(c))
            {
                var start = i;
                while (i < n && IsWordChar(s[i])) i++;
                var word = s.AsSpan(start, i - start);
                var afterDot = start > 0 && s[start - 1] == '.';
                var beforeDot = i < n && s[i] == '.';
                if (!afterDot && beforeDot && (word.Equals("sys", StringComparison.OrdinalIgnoreCase) || word.Equals("INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase)))
                {
                    emit(start, i - start, SqlToken.SystemObject);
                    // the object after the schema is a system object too: sys.objects, INFORMATION_SCHEMA.TABLES
                    var j = i + 1;
                    var k = j;
                    while (k < n && IsWordChar(s[k])) k++;
                    if (k > j)
                    {
                        emit(i, 1, SqlToken.Operator);
                        emit(j, k - j, SqlToken.SystemObject);
                        i = k;
                    }
                    continue;
                }
                if (!afterDot)
                {
                    var next = i;
                    while (next < n && s[next] == ' ') next++;
                    var kind = SqlWords.Classify(word, next < n && s[next] == '(');
                    if (kind is { } k2)
                        emit(start, i - start, k2);
                }
                continue;
            }
            if (SqlWords.IsOperator(c))
                emit(i, 1, SqlToken.Operator);
            i++;
        }
        return new SqlLineState(depth, quote);
    }

    static bool IsWordStart(char c) => char.IsLetter(c) || c == '_' || c == '#';
    static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '#' || c == '$' || c == '@';
    static bool PrecededByWord(string s, int i) => i > 0 && (IsWordChar(s[i - 1]) || s[i - 1] == ']');
}
