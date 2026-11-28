# RemoteOps 远程运维 Agent

让运维自己把现场问题查清楚、少找研发的工具：运维在 Web 端描述现象，agent 通过现场执行器的只读工具取证，再结合现场版本的源码和研发文档，给出原因、证据和方案。

它要回答的五类问题：数据突然不采集了、报错是什么意思、流程走不下去了、计算结果不对、配置在哪里改。

设计决定见 [docs/adr/](docs/adr/)，术语见 [CONTEXT.md](CONTEXT.md)。`docs/远程运维 Agent 设计方案.md` 描述的是远期目标，和现状不一致的地方以 ADR 为准。

## 现在的范围

- **只读为主**：agent 自己只能查看。唯一的变更是**启动、停止、重启服务**：agent 提出，运维在 Web 端确认后才执行（见下面「变更操作」和 ADR-0010）。其他变更只能写在「方案」里由运维执行。
- 入口是 **Web 端**（账号密码登录，按站点授权）；企业微信、飞书以后再加。
- 执行器用 `ws://` 加每站点令牌连接云端，**只能在内网、VPN 或测试环境用**；Web 端只对公司 IP 或 VPN 开放。令牌不用手工配置：执行器第一次运行时显示配对码，管理员在 Web 端输入配对码接入（ADR-0014）。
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
- 执行器支持 Linux 和 Windows Server，用 self-contained 发布后现场不需要装 .NET。Windows 发布版要求以管理员身份运行（启停服务、读事件日志和服务详情都需要），双击会弹出 UAC 确认；Linux 上启停服务、读 journal 需要 root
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

第一次运行时执行器还没有令牌，窗口里会显示一个 6 位配对码。打开「站点管理」，在「待接入的执行器」里点「接入」，输入配对码，选「已有站点」→ 示例站点 A厂（从 `appsettings.json` 导入）。接入后云端日志会显示「站点上线：A厂」，令牌保存在执行器输出目录的 `identity.json`，以后启动不用再接入。

**5. 在 Web 端排查**

「排查」→「新建排查」→ 选 A厂，输入「2号线主PLC好像停了，帮我看看」。模拟器里 2号线主 PLC 的寄存器 20（运行状态）固定是 2（故障），可以看 agent 能不能查台账、读寄存器，并对照台账备注得出结论。排查过程（每次工具调用的参数和结果）实时显示，可以随时追问或停止。

开发 Web 端时可以 `cd web && npm run dev`，打开 http://localhost:5173，接口会转发到本机云端。

## 运行测试

```bash
dotnet test
```

测试覆盖执行器的安全边界：SQL 语句检查的绕过写法、读文件的路径穿越和符号链接、ping / check_port / modbus_read 的地址白名单、拼进命令的参数校验、脱敏、变更必须带运维确认且和调用对得上。改动 `src/RemoteOps.Executor/` 下的安全相关代码前后都要跑一遍；发现新的绕过写法，先加一条失败的测试再修。Windows 上创建文件符号链接需要管理员或开发者模式，没有权限时对应用例会跳过。

## 接入一个真实站点

1. **发布执行器**（所有站点用同一个发布包），用 `-p:CloudUrl` 把云端地址写进程序：

   ```bash
   dotnet publish src/RemoteOps.Executor -c Release -r linux-x64 --self-contained -p:CloudUrl=wss://云端地址/ws/executor -o out/executor-linux
   dotnet publish src/RemoteOps.Executor -c Release -r win-x64   --self-contained -p:CloudUrl=wss://云端地址/ws/executor -o out/executor-win
   ```

   发布结果只有一个压缩过的单文件程序（Windows 约 40MB、Linux 约 53MB），现场不需要装 .NET，也不用带配置文件：第一次运行时发现同目录没有 `executor.json`，会用编译进程序的模板自动生成一份（带注释，`cloudUrl` 就是发布时指定的地址），之后在现场改它即可；没有 `devices.json` 时按空台账处理。发布时没指定 `CloudUrl` 的话，生成的配置连的是本机开发地址 `ws://127.0.0.1:5080`。没有用裁剪来进一步缩小，原因见 `RemoteOps.Executor.csproj` 里的注释。
   - **Windows Server 2012 R2 等老系统**：没装 Universal C Runtime 时，启动会报缺 `api-ms-win-crt-*.dll`。可以装 KB2999226（或 VC++ 2015 及以上运行库），也可以把 Windows SDK 里的 `Redist\ucrt\DLLs\x64\*.dll` 拷到 exe 同目录，不用安装任何东西。

2. **在现场运行执行器，在 Web 端接入**（ADR-0014）：执行器窗口会显示一个 6 位配对码。管理员打开「站点管理」，在「待接入的执行器」里按主机名和 IP 找到它，点「接入」，输入配对码，选「新建站点」（填名称）或绑定到已有站点。云端把令牌下发给执行器，保存在同目录的 `identity.json`，执行器马上上线，以后启动不用再接入。不用再抄令牌、改 `siteId`；在 Web 端改站点标识也不影响现场（云端按令牌识别站点）。
   - 新建的站点接着填写站点概况；如果要让 agent 读源码，填写代码仓库（见下一节）。在「账号管理」里给运维分配这个站点。
   - 换机器或重装时，在新机器上运行执行器，接入时选「已有站点」：会更换这个站点的令牌，原来的执行器随之失效。
   - 在「站点管理」里重置令牌后，用接入得到令牌的执行器会自动回到「待接入的执行器」，重新接入即可。
   - 也可以照旧手工配置：在「站点管理」新建站点得到令牌，填进 `executor.json` 的 `token`。填了就优先用它，令牌错误时只报错，不会回到待接入。

3. **按需修改现场的 `executor.json`**（这就是本地策略，云端改不了；不改也能用）：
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
7. 现阶段直接在前台运行执行器：Windows 上双击或「以管理员身份运行」（会弹出 UAC 确认；用计划任务开机启动时要勾选「使用最高权限运行」），Linux 上用 root 运行。不是管理员 / root 时，启动日志和 `--check` 都会提示，运维确认的启停服务会因权限不足失败。注册成系统服务（systemd / Windows Service）以后再做。

## 让 agent 读源码和研发文档（ADR-0006）

- 站点里配置仓库类型（git 或 svn）、地址、分支和标签规则。执行器上报的现场版本号替换 `{version}` 得到标签（git 默认 `v{version}`，svn 默认 `tags/{version}`）。
- 能找到标签就读标签，找不到就读分支的最新代码，并在工具结果里提醒 agent「可能和现场不一致」。
- 云端只拉取一个版本的快照（git 浅克隆、svn export），缓存在 `codecache/`，7 天不用自动清理；分支快照每小时刷新。
- 只读账号：Gitea 在 `appsettings.json` 的 `Code:GitUsername` 填用户名，访问令牌放在环境变量 `REMOTEOPS_GIT_TOKEN`；SVN 填 `Code:SvnUsername`，密码放在环境变量 `REMOTEOPS_SVN_PASSWORD`。凭据不会出现在命令行参数里。
- 研发文档默认在仓库的 `docs/ops` 目录，可以按站点修改。

## agent 的记忆（ADR-0009）

排查时纠正 agent 或告诉它业务规则（单号编码、数据在哪张表、哪个库是历史库等），它会自己记下来，以后所有站点的排查都会带上，不用研发再补资料；只对某个站点成立的会记成站点记忆。答错或部分对结案时，还会从填写的真实根因里提炼一条规则。记下即生效，在 Web 端左侧的「记忆」里可以查看、修改、删除，每条都能看到来源 case 和教它的人。记忆里不能有密码、令牌。

记忆按渐进式披露放进提示词（ADR-0011）：每条记忆有一行「什么时候用得上」的标题，提示词里只放标题索引，agent 判断相关时用 `memory_read` 读正文；读得最多的几条直接带正文。记忆由 agent 自己维护（取证和记忆冲突时直接改正），不需要人工整理；每次变更都有记录，在「记忆」页的变更记录里可以恢复任意版本。长度上限是 `appsettings.json` 的 `MaxMemoryChars`（总长度）和 `MemoryCoreChars`（常用记忆正文）。

记忆质量也由系统自己维护（ADR-0013）：结案评价会给这个 case 读过的记忆加减分，答错多的排到后面并提示 agent 先核实；写入前先找相近的记忆，由模型决定新增、合并、替换还是放弃；后台按需自动整理，合并重复的、补写标题、清理答错多或长期没用的，改动同样记在变更记录里。触发整理的变更次数是 `MemoryCurateAfterChanges`（默认 10）。

## 变更操作（ADR-0010）

agent 查到「服务停了」这类问题、或者运维让它启动 / 重启服务时，它会提出操作，运维确认后由执行器执行，再由 agent 用只读工具验证是否恢复。

专用工具做不到的变更（例如结束并重新拉起一个不是服务的程序）、只读工具查不到的信息（例如 `ipconfig`），agent 可以用 `run_command` 写一条完整命令提出来（ADR-0012），确认框里原样显示命令，同样要运维确认后才执行。

**流程**：agent 调用 `service_control` → 云端只记一条「变更请求」，对话里出现确认框（做什么、理由）→ 运维点「允许执行」→ 云端把调用连同确认人下发 → 执行器执行，3 秒后查一次服务状态 → 结果回到对话，agent 自动开一轮验证。点「拒绝」或 30 分钟没人处理（`ChangeRequestTtlMinutes`），请求作废，下次提问时 agent 会知道。

**不需要配置**：执行器默认提供 `service_control` 和 `run_command`，能访问站点的运维都可以确认。只想放开启停服务、不允许执行任意命令时设 `"allowShell": false`；某个站点不允许任何变更时，在它的 `executor.json` 里设 `"allowChanges": false`，「站点管理」的「变更」一列会显示「已关闭」。

**限制和留痕**：agent 正在回答、或者有变更正在执行时不能确认；一个 case 里同时最多 3 个待确认的请求。服务名做字符校验，拼进命令时无法注入；Windows 上不带 `-Force`，有依赖服务时会失败而不是连带停掉别的服务。执行器要以管理员 / root 运行（Windows 发布版会自己要求提权），否则会因权限不足失败，确认框里会显示原因和提示。每次变更的请求、确认人、调用 ID 和执行结果记在云端的 `change_requests` 表和 case 事件里，执行器的 `audit.log` 也记了确认人和 case 编号。

**风险**：执行器只认「有确认」，分辨不出确认是不是伪造的。云端被攻破、或者有人能篡改 `ws://` 上的消息时，可以启停执行器所在服务器上的任何服务。`run_command` 打开时，伪造的确认能以执行器的账号执行任意命令。所以连接要尽快改成 `wss://`；对安全敏感的站点设 `allowShell: false`，对停服敏感的站点设 `allowChanges: false`。

## 长对话（上下文压缩）

同一个 case 里一直追问时，发给模型的历史会自动控制长度，不会撑爆上下文：以前轮次的工具输出只保留开头一段、去掉模型的思考内容；估算用到上下文窗口 `Llm:ContextWindowTokens`（默认 258000）的 75% 时，把较早的轮次总结成一段摘要，只保留最近两轮原文；万一模型仍然报输入超长，会把以前的轮次全部总结掉再试一次。压缩只影响发给模型的内容，页面上的排查过程和审计记录照常完整保留。对话页顶部的小圆圈显示当前上下文用了多少（模型返回的真实 token 数），鼠标移上去看具体数字。`ContextWindowTokens` 要按所用模型的实际上下文长度填，换成上下文较小的自部署模型时调小。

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
| `search_logs` | 在一个目录（含 3 级子目录）下跨文件搜日志，支持通配、正则、按修改时间过滤、上下文行和 `.gz`，最新的文件在前 | 读取范围同 `read_file`；跳过二进制文件；一次最多 300 个文件、500MB |
| `list_devices` | 查设备台账 | — |
| `ping` | 批量 ping | 只能访问台账设备或内网 IP |
| `check_port` | TCP 端口连通性 | 只能访问台账设备或内网 IP |
| `modbus_read` | 读保持或输入寄存器（功能码 03/04） | 只能读台账里 `allowDirect=true` 的设备，同一设备限频 |
| `db_list` | 业务库和查询模板 | 包括 `databases` 里配置的库和自动发现的本机 SQL Server 库；没有可用的库时提示怎么配置 |
| `db_schema` | 真实的表结构 | 只查系统表，名称做字符校验；可以用 `db_list` 里的库，也可以自己指定连接（见 `allowAgentDbConnect`） |
| `db_query` | 执行一条 SELECT | 语句检查：单条 SELECT/WITH，禁止写操作、加锁、危险函数、禁止的表；限制行数和超时 |
| `db_template` | 执行研发写好的查询模板 | 参数化查询 |
| `service_control` | **变更**：启动、停止、重启服务 | 必须带运维在 Web 端的确认；服务名白名单字符校验；`allowChanges: false` 时不提供 |
| `run_command` | **变更**：执行一条命令（Windows PowerShell / `/bin/sh`），用于专用工具做不到的变更，或查看只读工具查不到的信息 | 必须带运维在 Web 端的确认，确认框原样显示命令；命令内容不校验；超时 `changeTimeoutSeconds`；`allowChanges` 或 `allowShell` 为 `false` 时不提供。ping、tracert、nslookup、ipconfig 这类只读诊断命令确认时可以勾选「本 case 内不再询问」，之后同类命令自动执行（ADR-0018），`allowAutoApprovedCommands: false` 时现场不接受 |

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

## 附图片和文件（ADR-0020）

新建排查和追问时可以附截图和文件：点输入框左下角的回形针按钮、直接粘贴，或者拖进输入框。一条消息最多 6 张图片、5 个文件（单个 30 MB 以内）。文件支持 PDF、Word、PowerPoint、Excel、CSV、Markdown、TXT、JSON，以及日志和常见配置文件。

- 图片随消息发出，调用模型时转成 base64。
- 文件不在我们这边解析：agent 开始这一轮时上传给 DeepSeek 官方的 Files API，由它解析（PDF、Word、PPT 按页计费），对话里用 file_id 引用。DeepSeek 那边保留 7 天，过期后再用到会自动重新上传。
- 原件都存在云端的 `AttachmentDir`（默认程序目录下的 `attachments/`，每个 case 一个子目录），对话历史里只记编号；删除 case 时一并删除。备份云端时记得带上这个目录。
- 附件不经过执行器的脱敏，原样交给模型，敏感资料要运维自己判断能不能发。

能不能附由 `Llm:SupportsImages`、`Llm:SupportsFiles` 决定（默认都是 `true`；DeepSeek 只有 Flash 系列支持，换成不支持的模型时改成 `false`）。站点单独配了模型接口时，看图按站点的「能看图」开关（默认关），附文件只有接口仍是 `api.deepseek.com` 时才能用。不能用时输入框不接收这类附件。

## 换成自己部署的模型

模型服务提供 OpenAI 兼容接口并支持工具调用即可（例如 vLLM、SGLang 部署的 DeepSeek）。全局默认在 `appsettings.json` 的 `RemoteOps:Llm` 里改；某个站点要求数据不出厂，就在「站点管理」里给它单独填模型的接口地址（思考模式、思考强度填 `-` 表示不发送这两个 DeepSeek 专有参数；模型支持图片输入时打开「能看图」）。

> 关于 DeepSeek 官方 API：带工具调用时，思考模式要求把模型返回的完整 assistant 消息（含 `reasoning_content`）原样带回后续请求，代码里已经这样处理。
