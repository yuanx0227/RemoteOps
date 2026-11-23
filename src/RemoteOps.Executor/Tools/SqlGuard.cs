using System.Text;

namespace RemoteOps.Executor.Tools;

/// <summary>
/// agent 自己写的 SQL 在执行前的语句检查。
/// 注意（docs/adr/0007）：这是唯一的防护，挡不住所有带副作用的写法，所以规则偏保守：宁可误拒，让 agent 换个写法。
/// 检查前先把字符串、引号标识符和注释剥掉，只看真正的关键字。
///
/// 难点在于各数据库对"哪里是注释、哪里是字符串"的理解不同，例如 MySQL 里 # 是注释，PostgreSQL 里是运算符；
/// 只按一种理解剥离，就能把代码藏进另一种库眼里的"注释"或"字符串"。执行器不确定 agent 按哪种方言写，
/// 所以把每一种有差异的规则（见 <see cref="Dialect"/>）的所有组合都检查一遍，任何一种理解下不通过就拒绝。
/// 少数各库理解不一致、又很少用到的写法（嵌套注释、MySQL 可执行注释、q'' 字符串、U&amp;"" 标识符）直接拒绝。
/// </summary>
public static class SqlGuard
{
    /// <summary>出现在语句任何位置都拒绝的关键字（写操作、DDL、权限、事务、执行过程、加锁提示等）。</summary>
    private static readonly HashSet<string> ForbiddenWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "UPSERT", "DROP", "ALTER", "CREATE", "TRUNCATE", "RENAME",
        "GRANT", "REVOKE", "DENY", "EXEC", "EXECUTE", "CALL", "DO", "SET", "DECLARE",
        "COMMIT", "ROLLBACK", "SAVEPOINT", "BEGIN", "LOCK", "UNLOCK", "INTO", "COPY", "HANDLER",
        "OUTFILE", "DUMPFILE", "SHUTDOWN", "KILL", "VACUUM", "REINDEX", "CLUSTER", "REFRESH",
        "NOTIFY", "LISTEN", "PREPARE", "DEALLOCATE", "USE", "BULK", "OPENROWSET", "OPENQUERY",
        "OPENDATASOURCE", "RECONFIGURE", "BACKUP", "RESTORE", "CHECKPOINT", "DBCC", "ATTACH", "DETACH",
        "PRAGMA", "IMPORT", "FLASHBACK", "PURGE", "COMMENT",
        // SQL Server 不用分号也能在 SELECT 后面接一条语句，这些是能这样接上、又有副作用的语句。
        "WRITETEXT", "UPDATETEXT", "RECEIVE", "SETUSER",
        // SQL Server 的加锁表提示。
        "UPDLOCK", "XLOCK", "TABLOCK", "TABLOCKX", "HOLDLOCK", "PAGLOCK", "SERIALIZABLE", "REPEATABLEREAD", "READCOMMITTEDLOCK",
    };

    /// <summary>
    /// 单独出现可以（常见列名），连在一起才拒绝的两个词：加锁读、SQL Server 不带分号接上的语句、会推进序列的写法。
    /// </summary>
    private static readonly (string First, string Second)[] ForbiddenPairs =
    {
        ("FOR", "SHARE"), ("FOR", "NO"), ("FOR", "KEY"),
        ("ENABLE", "TRIGGER"), ("DISABLE", "TRIGGER"),
        ("SEND", "ON"), ("END", "CONVERSATION"), ("MOVE", "CONVERSATION"), ("GET", "CONVERSATION"),
        ("NEXT", "VALUE"),
    };

    /// <summary>后面跟着 ( 时是普通函数（可以用），否则是语句（拒绝）。</summary>
    private static readonly HashSet<string> WordsAllowedAsFunction = new(StringComparer.OrdinalIgnoreCase)
    {
        "REPLACE", "LOAD", "ANALYZE",
    };

    /// <summary>有副作用、会拖垮数据库，或能绕过禁止表检查的函数。带 pg_ / sys_（人大金仓）前缀的同名函数一起命中。</summary>
    private static readonly HashSet<string> ForbiddenFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "SLEEP", "PG_SLEEP", "BENCHMARK", "WAITFOR", "GET_LOCK", "RELEASE_LOCK", "RELEASE_ALL_LOCKS",
        "LOAD_FILE", "TERMINATE_BACKEND", "CANCEL_BACKEND", "READ_FILE", "READ_BINARY_FILE", "LS_DIR",
        "STAT_FILE", "LO_IMPORT", "LO_EXPORT", "DBLINK", "DBLINK_EXEC", "SET_CONFIG", "NEXTVAL", "SETVAL",
        "ADVISORY_LOCK", "ADVISORY_XACT_LOCK", "TRY_ADVISORY_LOCK", "RELOAD_CONF", "ROTATE_LOGFILE",
        "SWITCH_WAL", "CREATE_RESTORE_POINT", "FILE_WRITE", "SP_EXECUTESQL", "NOTIFY", "PROMOTE",
        // 大对象的写操作。
        "LO_UNLINK", "LO_CREATE", "LO_CREAT", "LO_FROM_BYTEA", "LO_PUT", "LO_TRUNCATE", "LOWRITE",
        // MySQL 的 lib_mysqludf_sys：sys_exec / sys_eval 执行系统命令。
        "EXEC", "EVAL",
        // PostgreSQL 的 XML 函数：表名和查询写在字符串里，既能执行任意查询，也能绕过禁止表检查。
        "QUERY_TO_XML", "QUERY_TO_XMLSCHEMA", "QUERY_TO_XML_AND_XMLSCHEMA",
        "TABLE_TO_XML", "TABLE_TO_XMLSCHEMA", "TABLE_TO_XML_AND_XMLSCHEMA", "CURSOR_TO_XML", "CURSOR_TO_XMLSCHEMA",
        "SCHEMA_TO_XML", "SCHEMA_TO_XMLSCHEMA", "SCHEMA_TO_XML_AND_XMLSCHEMA",
        "DATABASE_TO_XML", "DATABASE_TO_XMLSCHEMA", "DATABASE_TO_XML_AND_XMLSCHEMA",
    };

    /// <summary>这些前缀开头的名字一律拒绝：SQL Server 的扩展/系统过程、达梦/Oracle 的系统包。</summary>
    private static readonly string[] ForbiddenPrefixes = { "XP_", "SP_", "DBMS_", "UTL_", "SF_", "SP_OA" };

    /// <summary>
    /// PostgreSQL / 人大金仓的管理函数，按"pg_ 或 sys_ 前缀 + 下面的前缀"匹配，且只在函数调用时拒绝
    /// （sys_create_time 这类列名很常见，不能误伤）。
    /// </summary>
    private static readonly string[] ForbiddenPgFunctionPrefixes =
    {
        "CREATE_", "DROP_", "STAT_RESET", "LOGICAL_", "REPLICATION_ORIGIN_", "REPLICATION_SLOT_ADVANCE", "IMPORT_", "FILE_",
    };

    /// <summary>各数据库理解不同的词法规则。每一项的两种取值都要检查。</summary>
    private readonly record struct Dialect(
        bool BackslashEscapes,    // 字符串里的反斜杠是转义符（MySQL、PostgreSQL 的 E''）
        bool HashComment,         // # 是行注释（MySQL）；否则是运算符（PostgreSQL）或标识符的一部分（SQL Server 临时表）
        bool DashDashNeedsSpace,  // -- 后面必须跟空白才是注释（MySQL）；否则 --x 是两个减号
        bool DollarQuotes,        // $tag$...$tag$ 是字符串（PostgreSQL）；否则 $ 可以是标识符的一部分（MySQL）
        bool BracketIdentifiers); // [x] 是标识符（SQL Server）；否则 [ ] 是数组下标（PostgreSQL）

    private static readonly Dialect[] Dialects = Enumerable.Range(0, 32)
        .Select(m => new Dialect((m & 1) != 0, (m & 2) != 0, (m & 4) != 0, (m & 8) != 0, (m & 16) != 0))
        .ToArray();

    /// <summary>检查语句，返回去掉末尾分号后的 SQL；不通过时抛出 <see cref="ToolException"/>。</summary>
    public static string Check(string sql, IReadOnlyCollection<string> deniedTables)
    {
        foreach (Dialect dialect in Dialects)
        {
            Validate(Tokenize(sql, dialect), deniedTables);
        }

        return sql.TrimEnd().TrimEnd(';').TrimEnd();
    }

    private static void Validate(List<Token> tokens, IReadOnlyCollection<string> deniedTables)
    {
        // 末尾允许一个分号，其他位置的分号意味着多条语句。
        int last = tokens.Count - 1;
        while (last >= 0 && tokens[last].IsSymbol(";"))
        {
            last--;
        }

        if (last < 0)
        {
            throw new ToolException("SQL 为空。");
        }

        tokens = tokens.Take(last + 1).ToList();
        if (tokens.Any(t => t.IsSymbol(";")))
        {
            throw new ToolException("一次只能执行一条语句，请去掉中间的分号。");
        }

        Token? first = tokens.FirstOrDefault(t => !t.IsSymbol("("));
        if (first is not { Kind: TokenKind.Word } || !(first.Is("SELECT") || first.Is("WITH")))
        {
            throw new ToolException("只允许 SELECT 查询（可以用 WITH 开头的公用表表达式）。");
        }

        for (int i = 0; i < tokens.Count; i++)
        {
            Token t = tokens[i];
            Token? next = i + 1 < tokens.Count ? tokens[i + 1] : null;
            bool callsFunction = next is not null && next.IsSymbol("(");

            if (t.Kind == TokenKind.QuotedIdentifier)
            {
                // "pg_sleep"(10) 这样用引号括起来的函数名，数据库照样会调用。
                if (callsFunction && IsForbiddenName(t.Text, callsFunction))
                {
                    throw new ToolException($"查询里不允许调用“{t.Text}”。");
                }

                continue;
            }

            if (t.Kind != TokenKind.Word)
            {
                continue;
            }

            if (ForbiddenWords.Contains(t.Text) || (WordsAllowedAsFunction.Contains(t.Text) && !callsFunction))
            {
                throw new ToolException($"查询里不允许出现“{t.Text}”。如果它是列名或表名，请用引号括起来。");
            }

            if (next is not null && ForbiddenPairs.Any(p => t.Is(p.First) && next.Is(p.Second)))
            {
                throw new ToolException($"查询里不允许出现“{t.Text} {next.Text}”（加锁、写操作或有副作用的写法）。");
            }

            if (IsForbiddenName(t.Text, callsFunction))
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

    private static bool IsForbiddenName(string word, bool callsFunction)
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
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string rest = name[prefix.Length..];
            if (ForbiddenFunctions.Contains(rest))
            {
                return true;
            }

            if (callsFunction && ForbiddenPgFunctionPrefixes.Any(p => rest.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// denied 可以是 table 或 schema.table；标识符可以是 table、schema.table 或 db.schema.table。
    /// 从最后一段往前比较双方都有的部分：不写模式名的 users 会按默认模式解析，可能就是 dbo.users，所以也算命中。
    /// </summary>
    private static bool MatchesTable(string denied, string identifier)
    {
        string[] d = denied.Split('.', StringSplitOptions.TrimEntries);
        string[] id = identifier.Split('.', StringSplitOptions.TrimEntries);
        int n = Math.Min(d.Length, id.Length);
        for (int i = 1; i <= n; i++)
        {
            if (!string.Equals(d[^i], id[^i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return n > 0;
    }

    private enum TokenKind { Word, QuotedIdentifier, Symbol }

    private sealed record Token(TokenKind Kind, string Text)
    {
        public bool Is(string word) => Kind == TokenKind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);

        public bool IsSymbol(string symbol) => Kind == TokenKind.Symbol && Text == symbol;
    }

    /// <summary>
    /// 极简词法分析：按 <paramref name="d"/> 描述的方言去掉字符串、注释，识别单词（含 a.b.c 形式）、引号标识符和符号。
    /// 引号标识符（"x"、[x]、`x`）的内容保留，用于禁止表检查；它不会被当成关键字。
    /// </summary>
    private static List<Token> Tokenize(string sql, Dialect d)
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
            else if (c == '-' && Peek(sql, i + 1) == '-' && (!d.DashDashNeedsSpace || IsCommentSpace(Peek(sql, i + 2))))
            {
                i = SkipLine(sql, i);
            }
            else if (c == '#' && d.HashComment)
            {
                i = SkipLine(sql, i);
            }
            else if (c == '/' && Peek(sql, i + 1) == '*')
            {
                i = SkipBlockComment(sql, i);
            }
            else if (c == '\'')
            {
                i = SkipQuoted(sql, i, '\'', "字符串", d.BackslashEscapes);
            }
            else if (c is '"' or '`')
            {
                if (c == '"' && i >= 2 && sql[i - 1] == '&' && sql[i - 2] is 'U' or 'u')
                {
                    throw new ToolException("不支持 U&\"...\" 形式的标识符，请直接写名称。");
                }

                // MySQL 默认把 "..." 当字符串（支持反斜杠转义），其他库当标识符。
                int end = SkipQuoted(sql, i, c, "引号标识符", d.BackslashEscapes && c == '"');
                AppendIdentifier(tokens, sql[(i + 1)..(end - 1)].Replace(new string(c, 2), c.ToString()));
                i = end;
            }
            else if (c == '[' && d.BracketIdentifiers)
            {
                int end = SkipQuoted(sql, i, ']', "[ ]", backslashEscapes: false);
                AppendIdentifier(tokens, sql[(i + 1)..(end - 1)].Replace("]]", "]"));
                i = end;
            }
            else if (c == '$' && d.DollarQuotes && TryDollarQuote(sql, i, out int dollarEnd))
            {
                i = dollarEnd;
            }
            else if (char.IsLetter(c) || c == '_' || c == '@' || (c == '$' && !d.DollarQuotes))
            {
                int start = i;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$' or '@' || (sql[i] == '#' && !d.HashComment)))
                {
                    i++;
                }

                string word = sql[start..i];
                if (Peek(sql, i) == '\'' && (word.Equals("q", StringComparison.OrdinalIgnoreCase) || word.Equals("nq", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ToolException("不支持 q'...' 形式的字符串，请改用普通的单引号字符串。");
                }

                AppendWord(tokens, word);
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

    /// <summary>MySQL 要求 -- 后面是空白或控制字符才算注释；到了末尾也算（后面没有内容可藏）。</summary>
    private static bool IsCommentSpace(char c) => c == '\0' || char.IsWhiteSpace(c) || char.IsControl(c);

    private static int SkipLine(string sql, int i)
    {
        while (i < sql.Length && sql[i] != '\n')
        {
            i++;
        }

        return i;
    }

    /// <summary>
    /// 跳过 /* */ 注释。嵌套注释（PostgreSQL、SQL Server 支持，MySQL 不支持）和 MySQL 的可执行注释 /*! */ 直接拒绝：
    /// 前者各库对注释在哪里结束理解不同，后者里的内容 MySQL 会执行。
    /// </summary>
    private static int SkipBlockComment(string sql, int start)
    {
        if (Peek(sql, start + 2) == '!' || (Peek(sql, start + 2) is 'M' or 'm' && Peek(sql, start + 3) == '!'))
        {
            throw new ToolException("不支持 /*! */ 形式的注释（MySQL 会执行其中的内容），请去掉。");
        }

        int end = sql.IndexOf("*/", start + 2, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new ToolException("SQL 里的注释没有闭合。");
        }

        if (sql.IndexOf("/*", start + 2, end - start - 2, StringComparison.Ordinal) >= 0)
        {
            throw new ToolException("不支持嵌套的 /* */ 注释，请去掉注释。");
        }

        return end + 2;
    }

    /// <summary>跳过引号包围的内容（两个结束符表示转义），返回结束符之后的位置。</summary>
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
            && tokens[^1].IsSymbol(".")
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
