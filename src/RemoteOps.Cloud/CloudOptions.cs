namespace RemoteOps.Cloud;

/// <summary>云端配置，对应 appsettings.json 的 "RemoteOps" 节。站点、账号、case 都在数据库里。</summary>
public sealed class CloudOptions
{
    /// <summary>全局默认的大模型配置；站点可以单独覆盖（例如要求私有化部署的电厂）。</summary>
    public LlmOptions Llm { get; set; } = new();

    /// <summary>单次现场工具调用等待执行器返回的超时时间。</summary>
    public int ToolTimeoutSeconds { get; set; } = 60;

    /// <summary>知识库目录：common/ 放通用知识，&lt;siteId&gt;/ 放站点专属知识，都是 Markdown。</summary>
    public string KnowledgeDir { get; set; } = "knowledge";

    /// <summary>知识库放进提示词的最大字符数。</summary>
    public int MaxKnowledgeChars { get; set; } = 20000;

    /// <summary>agent 的记忆放进提示词的最大字符数，超出时优先保留最近修改的。</summary>
    public int MaxMemoryChars { get; set; } = 12000;

    /// <summary>case 多久没有活动就自动关闭。</summary>
    public int CaseIdleHours { get; set; } = 24;

    /// <summary>首次启动、数据库里还没有账号时创建的管理员密码。留空则随机生成并打印到控制台。</summary>
    public string? InitialAdminPassword { get; set; }

    /// <summary>读取产品源码的配置。</summary>
    public CodeOptions Code { get; set; } = new();

    /// <summary>
    /// 给变更确认签名的私钥文件（ECDSA P-256，PEM），相对路径按程序目录解析。不存在时首次启动自动生成。
    /// 丢了要重新生成并更新所有执行器的公钥，备份时别漏掉（docs/adr/0010）。
    /// </summary>
    public string ApprovalKeyFile { get; set; } = "keys/approval.pem";

    /// <summary>变更请求多久没人确认就过期。</summary>
    public int ChangeRequestTtlMinutes { get; set; } = 30;

    /// <summary>执行变更时等待执行器返回的超时时间（重启服务可能比较慢）。</summary>
    public int ChangeToolTimeoutSeconds { get; set; } = 180;

    /// <summary>
    /// 旧版配置文件里的站点。只在数据库里还没有任何站点时导入一次，之后在 Web 端管理。
    /// </summary>
    public List<LegacySite> Sites { get; set; } = new();
}

public sealed class LlmOptions
{
    /// <summary>OpenAI 兼容接口地址。DeepSeek 为 https://api.deepseek.com；自己部署（vLLM 等）时改成内网地址，例如 http://10.0.0.5:8000/v1。</summary>
    public string BaseUrl { get; set; } = "https://api.deepseek.com";

    public string Model { get; set; } = "deepseek-v4-flash";

    /// <summary>从哪个环境变量读 API Key（不要把 Key 写进配置文件）。自己部署不需要 Key 时留空即可。</summary>
    public string ApiKeyEnv { get; set; } = "DEEPSEEK_API_KEY";

    /// <summary>DeepSeek 的思考模式："enabled" / "disabled"；留空则不发送该参数（自己部署的模型通常留空）。</summary>
    public string? Thinking { get; set; } = "enabled";

    /// <summary>思考强度："low" / "high" / "max"；留空则不发送。</summary>
    public string? ReasoningEffort { get; set; } = "high";

    /// <summary>一次提问内最多调用几轮工具。</summary>
    public int MaxToolRounds { get; set; } = 15;

    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// 模型的上下文窗口（token）。界面上按它显示上下文用量；估算用到 75% 时压缩早期内容（见 ContextManager）。
    /// 按所用模型的实际上下文长度填，自部署的小模型要改小。
    /// </summary>
    public int ContextWindowTokens { get; set; } = 128_000;

    /// <summary>起标题、写摘要这类小任务用的配置：同一个模型，不开思考，超时更短。</summary>
    public LlmOptions ForSmallTask(int timeoutSeconds) => new()
    {
        BaseUrl = BaseUrl,
        Model = Model,
        ApiKeyEnv = ApiKeyEnv,
        Thinking = string.IsNullOrWhiteSpace(Thinking) ? null : "disabled",
        ReasoningEffort = null,
        MaxToolRounds = 0,
        TimeoutSeconds = Math.Min(TimeoutSeconds, timeoutSeconds),
        ContextWindowTokens = ContextWindowTokens,
    };
}

public sealed class CodeOptions
{
    /// <summary>源码快照的缓存目录。</summary>
    public string CacheDir { get; set; } = "codecache";

    /// <summary>快照多少天没用就清理。</summary>
    public int CacheDays { get; set; } = 7;

    /// <summary>分支最新代码的快照多久刷新一次（标签对应的快照不会变，不刷新）。</summary>
    public int BranchRefreshMinutes { get; set; } = 60;

    /// <summary>超过这个大小的文件不参与搜索。</summary>
    public int MaxFileKb { get; set; } = 1024;

    /// <summary>拉取 Gitea 仓库用的只读机器人账号。</summary>
    public string? GitUsername { get; set; }

    /// <summary>从哪个环境变量读 Gitea 访问令牌。</summary>
    public string GitTokenEnv { get; set; } = "REMOTEOPS_GIT_TOKEN";

    /// <summary>拉取 SVN 仓库用的只读账号。</summary>
    public string? SvnUsername { get; set; }

    /// <summary>从哪个环境变量读 SVN 密码。</summary>
    public string SvnPasswordEnv { get; set; } = "REMOTEOPS_SVN_PASSWORD";
}

public sealed class LegacySite
{
    public string SiteId { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Aliases { get; set; } = new();
    public string Token { get; set; } = "";
    public string Description { get; set; } = "";
}
