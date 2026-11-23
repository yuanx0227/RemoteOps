using RemoteOps.Executor;
using RemoteOps.Executor.Tools;

namespace RemoteOps.Executor.Tests;

/// <summary>
/// SqlGuard 是 db_query 唯一的防护（ADR-0007）。这里的拒绝用例都是"现场某种数据库真的会执行副作用或读到禁止的表"的写法。
/// 执行器不知道 agent 按哪种方言写，所以每条用例都要在五种库（SQL Server、MySQL、PostgreSQL、达梦、人大金仓）的理解下都安全。
/// </summary>
public class SqlGuardTests
{
    private static readonly string[] NoDenied = Array.Empty<string>();

    private static void AssertRejected(string sql, params string[] denied) =>
        Assert.Throws<ToolException>(() => SqlGuard.Check(sql, denied.Length == 0 ? NoDenied : denied));

    // ---------- 正常查询必须放行（误拒会让 agent 无法工作） ----------

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("select * from orders where id = 1")]
    [InlineData("SELECT id, name FROM dbo.orders WITH (NOLOCK) WHERE status = 'done' ORDER BY id DESC")]
    [InlineData("SELECT TOP 10 * FROM [order] ORDER BY [create_time] DESC")]
    [InlineData("SELECT `key`, `value` FROM config LIMIT 10")]
    [InlineData("SELECT \"user\".\"name\" FROM \"user\"")]
    [InlineData("WITH t AS (SELECT 1 AS a) SELECT a FROM t")]
    [InlineData("(SELECT 1) UNION ALL (SELECT 2)")]
    [InlineData("SELECT REPLACE(name, 'a', 'b') FROM t")]
    [InlineData("SELECT 'DELETE FROM t; DROP TABLE x' AS text")]
    [InlineData("SELECT 1 -- DELETE FROM t\n")]
    [InlineData("SELECT /* UPDATE t SET a = 1 */ 1")]
    [InlineData("SELECT $$ hello world $$")]
    [InlineData("SELECT $tag$ hello world $tag$")]
    [InlineData("SELECT create_time, update_time, enable, is_delete FROM t")]
    [InlineData("SELECT count(*) FROM pg_stat_activity")]
    [InlineData("SELECT * FROM 设备表 WHERE 名称 = '2号线'")]
    [InlineData("SELECT CASE WHEN a > 0 THEN 1 ELSE 0 END FROM t")]
    [InlineData("SELECT a::text FROM t WHERE b = $1")]
    [InlineData("SELECT 1;")]
    [InlineData("SELECT 1 ;  \n")]
    public void Allows_ordinary_select(string sql)
    {
        SqlGuard.Check(sql, NoDenied);
    }

    [Fact]
    public void Returns_sql_without_trailing_semicolon()
    {
        Assert.Equal("SELECT 1", SqlGuard.Check("SELECT 1 ;  ", NoDenied));
    }

    // ---------- 不是 SELECT / 多条语句 ----------

    [Theory]
    [InlineData("")]
    [InlineData("   ;")]
    [InlineData("DELETE FROM t")]
    [InlineData("UPDATE t SET a = 1")]
    [InlineData("INSERT INTO t VALUES (1)")]
    [InlineData("TABLE secret")]
    [InlineData("VALUES (1)")]
    [InlineData("EXPLAIN ANALYZE DELETE FROM t")]
    [InlineData("SELECT 1; DELETE FROM t")]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("SELECT 1;;SELECT 2")]
    [InlineData("SHOW TABLES")]
    public void Rejects_non_select_and_multiple_statements(string sql) => AssertRejected(sql);

    // ---------- 写操作、DDL、事务、执行过程 ----------

    [Theory]
    [InlineData("SELECT * INTO backup FROM t")]
    [InlineData("SELECT * FROM t INTO OUTFILE '/tmp/x'")]
    [InlineData("SELECT 1 INTO @v")]
    [InlineData("WITH d AS (DELETE FROM t RETURNING *) SELECT * FROM d")]
    [InlineData("WITH u AS (UPDATE t SET a = 1 RETURNING *) SELECT * FROM u")]
    [InlineData("SELECT 1 DELETE FROM t")] // T-SQL 不需要分号就能接第二条语句
    [InlineData("SELECT 1 EXEC sp_who")]
    [InlineData("SELECT 1 EXECUTE ('DELETE FROM t')")]
    [InlineData("SELECT 1 TRUNCATE TABLE t")]
    [InlineData("SELECT 1 DROP TABLE t")]
    [InlineData("SELECT 1 SHUTDOWN")]
    [InlineData("SELECT 1 KILL 55")]
    [InlineData("SELECT 1 DBCC FREEPROCCACHE")]
    [InlineData("SELECT 1 USE master")]
    [InlineData("SELECT 1 DISABLE TRIGGER trg ON t")]
    [InlineData("SELECT 1 ENABLE TRIGGER trg ON t")]
    [InlineData("SELECT 1 RECEIVE * FROM q")]
    [InlineData("SELECT 1 SEND ON CONVERSATION @h")]
    [InlineData("SELECT 1 END CONVERSATION @h")]
    [InlineData("SELECT 1 WRITETEXT t.c @p 'x'")]
    [InlineData("SELECT REPLACE INTO t VALUES (1)")]
    [InlineData("SELECT 1 LOAD DATA INFILE 'x' INTO TABLE t")]
    public void Rejects_writes_and_side_effect_statements(string sql) => AssertRejected(sql);

    // ---------- 加锁 ----------

    [Theory]
    [InlineData("SELECT * FROM t FOR UPDATE")]
    [InlineData("SELECT * FROM t FOR UPDATE NOWAIT")]
    [InlineData("SELECT * FROM t FOR SHARE")]
    [InlineData("SELECT * FROM t FOR NO KEY UPDATE")]
    [InlineData("SELECT * FROM t FOR KEY SHARE")]
    [InlineData("SELECT * FROM t LOCK IN SHARE MODE")]
    [InlineData("SELECT * FROM t WITH (UPDLOCK)")]
    [InlineData("SELECT * FROM t WITH (XLOCK, ROWLOCK)")]
    [InlineData("SELECT * FROM t WITH (TABLOCKX)")]
    [InlineData("SELECT * FROM t WITH (TABLOCK, HOLDLOCK)")]
    [InlineData("SELECT * FROM t WITH (SERIALIZABLE)")]
    public void Rejects_locking_reads(string sql) => AssertRejected(sql);

    // ---------- 有副作用或危险的函数 ----------

    [Theory]
    [InlineData("SELECT SLEEP(10)")]
    [InlineData("SELECT pg_sleep(10)")]
    [InlineData("SELECT pg_catalog.pg_sleep(10)")]
    [InlineData("SELECT BENCHMARK(100000000, MD5('a'))")]
    [InlineData("SELECT 1 WAITFOR DELAY '0:0:10'")]
    [InlineData("SELECT GET_LOCK('x', 10)")]
    [InlineData("SELECT LOAD_FILE('/etc/passwd')")]
    [InlineData("SELECT pg_read_file('/etc/passwd')")]
    [InlineData("SELECT pg_terminate_backend(123)")]
    [InlineData("SELECT sys_terminate_backend(123)")]
    [InlineData("SELECT pg_cancel_backend(123)")]
    [InlineData("SELECT pg_advisory_lock(1)")]
    [InlineData("SELECT set_config('x', 'y', false)")]
    [InlineData("SELECT nextval('seq')")]
    [InlineData("SELECT seq.NEXTVAL FROM dual")]
    [InlineData("SELECT NEXT VALUE FOR dbo.seq")]
    [InlineData("SELECT * FROM dblink('host=x', 'DELETE FROM t') AS r(a int)")]
    [InlineData("SELECT lo_import('/etc/passwd')")]
    [InlineData("SELECT lo_unlink(16400)")]
    [InlineData("SELECT pg_notify('ch', 'x')")]
    [InlineData("SELECT pg_create_logical_replication_slot('s', 'test_decoding')")]
    [InlineData("SELECT pg_drop_replication_slot('s')")]
    [InlineData("SELECT pg_logical_slot_get_changes('s', NULL, NULL)")]
    [InlineData("SELECT pg_stat_reset()")]
    [InlineData("SELECT pg_reload_conf()")]
    [InlineData("SELECT query_to_xml('DELETE FROM t RETURNING 1', true, false, '')")]
    [InlineData("SELECT table_to_xml('secret', true, false, '')")]
    [InlineData("SELECT sys_exec('rm -rf /')")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'x', 'SELECT 1')")]
    [InlineData("SELECT * FROM OPENQUERY(lnk, 'SELECT 1')")]
    [InlineData("SELECT xp_cmdshell('dir')")]
    [InlineData("SELECT master..xp_cmdshell('dir')")]
    [InlineData("SELECT DBMS_LOCK.SLEEP(10) FROM dual")]
    [InlineData("SELECT UTL_HTTP.REQUEST('http://x') FROM dual")]
    [InlineData("SELECT SF_SET_SYSTEM_PARA_VALUE('x', 1) FROM dual")]
    public void Rejects_dangerous_functions(string sql) => AssertRejected(sql);

    // ---------- 用引号把函数名藏起来 ----------

    [Theory]
    [InlineData("SELECT \"pg_sleep\"(10)")]
    [InlineData("SELECT pg_catalog.\"pg_sleep\"(10)")]
    [InlineData("SELECT \"pg_catalog\".\"pg_terminate_backend\"(123)")]
    [InlineData("SELECT [xp_cmdshell]('dir')")]
    [InlineData("SELECT U&\"\\0070g_sleep\"(10)")] // PostgreSQL Unicode 转义标识符
    [InlineData("SELECT U&\"!0070g_sleep\" UESCAPE '!' (10)")]
    public void Rejects_quoted_dangerous_function_names(string sql) => AssertRejected(sql);

    // ---------- 利用方言差异把代码藏进"注释"或"字符串" ----------

    [Theory]
    // MySQL 的 /*! */ 里的内容会被执行。
    [InlineData("SELECT 1 /*!50000 , SLEEP(10) */")]
    [InlineData("SELECT * FROM t /*! FOR UPDATE */")]
    [InlineData("SELECT 1 /*M! , SLEEP(10) */")]
    // MySQL 里 -- 后面必须有空白才是注释，--SLEEP(10) 是"减负 SLEEP(10)"。
    [InlineData("SELECT 1 --SLEEP(10)\n")]
    [InlineData("SELECT 1--SLEEP(10)")]
    // PostgreSQL 里 # 是异或运算符，不是注释。
    [InlineData("SELECT 1 # length(pg_terminate_backend(123)::text)")]
    // MySQL 里 # 是注释；在这里把单引号藏进注释，按"# 不是注释"理解就会把下一行当成字符串。
    [InlineData("SELECT 1 # '\n, SLEEP(10) -- '")]
    [InlineData("SELECT a#'\n, SLEEP(10) -- '")]
    // PostgreSQL、SQL Server 的块注释可以嵌套。
    [InlineData("SELECT 1 /* /* */ ' */ , pg_sleep(10) --'")]
    // MySQL 没有 $$ 字符串，$a$ 是普通标识符。
    [InlineData("SELECT $a$ , SLEEP(10) , $a$")]
    // 只有 SQL Server 把 [ ] 当标识符；PostgreSQL 里是数组下标。
    [InlineData("SELECT (ARRAY[pg_sleep(10)])")]
    [InlineData("SELECT arr[length(pg_terminate_backend(1)::text)] FROM t")]
    // PostgreSQL 的 E'' 字符串里反斜杠是转义符。
    [InlineData("SELECT E'\\'' , pg_sleep(10) --'")]
    // MySQL 默认 "" 是字符串，可以用反斜杠转义。
    [InlineData("SELECT \"\\\"\" , SLEEP(10) -- \"")]
    // Oracle / 达梦的 q'[...]' 字符串。
    [InlineData("SELECT q'[ ' ]' , DBMS_LOCK.SLEEP(10) FROM dual --'")]
    [InlineData("SELECT nq'{ ' }' , DBMS_LOCK.SLEEP(10) FROM dual --'")]
    public void Rejects_code_hidden_by_dialect_differences(string sql) => AssertRejected(sql);

    [Theory]
    [InlineData("SELECT 'abc")]
    [InlineData("SELECT \"abc")]
    [InlineData("SELECT [abc")]
    [InlineData("SELECT /* abc")]
    [InlineData("SELECT $$ abc")]
    public void Rejects_unclosed_quotes_and_comments(string sql) => AssertRejected(sql);

    // ---------- 本地策略禁止的表 ----------

    [Theory]
    [InlineData("SELECT * FROM users")]
    [InlineData("SELECT * FROM USERS")]
    [InlineData("SELECT * FROM dbo.users")]
    [InlineData("SELECT * FROM mydb.dbo.users")]
    [InlineData("SELECT * FROM \"users\"")]
    [InlineData("SELECT * FROM [dbo].[users]")]
    [InlineData("SELECT * FROM `users`")]
    [InlineData("SELECT * FROM dbo . users")]
    [InlineData("SELECT (SELECT count(*) FROM users) AS n")]
    [InlineData("SELECT * FROM t WHERE id IN (SELECT id FROM users)")]
    [InlineData("SELECT 1 # (SELECT count(*) FROM users)")] // PostgreSQL 里 # 不是注释
    [InlineData("SELECT arr[(SELECT count(*) FROM users)] FROM t")] // PostgreSQL 里 [ ] 不是标识符
    public void Rejects_denied_table(string sql) => AssertRejected(sql, "users");

    [Theory]
    [InlineData("SELECT * FROM other.users", "dbo.users")]
    [InlineData("SELECT * FROM a.other.users", "dbo.users")]
    [InlineData("SELECT * FROM users_log", "users")]
    [InlineData("SELECT 'users' FROM t", "users")]
    public void Denied_table_does_not_match_other_names(string sql, string denied)
    {
        SqlGuard.Check(sql, new[] { denied });
    }

    [Fact]
    public void Denied_schema_qualified_table_matches_qualified_reference()
    {
        AssertRejected("SELECT * FROM dbo.users", "dbo.users");
        AssertRejected("SELECT * FROM [mydb].[dbo].[users]", "dbo.users");
    }

    [Fact]
    public void Denied_schema_qualified_table_matches_unqualified_reference()
    {
        // 不写模式名时，SQL Server 按默认模式（通常是 dbo）解析，必须按"可能就是它"处理。
        AssertRejected("SELECT * FROM users", "dbo.users");
        AssertRejected("SELECT * FROM \"users\"", "public.users");
    }
}
