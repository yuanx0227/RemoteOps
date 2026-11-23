# RemoteOps 远程运维 Agent

让运维自己把现场问题查清楚、少找研发的工具：运维在 Web 端描述现象，agent 通过现场执行器的只读工具取证，再结合现场版本的源码和研发文档，给出原因、证据和方案。

它要回答的五类问题：数据突然不采集了、报错是什么意思、流程走不下去了、计算结果不对、配置在哪里改。

设计决定见 [docs/adr/](docs/adr/)，术语见 [CONTEXT.md](CONTEXT.md)。`docs/远程运维 Agent 设计方案.md` 描述的是远期目标，和现状不一致的地方以 ADR 为准。

## 现在的范围

- **只读为主**：agent 自己只能查看。唯一的变更是**重启现场白名单里的服务**：agent 提出，运维在 Web 端确认，云端签名，执行器验签并检查前置条件后才执行（见下面「变更操作」和 ADR-0010）。其他变更只能写在「方案」里由运维执行。
- 入口是 **Web 端**（账号密码登录，按站点授权）；企业微信、飞书以后再加。
- 执行器用 `ws://` 加每站点令牌连接云端，**只能在内网、VPN 或测试环境用**；Web 端只对公司 IP 或 VPN 开放。
- 暂不做：多执行器、mTLS、注册成系统服务、远程升级、燃料业务包（见 ADR-0002、0004 的「推迟」）。

## 目录结构

```
RemoteOps.sln
src/
  RemoteOps.Protocol/   云端和执行器共用的消息协议（Envelope、ToolDefinition、WsChannel）
  RemoteOps.Executor/   现场执行器：主动连云端、执行白名单内的只读工具、脱敏、截断、本地审计
    Tools/              工具实现（系统、文件、设备、业务库、SQL 语句检查）
    executor.json       执行器配置（本地策略，只能在现场修改）
    devices.json        设备台账
  RemoteOps.Cloud/      云端：账号与站点、case、agent 循环、执行器接入、读源码、HTTP API
    Code/               云端工具：按现场版本拉取代码快照、搜索和读取源码
    Data/               数据库模型和迁移（PostgreSQL）
    knowledge/          知识库（Markdown）：common/ 全站点通用，<站点ID>/ 站点专属
  RemoteOps.ModbusSim/  Modbus TCP 模拟器，没有真实设备时用来测试
tests/
  RemoteOps.Executor.Tests/  执行器安全边界的单元测试（SQL 语句检查、路径、地址白名单、参数校验、脱敏）
web/                    Web 端（Vue 3 + Element Plus），构建后输出到云端的 wwwroot
docs/adr/               设计决定
```

## 环境要求

- .NET 8 SDK 或更高版本（目标框架 net8.0，见 ADR-0001）
- Node.js 18 以上（只在构建 Web 端时需要）
- PostgreSQL 13 以上（云端的数据库）
- 云端服务器上装好 `git`（读 Gitea 上的代码）和 `svn`（读 SVN 上的代码）命令行，只用到哪种装哪种
- 执行器支持 Linux 和 Windows Server，用 self-contained 发布后现场不需要装 .NET。Linux 上读 journal 需要 root 或 `systemd-journal` 组；Windows 上读事件日志、服务详情建议用管理员账号运行
- 依赖政策（ADR-0005）：执行器只引入数据库驱动（SqlClient、MySqlConnector、Npgsql、达梦 DmProvider），人大金仓用现场提供的厂商驱动；云端和 Web 端可以用依赖

## 在本机跑起来

**1. 启动 PostgreSQL**（有现成的库就跳过，改 `appsettings.json` 里的连接串即可）

```bash
docker run -d --name remoteops-pg -e POSTGRES_USER=remoteops -e POSTGRES_PASSWORD=remoteops -e POSTGRES_DB=remoteops -p 55432:5432 postgres:16-alpine
```

**2. 构建 Web 端**

```bash
cd web
npm install
npm run build      # 输出到 src/RemoteOps.Cloud/wwwroot
```

**3. 启动云端**（先设置大模型的 API Key）

```bash
# Linux / macOS
export DEEPSEEK_API_KEY=sk-xxxx
# Windows PowerShell
$env:DEEPSEEK_API_KEY="sk-xxxx"

dotnet run --project src/RemoteOps.Cloud
```

第一次启动会自动建表，并创建管理员 `admin`，**初始密码打印在控制台**（也可以在 `appsettings.json` 的 `InitialAdminPassword` 里预先指定）。打开 http://localhost:5080 登录后先改密码。忘了管理员密码时，在服务器上运行 `dotnet run --project src/RemoteOps.Cloud -- --reset-admin-password`（发布版是 `RemoteOps.Cloud --reset-admin-password`），会重置 `admin` 的密码并打印出来，然后退出，不会启动服务。

**4. 启动 Modbus 模拟器和执行器**

```bash
dotnet run --project src/RemoteOps.ModbusSim
dotnet run --project src/RemoteOps.Executor
```

云端日志会显示「站点上线：A厂」。示例站点 A厂 是从 `appsettings.json` 导入的，令牌是 `change-me-site-a`；正式使用前在「站点管理」里重置令牌。

**5. 在 Web 端排查**

「排查」→「新建排查」→ 选 A厂，输入「2号线主PLC好像停了，帮我看看」。模拟器里 2号线主 PLC 的寄存器 20（运行状态）固定是 2（故障），可以看 agent 能不能查台账、读寄存器，并对照台账备注得出结论。排查过程（每次工具调用的参数和结果）实时显示，可以随时追问或停止。

开发 Web 端时可以 `cd web && npm run dev`，打开 http://localhost:5173，接口会转发到本机云端。

## 运行测试

```bash
dotnet test
```

测试覆盖执行器的安全边界：SQL 语句检查的绕过写法、读文件的路径穿越和符号链接、ping / check_port / modbus_read 的地址白名单、拼进命令的参数校验、脱敏、变更确认的验签（伪造签名、改参数、换站点、过期、重放）和白名单、前置条件。改动 `src/RemoteOps.Executor/` 下的安全相关代码前后都要跑一遍；发现新的绕过写法，先加一条失败的测试再修。Windows 上创建文件符号链接需要管理员或开发者模式，没有权限时对应用例会跳过。

## 接入一个真实站点

1. **云端**：在「站点管理」里新建站点，记下只显示一次的令牌。填写站点概况；如果要让 agent 读源码，填写代码仓库（见下一节）。在「账号管理」里给运维分配这个站点。
2. **发布执行器**：

   ```bash
   dotnet publish src/RemoteOps.Executor -c Release -r linux-x64 --self-contained -o out/executor-linux
   dotnet publish src/RemoteOps.Executor -c Release -r win-x64   --self-contained -o out/executor-win
   ```

   发布结果是一个压缩过的单文件程序（Windows 约 40MB、Linux 约 53MB）加上 `executor.json`、`devices.json`，现场不需要装 .NET。没有用裁剪来进一步缩小，原因见 `RemoteOps.Executor.csproj` 里的注释。

3. **修改现场的 `executor.json`**（这就是本地策略，云端改不了）：
   - `siteId`、`token`、`cloudUrl`
   - `allowedReadDirs`（可选）：不配置时 agent 可以读整台机器的文件（敏感路径除外）；配置了就只能读这些目录，给要求严格的站点用
   - `deniedReadDirs`（可选）：在内置黑名单之外，再禁止读取的目录或文件
   - `productVersionFile` 或 `productVersionAssembly`：现场产品版本号的来源，云端据此读取对应版本的源码
   - `databases`：业务库连接、禁止查询的表、研发写好的查询模板。推荐只读账号；普通账号也能用，但执行器只做语句检查（ADR-0007）
   - `autoDiscoverDatabases`（默认 `true`）：Windows 上自动发现本机 SQL Server 实例里的库，用执行器自己的 Windows 账号连接，不需要配置。执行器账号权限越大，agent 能读到的就越多（仍然只能 SELECT）；不想让 agent 查本机库，或要用只读账号，就设为 `false` 并在 `databases` 里配置
   - `allowAgentDbConnect`（默认 `true`）：允许 agent 自己找数据库并直接连接，不用事先配置，包括在另一台服务器上的库。agent 用 `list_services`、`check_port`、`read_file` 找到数据库和产品配置文件，在 `db_schema` / `db_query` 里传连接串；配置文件里的密码它看不到（已脱敏），只能写成引用 `{from:文件路径#键}`，由执行器在现场读文件替换，密码不经过 agent 和云端。限制：只能连本机、设备台账里的主机和内网地址（主机名解析后也必须是内网地址）；引用的文件和 `read_file` 受同样的读取限制；连接串里不能用 `AttachDbFilename`、`AllowLoadLocalInfile` 这类选项；已配置库的禁止表对自己指定的连接同样生效。用的是产品自己的账号（通常可读写），这时防护只有语句检查；对数据敏感的站点设为 `false`，只配只读账号
   - `databases[].connectionString` 里同样可以用 `{from:文件路径#键}` 引用产品配置（`appsettings.json` 用 `ConnectionStrings:Default`，`web.config` 写连接名，`application.yml` / `.properties` 用 `spring.datasource.password` 这样的点分路径；引用的值可以是完整连接串或 JDBC URL）。配置里的密码是加密的（`ENC(...)`）时读不了，只能直接写
4. 按现场实际情况填写 `devices.json`。**台账越全，agent 越准**。备注里尽量写清寄存器含义、上级网关、常见故障。
5. 跨项目的排障经验、站点说明写进 `src/RemoteOps.Cloud/knowledge/`。和版本有关的内容（错误码、配置项、流程状态、计算公式）请研发写进产品仓库的研发文档目录。
6. **先自检**：`RemoteOps.Executor --check`（Windows 上是 `RemoteOps.Executor.exe --check`）。它不连云端，只在本机检查配置、中文编码、系统工具和可读的位置，并对每个配置或发现的业务库执行一次 `SELECT 1`；有问题会标出 `[失败]`。
7. 现阶段直接在前台运行执行器。注册成系统服务（systemd / Windows Service）以后再做。

## 让 agent 读源码和研发文档（ADR-0006）

- 站点里配置仓库类型（git 或 svn）、地址、分支和标签规则。执行器上报的现场版本号替换 `{version}` 得到标签（git 默认 `v{version}`，svn 默认 `tags/{version}`）。
- 能找到标签就读标签，找不到就读分支的最新代码，并在工具结果里提醒 agent「可能和现场不一致」。
- 云端只拉取一个版本的快照（git 浅克隆、svn export），缓存在 `codecache/`，7 天不用自动清理；分支快照每小时刷新。
- 只读账号：Gitea 在 `appsettings.json` 的 `Code:GitUsername` 填用户名，访问令牌放在环境变量 `REMOTEOPS_GIT_TOKEN`；SVN 填 `Code:SvnUsername`，密码放在环境变量 `REMOTEOPS_SVN_PASSWORD`。凭据不会出现在命令行参数里。
- 研发文档默认在仓库的 `docs/ops` 目录，可以按站点修改。

## agent 的记忆（ADR-0009）

排查时纠正 agent 或告诉它业务规则（单号编码、数据在哪张表、哪个库是历史库等），它会自己记下来，以后所有站点的排查都会带上，不用研发再补资料；只对某个站点成立的会记成站点记忆。答错或部分对结案时，还会从填写的真实根因里提炼一条规则。记下即生效，在 Web 端左侧的「记忆」里可以查看、修改、删除，每条都能看到来源 case 和教它的人。记忆里不能有密码、令牌；提示词里的记忆长度上限是 `appsettings.json` 的 `MaxMemoryChars`。

## 变更操作（ADR-0010）

agent 查到「采集服务挂了」这类问题时，可以提出重启服务，运维确认后由执行器执行，再由 agent 用只读工具验证是否恢复。

**流程**：agent 调用 `restart_service` → 云端只记一条「变更请求」，对话里出现确认卡片（做什么、理由）→ 有权限的运维点「执行」→ 云端用审批私钥签名后下发 → 执行器验签、核对参数和有效期、检查白名单和前置条件，通过才重启，3 秒后查一次状态 → 结果回到对话，agent 自动开一轮验证。点「拒绝」或 30 分钟没人处理（`ChangeRequestTtlMinutes`），请求作废，下次提问时 agent 会知道。

**启用一个站点**：

1. 云端第一次启动时自动生成审批私钥 `keys/approval.pem`（在程序目录下，`ApprovalKeyFile` 可以改位置），**备份时别漏掉**。丢了或泄露了就删掉它重启云端，再把新公钥更新到所有执行器。
2. 在「站点管理」→「审批公钥」里复制公钥，填进现场 `executor.json` 的 `changes.approvalPublicKey`。
3. 在 `changes.restartableServices` 里列出允许重启的服务（服务名，不是显示名称）和说明。只放重启后能自动恢复、不影响安全的服务。
4. 有业务风险的服务配上前置条件 `guards`：每条是一个业务库上的 SELECT，**查到任何一行就拒绝重启**，例如查出正在执行的批次、秤上的车。前置条件查不了（库连不上、SQL 不合法）也按不满足处理。
5. `RemoteOps.Executor --check` 会检查公钥、服务是否存在、前置条件的 SQL 能不能执行（不会重启任何服务）。重启执行器后，「站点管理」的「变更」一列显示「已启用」就好了；显示「公钥不一致」说明第 2 步的公钥填错了。
6. 在「账号管理」里给可以确认变更的运维打开「可批准变更」（管理员总是可以）。其他人只能拒绝，不能执行。

**限制和留痕**：同一个服务每小时最多重启 `maxRestartsPerHour` 次（默认 3）；一个 case 里同时最多 3 个待确认的请求；agent 正在回答、或者有变更正在执行时不能确认。Windows 上重启不带 `-Force`，有依赖服务时会失败而不是连带重启别的服务。每次变更的请求、确认人、签名的调用 ID 和执行结果记在云端的 `change_requests` 表和 case 事件里，执行器的 `audit.log` 也记了确认人和 case 编号，两边可以对照。

**风险**：云端被攻破时攻击者可以签出变更，能做的只有本地策略允许的事（白名单里的服务、前置条件、频率上限），所以白名单要保守。

## 长对话（上下文压缩）

同一个 case 里一直追问时，发给模型的历史会自动控制长度，不会撑爆上下文：以前轮次的工具输出只保留开头一段、去掉模型的思考内容；估算用到上下文窗口 `Llm:ContextWindowTokens`（默认 128000）的 75% 时，把较早的轮次总结成一段摘要，只保留最近两轮原文；万一模型仍然报输入超长，会把以前的轮次全部总结掉再试一次。压缩只影响发给模型的内容，页面上的排查过程和审计记录照常完整保留。对话页顶部的小圆圈显示当前上下文用了多少（模型返回的真实 token 数），鼠标移上去看具体数字。`ContextWindowTokens` 要按所用模型的实际上下文长度填，换成上下文较小的自部署模型时调小。

## 工具清单

**现场工具**（经执行器执行，输出先脱敏再截断）

| 工具 | 作用 | 安全限制 |
|---|---|---|
| `system_overview` | 系统、开机时长、CPU、内存、磁盘 | 固定命令 |
| `list_services` | 服务列表，可按关键字过滤 | 固定命令 |
| `service_status` | 单个服务详情 | 服务名白名单字符校验，不允许以 `-` 开头 |
| `top_processes` | 内存或 CPU 占用最高的进程 | 只读 .NET API |
| `system_events` | journalctl / Windows 事件日志 | 参数白名单校验 |
| `list_files` | 不传目录时列出盘符和常见的程序、日志位置；传目录时列出子目录和最近修改的文件 | 读取范围同 `read_file`，黑名单里的文件不列出 |
| `read_file` | 读日志末尾、按关键字搜索、按行读配置文件 | 默认整台机器可读，敏感路径黑名单始终拒绝（原路径和顺着链接解析后的真实路径都检查）；配置了 `allowedReadDirs` 时只能读这些目录，且目录以下不能有链接 |
| `list_devices` | 查设备台账 | — |
| `ping` | 批量 ping | 只能访问台账设备或内网 IP |
| `check_port` | TCP 端口连通性 | 只能访问台账设备或内网 IP |
| `modbus_read` | 读保持或输入寄存器（功能码 03/04） | 只能读台账里 `allowDirect=true` 的设备，同一设备限频 |
| `db_list` | 业务库和查询模板 | 包括 `databases` 里配置的库和自动发现的本机 SQL Server 库；没有可用的库时提示怎么配置 |
| `db_schema` | 真实的表结构 | 只查系统表，名称做字符校验；可以用 `db_list` 里的库，也可以自己指定连接（见 `allowAgentDbConnect`） |
| `db_query` | 执行一条 SELECT | 语句检查：单条 SELECT/WITH，禁止写操作、加锁、危险函数、禁止的表；限制行数和超时 |
| `db_template` | 执行研发写好的查询模板 | 参数化查询 |
| `restart_service` | **变更**：重启服务 | 只在 `changes` 配置了公钥和服务时提供；必须带云端签名的运维确认，只能重启白名单里的服务，前置条件和频率上限由执行器检查 |

**云端工具**（由云端执行）

| 工具 | 作用 |
|---|---|
| `code_list` | 列出现场版本代码仓库的目录 |
| `code_search` | 在现场版本的源码和研发文档里搜索 |
| `code_read` | 读取源码或研发文档，带行号 |

### 读文件的范围和风险（ADR-0008）

默认 agent 能读整台机器的文件，不用事先配置目录。始终拒绝的敏感路径：

- Linux：`/etc/shadow`、`/etc/gshadow`、`/etc/ssh`、`/etc/ssl/private`、`/proc/*/environ` 等
- Windows：`System32\config`（SAM、SYSTEM、SECURITY）、`ProgramData\Microsoft\Crypto`、用户目录下的凭据、DPAPI 密钥、浏览器配置
- 任何位置：`.ssh`、`.gnupg`、`.aws` 等目录，私钥和证书文件（`*.pem`、`*.key`、`*.pfx`、`*.p12`、`id_rsa*`、`id_ed25519*` 等），以及执行器自己的 `executor.json`

读到的内容上传前还会脱敏（密码、令牌、私钥等），作为兜底。

**风险**：如果云端被攻破，攻击者能让 agent 读到黑名单以外的任何文件。内容经过脱敏，但不保证干净（例如业务数据、自定义格式的密钥）。对数据敏感的站点，建议配置 `allowedReadDirs`，只开放日志和配置目录。

每次现场工具调用都会在执行器本地写一行审计日志（`audit.log`）；云端把每个 case 的提问、工具调用和结论都存在数据库里。

## 评估准确率

运维结案时选择 agent 答对 / 部分对 / 答错，没答对时选原因（缺工具 / 缺知识 / 缺研发文档 / 版本不对 / 远程查不到 / 其他），并填写真实根因。「评估」页面汇总这些数据，也可以导出 CSV。

第一轮测试：挑 20 个过去真实发生过、已知根因的故障，把运维当时接到的原话输入给 agent，不要额外提示。看「没答对的原因」哪一类最多，就知道下一步该补什么。

## 换成自己部署的模型

模型服务提供 OpenAI 兼容接口并支持工具调用即可（例如 vLLM、SGLang 部署的 DeepSeek）。全局默认在 `appsettings.json` 的 `RemoteOps:Llm` 里改；某个站点要求数据不出厂，就在「站点管理」里给它单独填模型的接口地址（思考模式、思考强度填 `-` 表示不发送这两个 DeepSeek 专有参数）。

> 关于 DeepSeek 官方 API：带工具调用时，思考模式要求把模型返回的完整 assistant 消息（含 `reasoning_content`）原样带回后续请求，代码里已经这样处理。
