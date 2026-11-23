using System.Text;

namespace RemoteOps.Executor.Tools;

/// <summary>
/// agent 自己写的 SQL 在执行前的语句检查。
/// 注意（docs/adr/0007）：这是唯一的防护，挡不住所有带副作用的写法，所以规则偏保守：宁可误拒，让 agent 换个写法。
/// 检查前先把字符串、引号标识符和注释剥掉，只看真正的关键字。
/// </summary>
public static class SqlGuard
{
    /// <summary>出现在语句任何位置都拒绝的关键字（写操作、DDL、权限、事务、执行过程等）。</summary>
    private static readonly HashSet<string> ForbiddenWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "UPSERT", "DROP", "ALTER", "CREATE", "TRUNCATE", "RENAME",
        "GRANT", "REVOKE", "DENY", "EXEC", "EXECUTE", "CALL", "DO", "SET", "DECLARE",
        "COMMIT", "ROLLBACK", "SAVEPOINT", "BEGIN", "LOCK", "UNLOCK", "INTO", "COPY", "HANDLER",
        "OUTFILE", "DUMPFILE", "SHUTDOWN", "KILL", "VACUUM", "REINDEX", "CLUSTER", "REFRESH",
        "NOTIFY", "LISTEN", "PREPARE", "DEALLOCATE", "USE", "BULK", "OPENROWSET", "OPENQUERY",
        "OPENDATASOURCE", "RECONFIGURE", "BACKUP", "RESTORE", "CHECKPOINT", "DBCC", "ATTACH", "DETACH",
        "PRAGMA", "IMPORT", "FLASHBACK", "PURGE", "COMMENT",
    };

    /// <summary>后面跟着 ( 时是普通函数（可以用），否则是语句（拒绝）。</summary>
    private static readonly HashSet<string> WordsAllowedAsFunction = new(StringComparer.OrdinalIgnoreCase)
    {
        "REPLACE", "LOAD", "ANALYZE",
    };

    /// <summary>有副作用或会拖垮数据库的函数。允许带 pg_ / sys_（人大金仓）前缀的同名函数一起命中。</summary>
    private static readonly HashSet<string> ForbiddenFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "SLEEP", "PG_SLEEP", "BENCHMARK", "WAITFOR", "GET_LOCK", "RELEASE_LOCK", "RELEASE_ALL_LOCKS",
        "LOAD_FILE", "TERMINATE_BACKEND", "CANCEL_BACKEND", "READ_FILE", "READ_BINARY_FILE", "LS_DIR",
        "STAT_FILE", "LO_IMPORT", "LO_EXPORT", "DBLINK", "DBLINK_EXEC", "SET_CONFIG", "NEXTVAL", "SETVAL",
        "ADVISORY_LOCK", "ADVISORY_XACT_LOCK", "TRY_ADVISORY_LOCK", "RELOAD_CONF", "ROTATE_LOGFILE",
        "SWITCH_WAL", "CREATE_RESTORE_POINT", "FILE_WRITE", "SP_EXECUTESQL",
    };

    /// <summary>这些前缀开头的名字一律拒绝：SQL Server 的扩展/系统过程、达梦/Oracle 的系统包。</summary>
    private static readonly string[] ForbiddenPrefixes = { "XP_", "SP_", "DBMS_", "UTL_", "SF_", "SP_OA" };

    /// <summary>检查语句，返回去掉末尾分号后的 SQL；不通过时抛出 <see cref="ToolException"/>。</summary>
    public static string Check(string sql, IReadOnlyCollection<string> deniedTables)
    {
        // 反斜杠是否算转义符因数据库而异（MySQL 算，PostgreSQL 标准字符串不算）。
        // 两种理解都检查一遍，任何一种不通过就拒绝，避免利用差异把关键字藏进"字符串"里。
        Validate(Tokenize(sql, backslashEscapes: true), deniedTables);
        Validate(Tokenize(sql, backslashEscapes: false), deniedTables);
        return sql.TrimEnd().TrimEnd(';').TrimEnd();
    }

    private static void Validate(List<Token> tokens, IReadOnlyCollection<string> deniedTables)
    {

        // 末尾允许一个分号，其他位置的分号意味着多条语句。
        int last = tokens.Count - 1;
        while (last >= 0 && tokens[last].Kind == TokenKind.Symbol && tokens[last].Text == ";")
        {
            last--;
        }

        if (last < 0)
        {
            throw new ToolException("SQL 为空。");
        }

        tokens = tokens.Take(last + 1).ToList();
        if (tokens.Any(t => t.Kind == TokenKind.Symbol && t.Text == ";"))
        {
            throw new ToolException("一次只能执行一条语句，请去掉中间的分号。");
        }

        Token? first = tokens.FirstOrDefault(t => !(t.Kind == TokenKind.Symbol && t.Text == "("));
        if (first is not { Kind: TokenKind.Word } || !(first.Is("SELECT") || first.Is("WITH")))
        {
            throw new ToolException("只允许 SELECT 查询（可以用 WITH 开头的公用表表达式）。");
        }

        for (int i = 0; i < tokens.Count; i++)
        {
            Token t = tokens[i];
            if (t.Kind != TokenKind.Word)
            {
                continue;
            }

            bool callsFunction = i + 1 < tokens.Count && tokens[i + 1].Kind == TokenKind.Symbol && tokens[i + 1].Text == "(";
            if (ForbiddenWords.Contains(t.Text) || (WordsAllowedAsFunction.Contains(t.Text) && !callsFunction))
            {
                throw new ToolException($"查询里不允许出现“{t.Text}”。如果它是列名或表名，请用引号括起来。");
            }

            if (t.Is("FOR") && i + 1 < tokens.Count && (tokens[i + 1].Is("SHARE") || tokens[i + 1].Is("NO") || tokens[i + 1].Is("KEY")))
            {
                throw new ToolException("不允许加锁的查询（FOR SHARE 等）。");
            }

            if (IsForbiddenName(t.Text))
            {
                throw new ToolException($"查询里不允许调用“{t.Text}”。");
            }
        }

        if (deniedTables.Count > 0)
        {
            foreach (Token t in tokens.Where(t => t.Kind is TokenKind.Word or TokenKind.QuotedIdentifier))
            {
                if (deniedTables.Any(d => MatchesTable(d, t.Text)))
                {
                    throw new ToolException($"本地策略禁止查询表“{t.Text}”。");
                }
            }
        }
    }

    private static bool IsForbiddenName(string word)
    {
        string name = word.Contains('.') ? word[(word.LastIndexOf('.') + 1)..] : word;
        foreach (string prefix in ForbiddenPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || word.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (ForbiddenFunctions.Contains(name))
        {
            return true;
        }

        foreach (string prefix in new[] { "PG_", "SYS_" })
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && ForbiddenFunctions.Contains(name[prefix.Length..]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>denied 可以是 table 或 schema.table；标识符可以是 table、schema.table 或 db.schema.table。</summary>
    private static bool MatchesTable(string denied, string identifier)
    {
        string[] d = denied.Split('.', StringSplitOptions.TrimEntries);
        string[] id = identifier.Split('.', StringSplitOptions.TrimEntries);
        if (d.Length > id.Length)
        {
            return false;
        }

        for (int i = 1; i <= d.Length; i++)
        {
            if (!string.Equals(d[^i], id[^i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private enum TokenKind { Word, QuotedIdentifier, Symbol }

    private sealed record Token(TokenKind Kind, string Text)
    {
        public bool Is(string word) => Kind == TokenKind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 极简词法分析：去掉字符串、注释，识别单词（含 a.b.c 形式）、引号标识符和符号。
    /// 引号标识符（"x"、[x]、`x`）的内容保留，用于禁止表检查；它不会被当成关键字。
    /// </summary>
    private static List<Token> Tokenize(string sql, bool backslashEscapes)
    {
        var tokens = new List<Token>();
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '-' && Peek(sql, i + 1) == '-')
            {
                while (i < sql.Length && sql[i] != '\n')
                {
                    i++;
                }
            }
            else if (c == '#')
            {
                // MySQL 的行注释。
                while (i < sql.Length && sql[i] != '\n')
                {
                    i++;
                }
            }
            else if (c == '/' && Peek(sql, i + 1) == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    throw new ToolException("SQL 里的注释没有闭合。");
                }

                i = end + 2;
            }
            else if (c == '\'')
            {
                i = SkipQuoted(sql, i, '\'', "字符串", backslashEscapes);
            }
            else if (c is '"' or '`')
            {
                // MySQL 默认把 "..." 当字符串（支持反斜杠转义），其他库当标识符。
                int end = SkipQuoted(sql, i, c, "引号标识符", backslashEscapes && c == '"');
                AppendIdentifier(tokens, sql[(i + 1)..(end - 1)].Replace(new string(c, 2), c.ToString()));
                i = end;
            }
            else if (c == '[')
            {
                int end = sql.IndexOf(']', i + 1);
                if (end < 0)
                {
                    throw new ToolException("SQL 里的 [ ] 没有闭合。");
                }

                AppendIdentifier(tokens, sql[(i + 1)..end]);
                i = end + 1;
            }
            else if (c == '$' && TryDollarQuote(sql, i, out int dollarEnd))
            {
                i = dollarEnd;
            }
            else if (char.IsLetter(c) || c == '_' || c == '@')
            {
                int start = i;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$' or '#' or '@'))
                {
                    i++;
                }

                AppendWord(tokens, sql[start..i]);
            }
            else if (char.IsDigit(c))
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '.'))
                {
                    i++;
                }
            }
            else
            {
                tokens.Add(new Token(TokenKind.Symbol, c.ToString()));
                i++;
            }
        }

        return tokens;
    }

    private static char Peek(string s, int i) => i < s.Length ? s[i] : '\0';

    /// <summary>跳过引号包围的内容（两个引号表示转义），返回结束引号之后的位置。</summary>
    private static int SkipQuoted(string sql, int start, char quote, string what, bool backslashEscapes)
    {
        int i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] == quote)
            {
                if (Peek(sql, i + 1) == quote)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            if (backslashEscapes && sql[i] == '\\')
            {
                i += 2;
                continue;
            }

            i++;
        }

        throw new ToolException($"SQL 里的{what}没有闭合。");
    }

    /// <summary>PostgreSQL / 人大金仓的 $tag$ ... $tag$ 字符串。</summary>
    private static bool TryDollarQuote(string sql, int start, out int end)
    {
        end = start;
        int tagEnd = sql.IndexOf('$', start + 1);
        if (tagEnd < 0)
        {
            return false;
        }

        string tag = sql[start..(tagEnd + 1)];
        if (tag.Length > 2 && !tag[1..^1].All(ch => char.IsLetterOrDigit(ch) || ch == '_'))
        {
            return false;
        }

        int close = sql.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
        if (close < 0)
        {
            throw new ToolException("SQL 里的 $$ 字符串没有闭合。");
        }

        end = close + tag.Length;
        return true;
    }

    /// <summary>把 a . b 这样被点号连起来的部分合并成一个标识符，便于匹配 schema.table。</summary>
    private static void AppendWord(List<Token> tokens, string word)
    {
        if (TryMergeWithPrevious(tokens, word, quoted: false))
        {
            return;
        }

        tokens.Add(new Token(TokenKind.Word, word));
    }

    private static void AppendIdentifier(List<Token> tokens, string name)
    {
        if (TryMergeWithPrevious(tokens, name, quoted: true))
        {
            return;
        }

        tokens.Add(new Token(TokenKind.QuotedIdentifier, name));
    }

    private static bool TryMergeWithPrevious(List<Token> tokens, string part, bool quoted)
    {
        if (tokens.Count >= 2
            && tokens[^1] is { Kind: TokenKind.Symbol, Text: "." }
            && tokens[^2].Kind is TokenKind.Word or TokenKind.QuotedIdentifier)
        {
            Token previous = tokens[^2];
            tokens.RemoveRange(tokens.Count - 2, 2);
            var kind = quoted || previous.Kind == TokenKind.QuotedIdentifier ? TokenKind.QuotedIdentifier : TokenKind.Word;
            tokens.Add(new Token(kind, new StringBuilder(previous.Text).Append('.').Append(part).ToString()));
            return true;
        }

        return false;
    }
}
