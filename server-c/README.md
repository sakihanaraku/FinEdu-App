# FinEdu 统一服务端（C 语言版）

发布：在仓库根目录执行 `powershell -NoProfile -ExecutionPolicy Bypass -File server-c\publish.ps1`。将 `server-c/build/FinEdu-Server-win-x64.zip` 解压到可写目录并运行 `start-server.bat`，无需 Python。升级已有实例时请保留原数据目录并通过 `--data` 指向它；空目录会初始化新身份。构建机可通过 `SQLITE3_DLL` 或 `server-c/vendor/sqlite3.dll` 指定可信的 x64 SQLite 库。

> 本地离线问答的 worker 源码位于 `server-c/local-ai/`，固定版本的 llama.cpp 上游源码子集位于 `server-c/third_party/llama.cpp/`（MIT，见[第三方声明](../THIRD_PARTY_NOTICES.md#llamacpp)）。它由 `server-c/build-local.ps1` 单独构建给桌面端使用，不链接进本目录的远端 `finedu_server_c.exe`，也不进入 `publish.ps1` 的发布包。模型权重、编译产物与 CUDA 缓存不入库；说明见[本地问答与本地构建](../docs/offline-auth.md#本地问答)。

`server-c/` 是正式服务端主线，把**线上授权服务**（`server-c/authority/`）与**共享平台服务端**
（`server-c/sharing/`）整合进同一个进程、同一个端口：

- 授权路由：`GET /health`、`/admin/users`、`/admin/enrollments`、`/admin/revoke`、
  `POST /v1/enroll`、`POST /v1/device/authorize`、`GET /v1/device/status`
  （契约见 `docs/online-authority.md`）；
- 共享路由：六条 `/sharing/v1/*` 路由（直接编译共享服务端的 `sharing.c` / `server.c`
  等源文件，磁盘布局与 `backend/sharing.py` 保持一致）；
- 共享鉴权使用**短期在线访问令牌**：`POST /v1/device/authorize` 除离线许可证外还签发
  `accessToken`（`typ=finedu.access`，默认 900 秒，`--access-ttl` 可调），共享请求携带
  `Authorization: Bearer <accessToken>`。每次请求重新验签并检查签发方、密钥 ID、有效期及
  数据库中的设备/用户状态（**撤销与禁用立即生效**），再从数据库映射出登录名、角色与所属
  组织空间。**离线许可证（`typ=finedu.license`）不能用于共享接口**。
- **在线凭据与离线凭据分离**：许可证的 `exp` 是短期在线窗口（默认 900 秒），
  `offlineUntil` 是独立的离线上限（教师、学生均为 30 天）；离线期间无法实时收到撤销，
  到期必须重新联网换取新令牌，恢复联网后每次请求/轮询按数据库状态复核。
- **组织与共享空间**：`POST /admin/users` 可带可选 `org`（1–64 位 `[A-Za-z0-9][A-Za-z0-9._-]*`，
  缺省 `default`）。缺省组织映射到既有 `local` 空间，其它组织映射为 `org-<id>`；列表、看板、
  下载、上传、完成与撤回都要求资源 `space` 与调用者组织空间一致（跨组织一律 404，不泄露存在性），
  重启加载时同样按组织空间复核归属。
- **容量与并发限额**：`--max-connections`（默认 64，超限立即返回 `503` 并关闭连接）、
  `--max-published-bytes`（每个空间已发布总量，默认 2 GiB，超限 `429`）、
  `--max-pending-bytes`（全局未完成上传总量，默认 512 MiB，另有每用户 32 个/128 MiB 既有配额）、
  `--min-free-bytes`（存储根磁盘保留余量，默认 64 MiB，不足 `503`）。
  不再使用本机账户口令、`X-FinEdu-Session` 与 `/auth/*` 路由（远端统一服务由授权服务
  负责身份，见 `docs/sharing-api.md` §1 的远端链路）。

## 快速启动（批处理）

仓库根目录或 `server-c/` 下的 `start-server.bat` 会自动：缺少可执行文件时调用 `build.ps1`
构建；首次启动生成签名密钥；未提供管理令牌时随机生成并打印；其余参数原样传给服务端。

```bat
Start-Server.bat --port 8989
Start-Server.bat --port 8989 --data D:\finedu-data
Start-Server.bat --port 8989 --admin my-admin-token-0123456789
Start-Server.bat --port 8989 --db D:\db\authority.sqlite3 --key D:\db\key.json --root D:\share
Start-Server.bat --help
```

| 批处理参数 | 说明 | 默认值 |
| --- | --- | --- |
| `--data DIR` | 数据目录（数据库、密钥、共享存储都在其下） | `server-c\sqlite` |
| `--admin TOKEN` | `/admin/*` 管理令牌（写入 `FINEDU_AUTHORITY_ADMIN_TOKEN`） | 环境变量，否则随机生成并打印 |
| `--port N` / `--host` / `--db` / `--key` / `--root` / `--issuer` 等 | 直接透传给服务端 | 见下 |

设 `FINEDU_NO_PAUSE=1` 可在脚本/自动化中运行而不在退出时暂停。

## 直接运行

```powershell
# 构建（需要 64 位 MinGW-w64 gcc 与 64 位 sqlite3.dll）
powershell -NoProfile -ExecutionPolicy Bypass -File server-c\build.ps1

.\server-c\build\finedu_server_c.exe keygen --out .\signing-key.json
# 管理令牌可选：不设 FINEDU_AUTHORITY_ADMIN_TOKEN 时使用库中哈希 / 首次自动生成并打印
$env:FINEDU_AUTHORITY_ADMIN_TOKEN = '<至少 16 位随机管理令牌>'   # 可选
.\server-c\build\finedu_server_c.exe serve `
  --db .\server-c\sqlite\authority.sqlite3 --key .\server-c\sqlite\signing-key.json `
  --root .\server-c\sqlite\sharing-root --port 8787
```

`admin-token --db PATH [--token VALUE]` 设置或轮换管理令牌哈希（省略 `--token` 时随机生成并
打印一次；至少 16 字符）。`serve` 参数：`--db PATH`（缺省回退 `FINEDU_AUTHORITY_DB`）、`--key PATH`、`--root PATH`
（共享存储在 `<root>\sharing`；缺省 `%LOCALAPPDATA%\FinEduApp\unified-server`，也回退
`FINEDU_SERVER_ROOT`；使用批处理时默认指向 `server-c\sqlite\sharing-root`）、`--host ADDR`（默认 `127.0.0.1`）、`--port N`（默认 8787，回退
`FINEDU_SERVER_PORT`）、`--issuer NAME`（默认 `finedu-authority`）、
`--access-ttl N`（访问令牌/许可证在线窗口秒数，默认 900，回退 `FINEDU_ACCESS_TTL`）、
`--max-connections N`（默认 64，回退 `FINEDU_MAX_CONNECTIONS`）、
`--max-published-bytes N`（默认 2147483648）、`--max-pending-bytes N`（默认 536870912）、
`--min-free-bytes N`（默认 67108864）、`--proxy-headers`（兼容保留）。
启动失败时 `stderr` 以 `error: ` 开头并返回非零退出码（参数/密钥/数据库/端口等）。
`FINEDU_AUTHORITY_ADMIN_TOKEN`（≥16 字符）只在库中尚无哈希时用于首次初始化；库中已有哈希时
它被忽略（不覆盖、不恢复旧令牌）。库中无哈希且未提供环境变量时，首次启动生成随机令牌并打印一次。

启动横幅：

```text
FinEdu unified server (C build, MinGW)
  base URL      : http://127.0.0.1:8787
  authority API : http://127.0.0.1:8787/{health,admin/*,v1/*}
  sharing API   : http://127.0.0.1:8787/sharing/v1
  issuer        : finedu-authority
  key id        : <kid>
  storage root  : <root>\sharing
  press Ctrl+C to stop
```

## 典型调用流程

```bash
# 1. 管理端预配用户与一次性授权码（X-Authority-Admin: <管理令牌>）
POST /admin/users            {"login":"teacher1","role":"teacher","org":"school-a"}  # org 可选
POST /admin/enrollments      {"userId":"usr_..."}            -> {"code":"...","expiresAt":...}

# 2. 设备绑定并获取离线许可证与短期在线访问令牌
POST /v1/enroll              {"code":"...","deviceSecret":"<32-256 字符>","label":"lab"}
POST /v1/device/authorize    X-Device-Id / X-Device-Secret
     -> {"license":"...","accessToken":"...","expiresAt":<离线上限>,
         "offlineExpiresAt":...,"accessExpiresAt":...,"epoch":...}

# 3. 以访问令牌调用共享平台（离线许可证在共享接口一律 401）
GET  /sharing/v1/resources?limit=20&mine=false&q=
     Authorization: Bearer <accessToken>
POST /sharing/v1/uploads     Authorization: Bearer <accessToken> ...
```

上传票据绑定到所用令牌的摘要：创建、分片、完成三步必须使用同一令牌；换令牌或重新登录后旧
`uploadId` 返回 404。访问令牌过期、设备被撤销或用户被禁用后上述请求返回 `401 {"detail":"请先登录。"}`。

## 整合方式

- **链接层**：独立授权构建入口 `authority/` 与共享测试入口 `tests/sharing_test_server_c/` 保留独立构建/测试入口，共用 `server-c/authority/` 的正式源码；
  `build.ps1` 把两边源文件一起编译进统一 exe。共享代码使用 `unsigned __int128`（MinGW gcc
  必需），因此统一构建用 MinGW-w64 gcc；`authority/` 仍可用 MSVC 单独构建。
- **符号隔离**：两边都有 `json_parse` / `xmalloc` / `wide_to_utf8` 等同名导出，
  `au_prefix.h` 通过 `-include` 为授权侧全部导出符号加 `au_` 前缀；共享 `server.c` 的独立
  `main` 在统一构建里被改名为 `sharing_test_server_main`。
- **代码适配（向后兼容）**：
  - `server-c/authority/server.c` 提供 `authority_handle_socket()`（单请求处理，统一入口按路径分发）；
    `store.c` 新增 `store_license_identity()`（按设备/用户/角色查询当前状态与登录名）。
  - `server-c/sharing/server.c` 提供外部身份模式与 `server_api.h`
    （`server_ctx_external` / `server_handle_socket`）；旧的本机账户模式与独立
    `finedu_sharing_test_server_c.exe` 行为保持不变。
  - `server-c/authority_glue.c` 负责加载密钥、启动授权库、按 `authority_py/tokens.py` 的规则
    校验许可证令牌并映射身份；`server-c/unified.c` 负责参数、监听、路径分发
    （连接上 `MSG_PEEK` 判断 `/sharing/v1` 前缀）和 60 秒共享临时文件清理线程。
- **并发与容量**：每连接一个线程，活动连接数受 `max_connections` 上限保护，超限连接不创建
  线程并立即返回 503；授权数据库访问由 `server-c/authority` 的临界区串行化，共享存储由
  `SharingService.lock` 保护，两套锁互不嵌套。共享服务在创建上传、完成发布时检查待上传
  总量、单空间已发布容量与磁盘余量。

## HTTP 路由归属

| 路径前缀 | 处理方 | 鉴权 |
| --- | --- | --- |
| `/health`、`/admin/*`、`/v1/*` | 授权服务（`server-c/authority`，独立入口 `authority/`） | 无 / `X-Authority-Admin` / 授权码 / 设备凭证 |
| `/sharing/v1/*` | 共享平台（外部身份模式） | `Authorization: Bearer <accessToken>`（离线许可证拒绝） |
| 其他（含 `/auth/*`） | 400/404 | — |

共享路由仍保留契约中间件：拒绝 `Origin`（403 `拒绝访问。`）、POST/PUT 必须带 1–6 位十进制
`Content-Length` 且无 `Transfer-Encoding`（否则 413 `请求大小无效。`）、请求体上限 200000 字节。

## 构建

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File server-c\build.ps1
```

- 自动定位 `gcc`（`PATH` 或 `%LOCALAPPDATA%\Programs\WinLibs\mingw64\bin\gcc.exe` 等常见位置），
  并选用 64 位 `sqlite3.dll`（默认 Python 安装目录，可用 `SQLITE3_DLL` 覆盖）；
- 输出 `server-c/build/finedu_server_c.exe`，并把 `sqlite3.dll` 复制到同目录（不要提交 `build/`）。

## 测试

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_unified_server -v
```

`tests/test_unified_server.py`（16 项）覆盖：同端口健康检查与授权路由、管理端鉴权与输入边界、
CLI/批处理启动器（含 `--admin` 轮换）、预配→绑定→签发→上传/列表/下载/撤回完整链路、令牌与
Python 独立实现互验、跨用户权限、重启持久化、伪造/过期/错签发方/错角色/错设备访问令牌全部
401、离线许可证用于共享接口被拒绝、访问令牌到期 401 与重新授权、账户禁用在线复核 401、
撤销（设备级与用户级）立即生效、`Origin` 与请求体限制、16 路真实并发请求、组织空间隔离
（列表/下载/撤回跨组织 404、游标跨空间 422、重启保持、非法组织 400/422）、已发布容量 429、
全局待上传容量 429、磁盘余量 503、活动连接上限 503 与释放后恢复；安全复验补充：
- 非演示登录名（`teacher-1`、`teacher`、`student-1/2`、中文名、64 字符名、含空格名）发布资源
  连续重启两次后 ID/作者/角色/摘要/磁盘文件保持一致（整合模式不再按登录名推断角色，加载时
  按授权库登录名语法与角色校验，并通过数据库确认 owner/role 存在且一致）；
- owner/role 暂时无法核验（例如授权库缺少该用户）时资源**保留原件但不对外提供**、记录
  warning，恢复用户后可重新核验并恢复服务，其他账户无法撤回；
- 管理令牌三种入口（数据库 / 环境变量 / 批处理 `--admin`）与轮换矩阵：轮换后无需重启旧令牌
  立即 403、保留旧环境变量重启不会重新授权或回写旧哈希、失败轮换不破坏原配置、库文件/WAL
  与审计记录不含令牌明文、审计记录时间与来源。
另配合既有服务端套件回归（`tests.test_online_authority_c`、`tests.test_sharing_test_server_c`）。

## 已知限制

- 仅 Windows x64；不含 TLS，远程部署需放在带有效证书的反向代理之后并只监听内网/回环。
- 共享资源按组织 `org` 划分空间（缺省组织为 `local`）；同一组织内已发布内容对所有同组织
  账户可读（“我的发布”不是私有访问控制），跨组织访问被隔离。
- 在线访问令牌默认 15 分钟；离线许可证的 `offlineUntil` 为教师、学生均 30 天，断网期间
  无法即时收到撤销通知，到期必须重新联网（联网后每次在线请求/轮询按数据库状态复核）。
- 连接上限按进程内活动连接计数，超限直接 503；未实现请求排队与按用户限流。
- 共享路由无本机账户会话与 `/auth/*`（统一服务由授权服务签发许可证）。
- HTTP/1.1 每连接一个请求（`Connection: close`），不支持 keep-alive/分块传输。
- 共享资源仍以明文文件存储于 `<root>\sharing`（与共享平台参考实现一致），生产环境的
  静态加密尚未实现。
